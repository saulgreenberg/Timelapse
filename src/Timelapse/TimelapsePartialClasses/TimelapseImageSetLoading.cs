using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.ImageSetLoadingPipeline;
using Timelapse.QuickPaste;
using Timelapse.SearchingAndSorting;
using Timelapse.Standards;
using Timelapse.Util;
using File = Timelapse.Constant.File;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    /// <summary>
    /// Image Set Loaing - Primary Methods to do it
    /// </summary>
    public partial class TimelapseWindow
    {
        #region TryGetTemplatePath

        // Prompt user to select a template.
        private bool TryGetTemplatePath(out string templateDatabasePath)
        {
            // Default the template selection dialog to the most recently opened database
            State.RecentlyOpenedTemplateFiles.TryGetMostRecent(out string defaultTemplateDatabasePath);
            if (Dialogs.TryGetFileFromUserUsingOpenFileDialog(
                    "Select a TimelapseTemplate.tdb file, which should be located in the root folder containing your images and videos",
                    defaultTemplateDatabasePath,
                    String.Format("Template files (*{0})|*{0}", File.TemplateDatabaseFileExtension),
                    File.TemplateDatabaseFileExtension,
                    out templateDatabasePath) == false)
            {
                return false;
            }

            string templateDatabaseDirectoryPath = Path.GetDirectoryName(templateDatabasePath);
            if (string.IsNullOrEmpty(templateDatabaseDirectoryPath))
            {
                return false;
            }

            return true;
        }

        #endregion

        #region TryOpenTemplateAndBeginLoadFoldersAsync

        #region Cancelling an open
        // While an existing image set opens, the busy indicator's Cancel button can stop the open, but only while the open hasn't
        // modified the .tdb or .ddb file (see DatabaseFilesUnchangedCheck), so a cancelled open leaves both exactly as they were.
        // - Only for opens the user started (allowCancel); never for internal reopens such as after undoing a merge check-in.
        // - Cancel only records the request. The open acts on it only at checkpoints between its steps (K1-K5), each beside an
        //   existing exit where an open is abandoned, and only if the files are still unchanged there.
        // - Once a checkpoint finds the files modified, Cancel is disabled for the rest of the open, and a request already made is ignored.
        // - After the last checkpoint (K5) the user interface is built for the image set, so Cancel ends there.

        // Whether the open has modified the .tdb or .ddb. Null when the current open doesn't allow cancelling (or no longer does).
        private DatabaseFilesUnchangedCheck openUnchangedCheck;

        // What the busy indicator's Cancel button cancels during the open. Null when the open doesn't allow cancelling (or no longer does).
        private CancellationTokenSource openCancelSource;

        // True if the most recent open was cancelled by the user (so callers can say so rather than report a failure)
        private bool openWasCancelled;

        // True if this open's integrity check, if it runs, can be skipped with the busy indicator's button (relabelled "Skip this test"
        // while the check runs): opens the user started (allowCancel), and the reopen after undoing or redoing a check-in, which can't
        // be cancelled. Unlike Cancel, this doesn't depend on the files being unchanged, as skipping carries on with the open.
        // See OfferToSkipIntegrityCheck.
        private bool openAllowsSkippingIntegrityCheck;

        // True if, before an integrity check needed because something may be wrong (a possible issue),
        // the user is told and asked whether to do it (Dialogs.IntegrityCheckConfirmDialog): only in opens the user started (allowCancel),
        // not, e.g., the reopen after undoing or redoing a check-in, where the file was swapped on purpose.
        private bool openAsksBeforeIntegrityCheck;

        // Start of an open: if it allows cancelling, record the template file as it is now (the data file is recorded once it's
        // chosen) and enable the busy indicator's Cancel button with a fresh cancellation source, so an earlier request can't count
        private void OpenCancelBegin(bool allowCancel, string tdbDatabasePath, bool allowSkipIntegrityCheck = false)
        {
            openWasCancelled = false;
            openAllowsSkippingIntegrityCheck = allowCancel || allowSkipIntegrityCheck;
            openAsksBeforeIntegrityCheck = allowCancel;
            openUnchangedCheck = null;
            openCancelSource = null;
            if (false == allowCancel)
            {
                return;
            }
            openUnchangedCheck = new();
            openUnchangedCheck.Record(tdbDatabasePath);
            if (false == openUnchangedCheck.IsUnchanged())
            {
                // The template couldn't be recorded reliably (e.g., WAL mode), so no Cancel for this open
                openUnchangedCheck = null;
                return;
            }
            openCancelSource = new();
            GlobalReferences.CancelTokenSource = openCancelSource;
            BusyCancelIndicator.CancelButtonIsEnabled = true;
            BusyCancelIndicator.CancelButtonText = "Cancel";
        }

        // A checkpoint between steps of an open: true if the open should stop here, i.e., the user pressed Cancel and the open hasn't
        // modified the .tdb or .ddb. Otherwise the open continues, and if the files were modified, Cancel is ended for the rest of it.
        private async Task<bool> OpenCancelCheckpointAsync()
        {
            if (openUnchangedCheck == null || openCancelSource == null)
            {
                return false;
            }
            // Let a click on Cancel that arrived while the user interface was busy be handled first
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (openUnchangedCheck == null || openCancelSource == null)
            {
                return false;
            }
            if (false == openUnchangedCheck.IsUnchanged())
            {
                OpenCancelEnd();
                return false;
            }
            return openCancelSource.IsCancellationRequested;
        }

        // End of the part of an open that can be cancelled: disable the Cancel button, and stop a request made too late from being seen
        // by later steps that use the shared cancellation source. Does nothing if the open doesn't (or no longer does) allow cancelling.
        private void OpenCancelEnd()
        {
            openUnchangedCheck = null;
            if (openCancelSource == null)
            {
                return;
            }
            BusyCancelIndicator.CancelButtonIsEnabled = false;
            BusyCancelIndicator.CancelButtonText = "Opening...";
            if (ReferenceEquals(GlobalReferences.CancelTokenSource, openCancelSource))
            {
                GlobalReferences.CancelTokenSource = new();
            }
            openCancelSource = null;
        }

        // While the .ddb's integrity check runs (it can take over a minute on a network drive), the busy indicator's button skips the
        // check rather than cancelling the open: it's relabelled "Skip this test" and cancels skipSource instead of the open's source.
        // Stopping the check is safe (it only reads); the open then carries on as if it passed, without recording it as passed.
        private void OfferToSkipIntegrityCheck(CancellationTokenSource skipSource)
        {
            if (skipSource == null)
            {
                return;
            }
            GlobalReferences.CancelTokenSource = skipSource;
            BusyCancelIndicator.CancelButtonText = "Skip this test";
            BusyCancelIndicator.CancelButtonIsEnabled = true;
        }

        // Once the integrity check has ended, however it ended: give the button back to Cancel if the open can still be cancelled,
        // otherwise disable it, as it would be without the offer
        private void EndOfferToSkipIntegrityCheck(CancellationTokenSource skipSource)
        {
            if (skipSource == null)
            {
                return;
            }
            if (openCancelSource != null)
            {
                GlobalReferences.CancelTokenSource = openCancelSource;
                BusyCancelIndicator.CancelButtonText = "Cancel";
                BusyCancelIndicator.CancelButtonIsEnabled = true;
            }
            else
            {
                if (ReferenceEquals(GlobalReferences.CancelTokenSource, skipSource))
                {
                    GlobalReferences.CancelTokenSource = new();
                }
                BusyCancelIndicator.CancelButtonIsEnabled = false;
                BusyCancelIndicator.CancelButtonText = "Opening...";
            }
        }

        // While the .ddb's integrity check runs, the busy indicator shows its estimated progress and time left (see ReadProgressEstimate),
        // updated a few times a second, or an indeterminate bar if it can't be estimated. Only while the busy indicator shows for an open.
        // The check runs in the background whenever it can be skipped or cancelled, so the timer can tick; otherwise it just doesn't.
        private DispatcherTimer integrityCheckProgressTimer;
        private bool integrityCheckProgressIsShowing;      // the busy indicator's bar was changed for the check (so is to be put back)
        private bool integrityCheckProgressSavedUseStaticProgressBar;
        private bool integrityCheckProgressSavedIsIndeterminate;

        private void StartIntegrityCheckProgress(string ddbPath, string message)
        {
            StopIntegrityCheckProgress();
            if (false == isOpeningImageSet)
            {
                return;
            }
            long size;
            try
            {
                size = new FileInfo(ddbPath).Length;
            }
            catch
            {
                size = 0;
            }
            ReadProgressEstimate estimate = new(size);
            integrityCheckProgressSavedUseStaticProgressBar = BusyCancelIndicator.UseStaticProgressBar;
            integrityCheckProgressSavedIsIndeterminate = BusyCancelIndicator.IsIndeterminate;
            integrityCheckProgressIsShowing = true;
            BusyCancelIndicator.UseStaticProgressBar = false;
            BusyCancelIndicator.IsIndeterminate = false == estimate.CanEstimate;
            BusyCancelIndicator.Percent = 0;
            if (false == estimate.CanEstimate)
            {
                return;
            }
            integrityCheckProgressTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            integrityCheckProgressTimer.Tick += (_, _) =>
            {
                (double fraction, TimeSpan? timeLeft) = estimate.Sample();
                BusyCancelIndicator.Percent = fraction * 100;
                // Formatted explicitly: Timelapse runs with the invariant culture, whose percent format adds a space ("51 %")
                BusyCancelIndicator.Message = $"{message}{Environment.NewLine}{(int)Math.Round(fraction * 100)}%"
                                              + (timeLeft == null ? string.Empty : $" ({ReadProgressEstimate.Describe(timeLeft.Value)})");
            };
            integrityCheckProgressTimer.Start();
        }

        // Stop showing the check's progress, and put the busy indicator's bar back as it was (also when only an indeterminate bar was shown)
        private void StopIntegrityCheckProgress()
        {
            integrityCheckProgressTimer?.Stop();
            integrityCheckProgressTimer = null;
            if (false == integrityCheckProgressIsShowing)
            {
                return;
            }
            integrityCheckProgressIsShowing = false;
            BusyCancelIndicator.UseStaticProgressBar = integrityCheckProgressSavedUseStaticProgressBar;
            BusyCancelIndicator.IsIndeterminate = integrityCheckProgressSavedIsIndeterminate;
        }

        // Leave an open the user cancelled at a checkpoint: close the data file if it was opened, and say so.
        // The .tdb and .ddb are unchanged (the checkpoint confirmed it), and nothing for the image set has been shown yet.
        private Tuple<bool, string> OpenCancelledExit(FileDatabase fileDatabaseToClose)
        {
            fileDatabaseToClose?.Dispose();
            OpenCancelEnd();
            openWasCancelled = true;
            Mouse.OverrideCursor = null;
            StatusBar.SetMessage("Opening the image set was cancelled.");
            return new(false, string.Empty);
        }
        #endregion

        // Load the specified database template and then the associated images.
        // tdbDatabasePath is the Fully qualified path to the tdb database file,
        // fileDatabasePath is the path to the ddb file, although it can be empty indicating that the file must be created
        // Returns the first tuple of true only if both the template and image database file are loaded (regardless of whether any images were loaded) , false otherwise
        // Returns the second tuple of the ddb file if it has to be deleted on failure
        // allowCancel: true only for opens the user started (File menu, recent image sets, command line), never for internal reopens
        // such as after undoing a merge check-in, which must complete. See openUnchangedCheck.
        // allowSkipIntegrityCheck: lets the user skip the .ddb's integrity check, if it runs, even when the open can't be cancelled
        // (e.g., the reopen after undoing or redoing a check-in), as skipping carries on with the open. Opens that allow cancelling
        // always allow skipping. Only offered while the busy indicator shows (see OfferToSkipIntegrityCheck).
        private async Task<Tuple<bool, string>> TryOpenTemplateAndBeginLoadFoldersAsync(string tdbDatabasePath, bool allowCancel = false)
        {
            return await TryOpenTemplateAndBeginLoadFoldersAsync(tdbDatabasePath, string.Empty, true, allowCancel);
        }

        private async Task<Tuple<bool, string>> TryOpenTemplateAndBeginLoadFoldersAsync(string tdbDatabasePath, string fileDatabaseFilePath, bool checkForShortcuts = true, bool allowCancel = false,
            bool allowSkipIntegrityCheck = false)
        {
            // Cancelling an open (see the region "Cancelling an open" above): only for opens the user started. Whichever way the open ends,
            // Cancel is turned off afterwards (finally), so no later operation can act on it.
            OpenCancelBegin(allowCancel, tdbDatabasePath, allowSkipIntegrityCheck);
            try
            {
                return await TryOpenTemplateAndBeginLoadFoldersCoreAsync(tdbDatabasePath, fileDatabaseFilePath, checkForShortcuts).ConfigureAwait(true);
            }
            finally
            {
                OpenCancelEnd();
            }
        }

        private async Task<Tuple<bool, string>> TryOpenTemplateAndBeginLoadFoldersCoreAsync(string tdbDatabasePath, string fileDatabaseFilePath, bool checkForShortcuts)
        {
            State.RecentlyOpenedTemplateFiles.SetMostRecent(tdbDatabasePath);

            // ----------------
            // TDB File loading
            // ----------------

            // Try to create or open the tdb template database
            // As we can't have out parameters in an async method, we return the state and the desired tdb Database as a tuple
            Tuple<bool, CommonDatabase, QuickCheckResultEnum> tupleResult = await CommonDatabase.TryCreateOrOpenWithCheckResultAsync(tdbDatabasePath).ConfigureAwait(true);
            templateDatabase = tupleResult.Item2;
            if (!tupleResult.Item1)
            {
                // Notify the user the tdb template couldn't be loaded rather than silently doing nothing:
                // either another program has it locked (in use), or it is corrupt or otherwise unreadable
                Mouse.OverrideCursor = null;
                if (tupleResult.Item3 == QuickCheckResultEnum.Busy)
                {
                    Dialogs.DatabaseFileInUseDialog(this, tdbDatabasePath, true);
                }
                else
                {
                    Dialogs.TemplateFileNotLoadedAsCorruptDialog(this, tdbDatabasePath);
                }
                return new(false, string.Empty);
            }

            string unknownTypes = templateDatabase.AreControlsOfKnownTypes();
            if (unknownTypes != string.Empty)
            {
                // The tdb template contains an item of an unknown type. 
                // This could be because we are trying to open a template with an old version of Timelapse
                // that doesn't know about newer types. Warn the user that they should upgrade, and abort.
                Dialogs.TemplateIncludesControlOfUnknownType(this, unknownTypes);
                return new(false, string.Empty);
            }
            // TDB templateDatabase should now be loaded


            // ----------------
            // DDB File loading
            // ----------------

            // Given a root folder, get a valid ddb file path.
            // - If there is only one ddb file, just use that 
            // - If there aren't any ddb files in the folder, then generate a file name that is the same as the template file (albeit with the ddb suffix)
            // - If there are several ddb files in the folder, ask the user to select one of them 
            // Note: importImagesAsNewDDBFile will be true if its a new ddb database file (meaning we should later try to import images)
            bool importImagesAsNewDDBFile = false;
            if (string.IsNullOrEmpty(fileDatabaseFilePath))
            {

                if (TrySelectDatabaseFile(tdbDatabasePath, out string selectedFileDatabaseFilePath, out importImagesAsNewDDBFile) == false)
                {
                    Mouse.OverrideCursor = null;
                    // No ddb database file was selected
                    return new(false, string.Empty);
                }
                fileDatabaseFilePath = selectedFileDatabaseFilePath;
            }

            // Say in the busy indicator what the open is doing. For a new data file, only that it's being created:
            // once it is, the image loading shows its own progress.
            async Task ShowStepAsync(string message, bool render = false)
            {
                if (false == importImagesAsNewDDBFile)
                {
                    await OpeningStepAsync(message, render);
                }
            }
            if (importImagesAsNewDDBFile)
            {
                await OpeningStepAsync("Creating a new data file for this image set...");
            }

            // Cancelling an open: record the data file as it is now, before anything reads or writes it. A new data file
            // (images loaded for the first time) isn't an existing image set: that load has its own Cancel, so none is offered here.
            if (importImagesAsNewDDBFile)
            {
                OpenCancelEnd();
            }
            else
            {
                openUnchangedCheck?.Record(fileDatabaseFilePath);
            }

            // Check: if there are any issues with the ddb file.
            // If there are, this will display a dialog informing the user about the specific problem
            //  and the loading will be aborted.
            if (false == Dialogs.DialogIsFileValid(this, fileDatabaseFilePath))
            {
                //  include the pathname of the newly created ddb file if we are trying to load it for the first time
                Mouse.OverrideCursor = null;
                return new(false, importImagesAsNewDDBFile ? fileDatabaseFilePath : string.Empty);
            }

            // Check: if Timelapse is in view-only state but needs to create a ddb file...
            if (State.IsViewOnly && importImagesAsNewDDBFile)
            {
                // There are no .ddb files in this folder, which means Timelapse would normally try to create one.
                // But if Timelapse was started in a ReadOnly state, that is not allowed. Tell the user, and abort.
                Mouse.OverrideCursor = null;
                Dialogs.ViewOnlySoDatabaseCannotBeCreated(this);
                return new(false, string.Empty);
            }

            // Check: the ddb file path length, where we notify the user if the path is too long
            if (IsCondition.IsPathLengthTooLong(fileDatabaseFilePath, FilePathTypeEnum.DDB))
            {
                Mouse.OverrideCursor = null;
                Dialogs.DatabasePathTooLongDialog(this, fileDatabaseFilePath);
                return new(false, importImagesAsNewDDBFile ? fileDatabaseFilePath : string.Empty);
                //return false;
            }

            // Check: expected file path length of tdb and ddb backup files, and warn the user if backups may not be made because their path is too long
            if (IsCondition.IsPathLengthTooLong(tdbDatabasePath, FilePathTypeEnum.Backup) || IsCondition.IsPathLengthTooLong(fileDatabaseFilePath, FilePathTypeEnum.Backup))
            {
                Mouse.OverrideCursor = null;
                Dialogs.BackupPathTooLongDialog(this);
                return new(false, string.Empty);
            }

            // Cancelling: checkpoint K1, before the CamtrapDP upgrade below (the first step that may write the .tdb and .ddb together)
            if (await OpenCancelCheckpointAsync())
            {
                return OpenCancelledExit(null);
            }

            // -------------------------------------------------------------------
            // TDB and DDB template upgrading and syncronization with one another
            // -------------------------------------------------------------------

            // Before fully loading an existing image database, 
            // - upgrade the template tables if needed for backwards compatability (done automatically)
            // - compare the controls in the .tdb and .ddb template tables to see if there are any added or missing controls 
            // Older CamtrapDP templates and data files have the scientific name as a Note rather than a Choice.
            // Updating both files first keeps them matching, so the comparison below doesn't report a difference.
            if (false == State.IsViewOnly && await CamtrapDPScientificNameUpgrade.TryUpgradeAsync(this, tdbDatabasePath, fileDatabaseFilePath))
            {
                await templateDatabase.LoadControlsFromTemplateDBSortedByControlOrderAsync();
            }

            TemplateSyncResults templateSyncResults = new();
            bool backUpJustMade = false;
            string detectionCategoriesRepairReport = null;
            // Cancelling: checkpoint K1b, after the CamtrapDP upgrade (which may have written) and just before the .ddb's integrity check.
            // If the open can still be cancelled here, the check runs in the background and Cancel stops it at once: that is safe, as
            // the check only reads and nothing writes between here and the check. Otherwise (e.g., the upgrade wrote) it runs as always.
            if (await OpenCancelCheckpointAsync())
            {
                return OpenCancelledExit(null);
            }
            CancellationToken quickCheckCancel = openCancelSource?.Token ?? CancellationToken.None;

            // If the integrity check runs, the user can skip it, but only in opens the user started, with the busy indicator showing
            using CancellationTokenSource skipIntegrityCheckSource = openAllowsSkippingIntegrityCheck && isOpeningImageSet ? new() : null;

            // Cancelling: checkpoint K2 is inside, after the .ddb's integrity check and before its backwards-compatibility upgrades
            (FileDatabase upgradedFileDB, QuickCheckResultEnum ddbQuickCheckResult) = await FileDatabase.UpgradeDatabasesAndCompareTemplates(fileDatabaseFilePath, templateDatabase, templateSyncResults,
                    async () =>
                    {
                        await ShowStepAsync("Comparing the data file with the template...");
                        return await OpenCancelCheckpointAsync();
                    },
                    quickCheckCancel,
                    // Said only when the check actually runs: it's skipped when the file is as Timelapse left it (see DatabaseIntegrityRecord)
                    beforeFullCheck: async () =>
                    {
                        OfferToSkipIntegrityCheck(skipIntegrityCheckSource);
                        string checkMessage = skipIntegrityCheckSource != null
                            ? "Checking database health (an optional precaution)..."
                            : "Checking database health...";
                        await ShowStepAsync(checkMessage, true);
                        // Its progress and the time left, as it reads the file (see StartIntegrityCheckProgress)
                        StartIntegrityCheckProgress(fileDatabaseFilePath, checkMessage);
                    },
                    skipFullCheck: skipIntegrityCheckSource?.Token ?? CancellationToken.None,
                    afterFullCheck: () =>
                    {
                        StopIntegrityCheckProgress();
                        EndOfferToSkipIntegrityCheck(skipIntegrityCheckSource);
                    },
                    // When something may be wrong, say so first and let the user skip the check (see openAsksBeforeIntegrityCheck)
                    askBeforeFullCheck: openAsksBeforeIntegrityCheck
                        ? _ => Task.FromResult(Dialogs.IntegrityCheckConfirmDialog(this))
                        : null)
                .ConfigureAwait(true);
            using (FileDatabase fileDB = upgradedFileDB)
            {
                // A file database was available to open
                if (fileDB != null)
                {
                    if (templateSyncResults.ControlSynchronizationErrorsByLevel.Count > 0 || templateSyncResults.SyncRequiredAsDataLabelsDiffer ||
                        templateSyncResults.SyncRequiredAsFolderLevelsDiffer || templateSyncResults.ControlSynchronizationWarningsByLevel.Count > 0)
                    {
                        // A dialog box is raised that illustrates various issues, depending upon what is in templateSyncResults.
                        // Depending on the user response, set the useTemplateDBTemplate to signal whether we should: 
                        // - update the various template and  data columns in the database to match the new template, or
                        // - use the original template
                        Mouse.OverrideCursor = null;
                        TemplateChangedWizard templateChangedWizard = new(this, templateSyncResults,
                            templateDatabase.MetadataInfo, fileDB.MetadataInfo,
                            templateDatabase.MetadataControlsByLevel, fileDB.MetadataControlsByLevel,
                            templateDatabase.Controls, fileDB.Controls);
                        templateChangedWizard.ShowDialog();
                        if (templateChangedWizard.UseTdbTemplate == null)
                        {
                            return new(false, string.Empty);
                        }
                        templateSyncResults.UseTdbTemplate = templateChangedWizard.UseTdbTemplate == true;
                    }
                    else if (templateSyncResults.SyncRequiredAsNonCriticalDataFieldAttributesDiffer)
                    {
                        // There are no critical differences in template, so these don't need reporting.
                        // Just use the Tdb template
                        templateSyncResults.UseTdbTemplate = true;
                    }
                    backUpJustMade = fileDB.mostRecentBackup != DateTime.MinValue;
                    detectionCategoriesRepairReport = fileDB.DetectionCategoriesRepairReport;
                }
                else if (ddbQuickCheckResult == QuickCheckResultEnum.Cancelled)
                {
                    // The user cancelled at checkpoint K2: the .ddb passed its check, and was closed before anything wrote to it
                    return OpenCancelledExit(null);
                }
                else if (System.IO.File.Exists(fileDatabaseFilePath))
                {
                    Mouse.OverrideCursor = null;
                    if (ddbQuickCheckResult == QuickCheckResultEnum.Busy)
                    {
                        // Another program kept the .ddb file locked, so it couldn't be checked. That doesn't mean it's corrupt.
                        Dialogs.DatabaseFileInUseDialog(this, fileDatabaseFilePath, false);
                        return new(false, string.Empty);
                    }
                    // The .ddb file (which exists) is for some reason unreadable.
                    // It is likely due to an empty or corrupt or otherwise unreadable database in the file.
                    // Raise an error message
                    bool isEmpty = System.IO.File.Exists(fileDatabaseFilePath) && new FileInfo(fileDatabaseFilePath).Length == 0;
                    Dialogs.DatabaseFileNotLoadedAsCorruptDialog(this, fileDatabaseFilePath, isEmpty);
                    return new(false, string.Empty);
                }
            }

            if (detectionCategoriesRepairReport != null)
            {
                Dialogs.DetectionCategoriesRepairedDialog(this, detectionCategoriesRepairReport);
            }

            // Cancelling: checkpoint K3, after the template comparison (and any wizard), before the .ddb is opened for real
            // (CreateOrOpenAsync may back it up and update it to match the template)
            if (await OpenCancelCheckpointAsync())
            {
                return OpenCancelledExit(null);
            }
            await ShowStepAsync("Opening the data file...");

            // ---------------------------------------------------------------------------------------------------------
            // DDB: Create the interface and perform further synchronization between the DDB and TDB templates as needed
            // ---------------------------------------------------------------------------------------------------------

            // At this point:
            // - for backwards compatability, all old databases will have been updated (if needed) to the current version standard
            // - we should have a valid template and image database loaded
            // - we know if the user wants to use the old or the new template (if they differ in a meaningful way)
            // So lets load the database for real. The useTemplateDBTemplate signals whether to use the template stored in the ddb, or to use the tdb template.
            FileDatabase fileDatabase = await FileDatabase
                .CreateOrOpenAsync(fileDatabaseFilePath, templateDatabase, State.CustomSelectionTermCombiningOperator, templateSyncResults, backUpJustMade, checkForShortcuts)
                .ConfigureAwait(true);

            // Check: Unrecognized control
            if (fileDatabase == null)
            {
                // If there is an unrecognized control, inform the user and abort
                Dialogs.TemplateIncludesControlOfUnknownType(this, "unknown control in the Timelapse .ddb data file.");
                return new(false, string.Empty);
            }

            // Check: Did the user cancel after a failed template update? The data file is unchanged, and the user has already been told.
            if (fileDatabase.TemplateUpdateCancelled)
            {
                fileDatabase.Dispose();
                return new(false, string.Empty);
            }

            // Check: Are we using a shortcut to an external image folder? (i.e., ShrotcutFoldersFound is not null)
            // If one shortcut, use that. If there is more than one, that can be a problem as we can't determine what folder to use
            if (fileDatabase.ShortcutFoldersFound != null)
            {
                // if Count is 0, we just continue with no shortcuts
                if (fileDatabase.ShortcutFoldersFound.Count == 1)
                {
                    // This is fine. Just generate a message so the user knows what is going on
                    if (State.SuppressShortcutDetectedPrompt == false)
                    {
                        Dialogs.ShortcutDetectedDialog(GlobalReferences.MainWindow, fileDatabase.ShortcutFoldersFound[0]);
                    }
                    else
                    {
                        var toastOptions = new NotificationOptions
                        {
                            ShowCloseButton = true,
                            CloseAfter = 8000 // 8 seconds
                        };
                        string toastMessage = $"Shortcut detected.{Environment.NewLine}- It will be used to search for images.";
                        ToastNotifier.ShowInformation(toastMessage, toastOptions);
                    }
                }
                else if (fileDatabase.ShortcutFoldersFound.Count > 1)
                {
                    // This is an error. Generate a message and abort.
                    Dialogs.ShortcutMultipleShortcutsDetectedDialog(GlobalReferences.MainWindow, fileDatabase.ShortcutFoldersFound);
                    return new(false, string.Empty);
                }
            }

            // Cancelling: checkpoint K4, before the column check and repairs, the defaults sync and the recoveries below (all may write)
            if (await OpenCancelCheckpointAsync())
            {
                return OpenCancelledExit(fileDatabase);
            }
            await ShowStepAsync("Checking the data fields...");

            // Check: the FileData table schema must match the TemplateTable controls.
            // Missing columns crash on display; extra columns are orphans from a different template.
            // Note: this check is done after the template synchronization, so that any missing columns are added to the FileData table before we check for missing columns,
            //       and before the column defaults are checked (below), as updating those rebuilds the FileData table from the template's columns.
            //       It does not catch the rare case when datatable has (e.g.) a flag column ColumnX, but the template redefines ColumnX as (say) an integer. This
            //       will just set ColumnX to an integer, but with the orginal true/false values. We could add additional safeguards for this, but as its extremely rare...
            List<string> missingColumns = fileDatabase.GetDataLabelsMissingFromFileDataTable();
            List<string> extraColumns = fileDatabase.GetExtraColumnsInFileDataTable();
            if (missingColumns.Count > 0 || extraColumns.Count > 0)
            {
                Mouse.OverrideCursor = null;
                DatabaseSchemaMismatchResult mismatch =
                    Dialogs.DatabaseColumnsMissingDialog(this, missingColumns, extraColumns, fileDatabase);

                if (mismatch.AbortLoad)
                    return new(false, string.Empty);

                if (mismatch.UserChoseRepair)
                {
                    ToastNotifier.ShowInformationByCursor("Database backup in progress...");
                    FileBackup.TryCreateBackup(fileDatabase.FilePath);

                    // Apply renames first, before adds, to avoid transient name conflicts.
                    if (mismatch.ColumnsToRename.Count > 0 &&
                        !fileDatabase.TryRepairRenamedFileDataColumns(mismatch.ColumnsToRename))
                    {
                        Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(this, true,
                            "TryRepairRenamedFileDataColumns failed in TryOpenTemplateAndBeginLoadFoldersAsync",
                            fileDatabase.FilePath);
                        return new(false, string.Empty);
                    }
                    if (mismatch.ColumnsToDelete.Count > 0 &&
                        !fileDatabase.TryRepairExtraFileDataColumns(mismatch.ColumnsToDelete))
                    {
                        Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(this, true,
                            "TryRepairExtraFileDataColumns failed in TryOpenTemplateAndBeginLoadFoldersAsync",
                            fileDatabase.FilePath);
                        return new(false, string.Empty);
                    }
                    if (mismatch.LabelsToAdd.Count > 0 &&
                        !fileDatabase.TryRepairMissingFileDataColumns(mismatch.LabelsToAdd))
                    {
                        Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(this, true,
                            "TryRepairMissingFileDataColumns failed in TryOpenTemplateAndBeginLoadFoldersAsync",
                            fileDatabase.FilePath);
                        return new(false, string.Empty);
                    }
                }
                // else: "Continue loading" — extra-only columns ignored, safe to proceed.
            }

            // Check: the defaults stored in the FileData table's columns should match the template's (e.g., a default changed in the template editor).
            // The template update above has already brought the .ddb's template up to date (unless the user kept the original), so compare with that.
            // Done after the column check, and only when the columns match the template exactly: updating the defaults rebuilds the FileData table
            // from the template's columns, so a column the template lacks (kept by "Continue loading") would be lost, and one it has but the table
            // lacks would make the rebuild fail.
            if (fileDatabase.GetDataLabelsMissingFromFileDataTable().Count == 0 && fileDatabase.GetExtraColumnsInFileDataTable().Count == 0)
            {
                // Not cancellable: the open's cancel token (quickCheckCancel) is only for the integrity check
                // ReSharper disable once MethodSupportsCancellation
                Dictionary<string, string> columnDefaults = await Task.Run(() => fileDatabase.SchemaGetColumnsAndDefaultValues(DBTables.FileData)).ConfigureAwait(true);
                if (columnDefaults != null && columnDefaults.Any(pair => fileDatabase.IsFileDataColumnDefaultOutOfDate(pair.Key, pair.Value)))
                {
                    fileDatabase.UpgradeFileDBSchemaDefaultsFromTemplate();
                }
            }

            // Finish any rename of files (Folder editor | Rename files...) that was interrupted, e.g. by a crash or power cut,
            // so the files and the database match before anything checks for missing files
            if (System.IO.File.Exists(FileRenamer.JournalPath(fileDatabase)))
            {
                await ShowStepAsync("Finishing an interrupted rename of files...", true);
            }
            FileRenamer.RenameResult renameRecovery = FileRenamer.Recover(fileDatabase);
            if (renameRecovery != null)
            {
                // Files on disk may have been renamed, which the database check can't see, so no more Cancel
                openUnchangedCheck?.MarkModified("an interrupted rename was recovered");
                Mouse.OverrideCursor = null;
                // A Windows message box isn't noticed as a dialog by the busy indicator, so hide it here (see OpeningDialogShowing)
                OpeningDialogShowing(true);
                try
                {
                    MessageBox.Show(this, renameRecovery.Message,
                        renameRecovery.Success ? "An interrupted rename was finished" : "An interrupted rename couldn't be finished",
                        MessageBoxButton.OK, renameRecovery.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
                }
                finally
                {
                    OpeningDialogShowing(false);
                }
            }

            // Likewise finish, or put back, a folder editor change (moving or renaming a folder, or moving files into new folders) that was
            // interrupted between changing the disk and updating the database, e.g., by a crash or a lost connection to a file server
            if (FolderEditJournal.Exists(fileDatabase))
            {
                await ShowStepAsync("Finishing an interrupted folder change...", true);
            }
            FolderEditJournal.RecoveryResult folderEditRecovery = FolderEditJournal.Recover(fileDatabase);
            if (folderEditRecovery != null)
            {
                // Folders or files on disk may have been moved or renamed, which the database check can't see, so no more Cancel
                openUnchangedCheck?.MarkModified("an interrupted folder editor change was recovered");
                Mouse.OverrideCursor = null;
                // A Windows message box isn't noticed as a dialog by the busy indicator, so hide it here (see OpeningDialogShowing)
                OpeningDialogShowing(true);
                try
                {
                    MessageBox.Show(this, folderEditRecovery.Message,
                        folderEditRecovery.Success ? "An interrupted folder editor change was finished" : "An interrupted folder editor change couldn't be finished",
                        MessageBoxButton.OK, folderEditRecovery.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
                }
                finally
                {
                    OpeningDialogShowing(false);
                }
            }

            // Cancelling: checkpoint K4b, after the column repairs, the defaults sync and the recoveries above (which may have written), just
            // before the missing-folders scan. If the open can still be cancelled here, Cancel stops the scan before its next folder: that is
            // safe, as the scan only reads, and nothing writes between here and the end of the scan. Otherwise the scan runs as always.
            await ShowStepAsync("Checking that your image folders exist...", true);
            if (await OpenCancelCheckpointAsync())
            {
                return OpenCancelledExit(fileDatabase);
            }
            CancellationToken missingFoldersCancel = openCancelSource?.Token ?? CancellationToken.None;

            // Check: if there are any missing folders as specified by the relative paths, ask the user to try to locate those folders.
            // The token goes to the scan, not to Task.Run: a cancel before the task started would then throw, rather than stop the scan
            // ReSharper disable once MethodSupportsCancellation
            int missingFoldersCount = await Task.Run(() => GetMissingFolders(fileDatabase, null, missingFoldersCancel).Count).ConfigureAwait(true);
            if (missingFoldersCancel.IsCancellationRequested)
            {
                // The user cancelled during the scan, so its result is incomplete and isn't used. The files are unchanged:
                // that was confirmed at K4b, and the scan only reads.
                return OpenCancelledExit(fileDatabase);
            }
            if (missingFoldersCount > 0)
            {
                Dialogs.MissingFoldersInformationDialog(this, missingFoldersCount);
            }

            // Cancelling: checkpoint K5, the last one. After it the user interface is built for the image set, so Cancel ends here.
            if (await OpenCancelCheckpointAsync())
            {
                return OpenCancelledExit(fileDatabase);
            }
            OpenCancelEnd();
            await ShowStepAsync("Setting up the data entry controls...");

            // Set the window title with the file path, truncated to fit the current title bar width.
            Title = Defaults.MainWindowBaseTitle + " (" + Util.FilesFolders.TruncateFileNameForDisplay(fileDatabase.FilePath, GetTitlePathCharLimit()) + ")";

            // Generate and render the data entry, regardless of whether there are actually any files in the files database.
            DataHandler = new(fileDatabase);
            DataEntryControls.CreateControls(fileDatabase, DataHandler);
            SetUserInterfaceCallbacks();
            MarkableCanvas.DataEntryControls = DataEntryControls; // so the markable canvas can access the controls
            DataHandler.MarkableCanvas = MarkableCanvas;

            // Initialize the MetadataDataHandler
            MetadataDataHandler = new(fileDatabase);

            // ---------------------
            // Database Maintenance:
            // ---------------------

            // Try updating the IDs of the File databases if the IDs are really large.
            // IDs can be up to Long.MaxValue, we really don't want to get close to that so we try to restrict it to around Int32.MaxValue
            // This tries to mitigate the issue of multiple merges producing very large IDs that are close to the maximum supported by SQLite.
            long maxID = fileDatabase.GetValueFromLastInsertedRow(DBTables.FileData, DatabaseColumn.ID);
            if (maxID > int.MaxValue)
            {
                // Look up the current file's identity before IDs are remapped so we can
                // find it again afterward. FileTable isn't loaded yet so we query directly.
                long priorMostRecentFileID = fileDatabase.ImageSet.MostRecentFileID;
                (string priorRelativePath, string priorFile) = priorMostRecentFileID != DatabaseValues.InvalidID
                    ? fileDatabase.GetRelativePathAndFileFromID(priorMostRecentFileID)
                    : (null, null);

                Mouse.OverrideCursor = Cursors.Wait;
                BusyCancelIndicator.Reset(true);
                BusyCancelIndicator.EnableForDatabaseMaintenance(true);

                await FileDatabase.ResetIDsAndVacuumAsync(fileDatabase.Database);
                // We need to refresh the markers table to refresh the IDs.
                fileDatabase.RefreshMarkers();
                BusyCancelIndicator.Reset(false);
                Mouse.OverrideCursor = null;

                // Resolve the new sequential ID for the pre-reset current file and update
                // MostRecentFileID so OnFolderLoadingCompleteAsync navigates to the right place.
                // Fall back to InvalidID if the file no longer exists (e.g., deleted in merge).
                if (!string.IsNullOrEmpty(priorFile))
                {
                    long newID = fileDatabase.GetFileIDFromRelativePathAndFile(priorRelativePath, priorFile);
                    fileDatabase.ImageSet.MostRecentFileID = newID > 0 ? newID : DatabaseValues.InvalidID;
                }
            }

            // Record the version number of the currently executing version of Timelapse only if its greater than the one already stored in the ImageSet Table.
            // This will indicate the latest timelapse version that is compatable with the database structure. 
            string lastRecordedBackwardsCompatabilityVersion = DataHandler.FileDatabase.ImageSet.BackwardsCompatability;
            string currentVersionNumberAsString = VersionChecks.GetTimelapseCurrentVersionNumber().ToString();
            bool syncImageSetRequired = false;
            if (VersionChecks.IsVersion1GreaterThanVersion2(currentVersionNumberAsString, DataHandler.FileDatabase.ImageSet.VersionCompatability))
            {
                DataHandler.FileDatabase.ImageSet.VersionCompatability = currentVersionNumberAsString;
                syncImageSetRequired = true;
            }

            if (VersionChecks.IsVersion1GreaterThanVersion2(Constant.DatabaseValues.VersionNumberBackwardsCompatible, lastRecordedBackwardsCompatabilityVersion))
            {
                DataHandler.FileDatabase.ImageSet.BackwardsCompatability = Constant.DatabaseValues.VersionNumberBackwardsCompatible;
                syncImageSetRequired = true;
            }

            if (syncImageSetRequired)
            {
                DataHandler.FileDatabase.UpdateSyncImageSetToDatabase();
            }

            // Do the same for the template database
            if (VersionChecks.IsVersion1GreaterThanVersion2(currentVersionNumberAsString, templateDatabase.GetTemplateVersionCompatibility()))
            {
                templateDatabase.SetTemplateVersionCompatibility(currentVersionNumberAsString);
                //DataHandler.FileDatabase.UpdateSyncImageSetToDatabase();
            }

            // Check: if the root folder stored in the database is different from the actual root folder update its database value.
            CheckAndUpdateRootFolderIfNeeded(fileDatabase);

            // Create an index on RelativePath, File,and RelativePath/File if it doesn't already exist
            // This is really just a version check in case old databases don't have the index created,
            // Newer databases (from 2.2.4.4 onwards) will have these indexes created and updated whenever images are loaded or added for the first time.
            // If the index exists, this is a very cheap operation so there really is no need to do it by a version number check.
            // TODO This may be redundant as it already exists in TryBeginImageFolderLoad ... perhapse we should move it to OnFolderLoadingComplete and only invoke it once?
            DataHandler.FileDatabase.IndexCreateForFileAndRelativePathIfNeeded();

            // --------------
            // Loading Images
            // --------------
            // If this is a new image database, try to load images (if any) from the folder...  
            if (importImagesAsNewDDBFile)
            {
                if (false == await TryBeginImageFolderLoadAsync(RootPathToImages, RootPathToImages, true).ConfigureAwait(true))
                {
                    if (SqlErrorState.HasError)
                    {
                        SQLiteWrapper.ResetAllReadErrorState();
                    }
                    return new(false, fileDatabaseFilePath);
                }
            }
            else
            {
                // Reading the image data (and the recognition data), then showing the first image
                await ShowStepAsync("Reading the image data...", true);
                await OnFolderLoadingCompleteAsync(false).ConfigureAwait(true);
                NotifyIfFoldersDontFitLevels();
            }
            if (SqlErrorState.HasError)
            {
                SQLiteWrapper.ResetAllReadErrorState();
            }
            return new(true, string.Empty);
        }

        #endregion

        #region Folder structure check when opening an image set
        // When an existing image set is opened, say in a notification if its files' folders don't fit the folder levels (files belong only in
        // folders at the lowest level). Only with two or more levels (with one, sub-folders aren't flagged). It is quick, as it uses only the
        // folders in Timelapse's data (not the disk): one indexed query, then each folder's depth from its path.
        private void NotifyIfFoldersDontFitLevels()
        {
            try
            {
                if (DataHandler?.FileDatabase is not { MetadataInfo.RowCount: >= 2 } fileDatabase)
                {
                    return;
                }
                int levels = fileDatabase.MetadataInfo.RowCount;
                bool anyFolderDoesntFit = fileDatabase.GetDistinctValuesInColumn(DBTables.FileData, DatabaseColumn.RelativePath)
                    .Select(value => value?.ToString() ?? string.Empty)
                    .Any(path => (string.IsNullOrEmpty(path) ? 1 : path.Split(Path.DirectorySeparatorChar).Length + 1) != levels);
                if (anyFolderDoesntFit)
                {
                    ToastNotifier.ShowWarning($"Your folder structure doesn't conform to your folder levels.{Environment.NewLine}To fix it, use Edit | Folder Editor.",
                        new NotificationOptions { ShowCloseButton = true, CloseAfter = 10000 });
                }
            }
            catch (Exception ex)
            {
                TracePrint.CatchException(ex.Message);
            }
        }
        #endregion

        #region TryBeginImageFolderLoad
        // True from when a folder load starts in the background until it completes or is cancelled.
        // Callers that return as soon as the load has started (e.g., DoLoadImages) check it so that they don't reset the busy indicator,
        // as that would hide it and replace the cancellation source while files are still being loaded.
        private bool isFolderLoadInProgress;

        // Set when the user chose, in the folder structure check, to open the folder editor once the files are loaded
        private bool openFolderEditorAfterLoad;

        // Note: HandleProcessCorruptedStateExceptions attribute removed as it's obsolete in .NET 8
        // out parameters can't be used in anonymous methods, so a separate pointer to backgroundWorker is required for return to the caller
        private async Task<bool> TryBeginImageFolderLoadAsync(string imageSetFolderPath, string selectedFolderPath, bool isFirstTimeLoad)
        {
            List<FileInfo> filesToAdd = [];
            bool isCancelled = false;
            openFolderEditorAfterLoad = false;

            // Generate FileInfo list for every single image / video file in the folder path (including subfolders). These become the files to add to the database
            // PERFORMANCE - takes modest but noticable time to do if there are a huge number of files, and much longer on slow drives.
            // So it is done in the background, with the busy indicator showing what is happening. Afterwards the busy indicator is
            // returned to how it was, so the rest of this method behaves as it did before.
            List<string> foldersWithImagesOrVideos = [];
            bool savedIsBusy = BusyCancelIndicator.IsBusy;
            bool savedUseStaticProgressBar = BusyCancelIndicator.UseStaticProgressBar;
            bool savedIsIndeterminate = BusyCancelIndicator.IsIndeterminate;
            string savedMessage = BusyCancelIndicator.Message;
            bool savedCancelButtonIsEnabled = BusyCancelIndicator.CancelButtonIsEnabled;
            string savedCancelButtonText = BusyCancelIndicator.CancelButtonText;
            BusyCancelIndicator.IsBusy = true;
            BusyCancelIndicator.UseStaticProgressBar = false;
            BusyCancelIndicator.IsIndeterminate = true;
            BusyCancelIndicator.Message = "Finding the image and video files in the folder and its subfolders. Please wait...";
            BusyCancelIndicator.CancelButtonIsEnabled = false;
            BusyCancelIndicator.CancelButtonText = "Finding files...";
            try
            {
                await Task.Run(() => FilesFolders.GetAllImageAndVideoFilesInFolderAndSubfolders(selectedFolderPath, filesToAdd, foldersWithImagesOrVideos)).ConfigureAwait(true);
            }
            finally
            {
                BusyCancelIndicator.IsBusy = savedIsBusy;
                BusyCancelIndicator.UseStaticProgressBar = savedUseStaticProgressBar;
                BusyCancelIndicator.IsIndeterminate = savedIsIndeterminate;
                BusyCancelIndicator.Message = savedMessage;
                BusyCancelIndicator.CancelButtonIsEnabled = savedCancelButtonIsEnabled;
                BusyCancelIndicator.CancelButtonText = savedCancelButtonText;
            }

            // CHECK LEVELS
            // Strip the root folder path off the folders list
            int levels = templateDatabase.GetMetadataInfoTableMaxLevel();
            List<string> relativePathFolderList = [];
            // With only one level (the root folder), sub-folders with files aren't checked: every file is still under the root folder
            if (levels > 1 && foldersWithImagesOrVideos.Count > 0)
            {
                int rootPathFolderCount = imageSetFolderPath.Split(Path.DirectorySeparatorChar).Length;
                int rootPathLength = imageSetFolderPath.Length;
                List<Tuple<string, int>> divergentFolders = []; // path, number of levels in path
                foreach (string path in foldersWithImagesOrVideos)
                {
                    int relativeImageFolderCount = path.Split(Path.DirectorySeparatorChar).Length - rootPathFolderCount + 1;
                    if (relativeImageFolderCount != levels)
                    {
                        divergentFolders.Add(new(path[rootPathLength..], relativeImageFolderCount));
                    }
                    relativePathFolderList.Add(path[rootPathLength..].TrimStart(Path.DirectorySeparatorChar));
                }

                if (divergentFolders.Count > 0)
                {
                    Mouse.OverrideCursor = null;
                    MetadataFolderComplianceViewer dialog = new(this, DataHandler.FileDatabase, relativePathFolderList, DataHandler.FileDatabase.MetadataInfo, true);
                    if (false == dialog.ShowDialog())
                    {
                        Mouse.OverrideCursor = null;
                        return false;
                    }
                    openFolderEditorAfterLoad = dialog.OpenFolderEditorRequested;
                }
            }
            // END CHECK LEVELS

            if (filesToAdd.Count == 0)
            {
                // No images were found in the root folder or subfolders, so there is nothing to do
                Dialogs.ImageSetLoadingNoImagesOrVideosWereFoundDialog(this, selectedFolderPath);
                Mouse.OverrideCursor = null;
                return false;
            }

            // When set, Timelapse will ask the user which metadata fields to extract whenever there is an attempt to add images
            if (State.ImageMetadataAskOnLoad)
            {
                Cursor cursor = Mouse.OverrideCursor;
                FileMetadataPopulateAllOnLoad populateField = new(this, DataHandler.FileDatabase, filesToAdd[0].FullName);
                if (ShowDialogAndCheckIfChangesWereMade(populateField))
                {
                    State.MetadataOnLoad = populateField.ImageMetadataOnLoad;
                }
                Mouse.OverrideCursor = cursor;
            }

            // Load all the files (matching allowable file types) found in the folder
            //#pragma warning disable CA2000 // Dispose objects before losing scope. Reason: Not required as Dispose on BackgroundWorker doesn't do anything
            BackgroundWorker backgroundWorker = new()
            {
                WorkerReportsProgress = true
            };
            //#pragma warning restore CA2000 // Dispose objects before losing scope

            // folderLoadProgress contains data to be used to provide feedback on the folder loading state
            FolderLoadProgress folderLoadProgress = new(filesToAdd.Count)
            {
                TotalPasses = 2,
                CurrentPass = 1
            };

            //
            // Do work
            //
            backgroundWorker.DoWork += (_, _) =>
            {
                ImageSetLoader loader = new(imageSetFolderPath, filesToAdd, DataHandler);
                backgroundWorker.ReportProgress(0, folderLoadProgress);

                // If the DoWork delegate is async, this is considered finished before the actual image set is loaded.
                // Instead of an async DoWork and an await here, wait for the loading to finish.
                loader.LoadAsync(backgroundWorker.ReportProgress, folderLoadProgress, 500).Wait();
                // Pass the skipped-files list through UserState rather than a shared captured
                // variable, eliminating the data race between this (background) thread writing
                // the reference and the ProgressChanged handler (UI thread) reading it.
                backgroundWorker.ReportProgress(0, loader.ImagesSkippedAsFilePathTooLong);
            };

            //
            // ProgressChanged
            //
            backgroundWorker.ProgressChanged += (_, ea) =>
            {
                // this gets called on the UI thread
                ImageSetPane.IsActive = true;

                if (ea.UserState is List<string> { Count: > 0 } skipped)
                {
                    Dialogs.FilePathTooLongDialog(this, skipped);
                }
                string message;
                if (isCancelled)
                {
                    // The user has cancelled the load
                    // I suspect this never gets displayed as progress changed should be surpressed after a cancel, but just in case.
                    message = "Cancelling...";
                }
                else
                {
                    message = (folderLoadProgress.TotalPasses > 1) ? $"Pass {folderLoadProgress.CurrentPass}/{folderLoadProgress.TotalPasses}{Environment.NewLine}"
                        : string.Empty;
                    if (folderLoadProgress.CurrentPass == 1 && folderLoadProgress.CurrentFile == folderLoadProgress.TotalFiles)
                    {
                        // I suspect this never gets displayed, but just in case.
                        message =
                            $"{message}Finalizing analysis of {folderLoadProgress.TotalFiles} files - could take several minutes ";
                    }
                    else
                    {
                        string what = (folderLoadProgress.CurrentPass == 1) ? "Analyzing file" : "Adding files to database";
                        message = (folderLoadProgress.CurrentPass == 2 && folderLoadProgress.CurrentFile == 0)
                            ? $"{message}{what} ..."
                            : $"{message}{what} {folderLoadProgress.CurrentFile} of {folderLoadProgress.TotalFiles}";
                    }
                }

                // Enable the cancel button only on Pass 1.
                // SAULXXX I suppose we could do it on Pass 2 as well,
                //         but since the database is already being updated (and because its relatively fast), we may as well keep on going.
                //         If I do decide to do so, we will have to somehow have to act on the cancellation token in the database update code.
                bool enableCancelButton = folderLoadProgress.CurrentPass <= 1;
                UpdateFolderLoadProgress(BusyCancelIndicator, folderLoadProgress.BitmapSource, ea.ProgressPercentage, message, enableCancelButton, false);
                StatusBar.SetCurrentFile(folderLoadProgress.CurrentFile);
                StatusBar.SetCount(folderLoadProgress.TotalFiles);
            };

            //
            // RunWorkerCompleted
            //
            backgroundWorker.RunWorkerCompleted += async (_, ea) =>
            {
                isFolderLoadInProgress = false;

                // BackgroundWorker aborts execution on an exception and transfers it to completion for handling
                // If something went wrong rethrow the error so the user knows there's a problem.  Otherwise what would happen is either 
                //  1) some or all of the folder load file scan progress displays but no files get added to the database as the insert is skipped
                //  2) only some of the files get inserted and the rest are silently dropped
                // Both of these outcomes result in quite poor user experience and are best avoided.
                if (ea.Error != null)
                {
                    throw new FileLoadException("Folder loading failed unexpectedly.  See inner exception for details.", ea.Error);
                }

                if (GlobalReferences.CancelTokenSource.IsCancellationRequested)
                {
                    // Debug.Print("Cancelled: In BackgroundWorkerCompleted");
                    isCancelled = true;
                    // Stop the ExifToolManager if it was invoked while loading files, which can occurs when populating metadata to a file via the EXIFTool on load.
                    //this.State.ExifToolManager.Stop();

                    if (isFirstTimeLoad)
                    {
                        // If the cancel occured when loading images for the first time, we need to do some minimal cleanup
                        // Reset everything to the Timelapse initial state with no image set loaded. This includes:
                        // - closing the image set
                        // - deleting the .ddb file (as its initial load was never completed)

                        // Get the .ddb file path as we will be deleting it.
                        string filePathToDelete = DataHandler?.FileDatabase != null && System.IO.File.Exists(DataHandler.FileDatabase.FilePath)
                        ? DataHandler.FileDatabase.FilePath
                        : string.Empty;

                        CloseImageSet();
                        State.ExifToolManager.Stop();
                        BusyCancelIndicator.Reset(false);
                        FileNavigatorSlider.Visibility = Visibility.Visible;
                        StatusBar.SetMessage("Cancelled loading of image set");
                        Mouse.OverrideCursor = null;
                        FilesFolders.TryDeleteFileIfExists(filePathToDelete);
                        return;
                    }
                }

                // Create an index on RelativePath, File,and RelativePath/File if it doesn't already exist
                DataHandler.FileDatabase.IndexCreateForFileAndRelativePathIfNeeded();

                // Show the file slider
                FileNavigatorSlider.Visibility = Visibility.Visible;

                await OnFolderLoadingCompleteAsync(true).ConfigureAwait(true);


                // Do some final things
                // Note that if the magnifier is enabled, we temporarily hide so it doesn't appear in the background 
                bool saveMagnifierState = MarkableCanvas.MagnifiersEnabled;
                MarkableCanvas.MagnifiersEnabled = false;
                MarkableCanvas.MagnifiersEnabled = saveMagnifierState;

                // Stop the ExifToolManager if it was invoked while loading files, which can occurs when populating metadata to a file via the EXIFTool on load.
                State.ExifToolManager.Stop();

                BusyCancelIndicator.Reset(false); // Hide the busy indicator and reset the cancel token

                StatusBar.SetMessage(isCancelled
                    ? "Cancelled adding files to image set "
                    : "Loading completed");
                Mouse.OverrideCursor = null;

                // The user chose to fix the folder structure once the files are loaded
                if (openFolderEditorAfterLoad)
                {
                    openFolderEditorAfterLoad = false;
                    if (false == isCancelled)
                    {
                        await MenuItemFolderEditor_ClickAsync();
                    }
                }
            };

            // Background worker initialization
            // Set up the user interface to show feedback
            FileNavigatorSlider.Visibility = Visibility.Collapsed;
            BusyCancelIndicator.IsBusy = true; // Display the busy indicator
            BusyCancelIndicator.UseStaticProgressBar = false; // Show the load's progress, rather than the static bar a caller may have shown while preparing it
            StatusBar.SetMessage("Loading image set. Please wait...");

            // Do the work.
            // Any cleanup is done in the BackgroundWorkerCompleted, including displaying the various final messages.
            // Start with a cancellation source that hasn't been cancelled, as a previous operation may have left the global one cancelled.
            // This is the source the busy indicator's Cancel button cancels, and it is not replaced until the load completes.
            GlobalReferences.CancelTokenSource = new();
            isFolderLoadInProgress = true;
            backgroundWorker.RunWorkerAsync();
            return true;
        }
        #endregion

        #region UpdateFolderLoadProgress
        private void UpdateFolderLoadProgress(BusyCancelIndicator theBusyCancelIndicator, BitmapSource bitmap, int percent, string message, bool isCancelEnabled, bool isIndeterminate)
        {
            if (bitmap != null)
            {
                MarkableCanvas.SetNewImage(bitmap, null);
            }

            // Check the arguments for null 
            ThrowIf.IsNullArgument(theBusyCancelIndicator, nameof(theBusyCancelIndicator));

            // Set it as a progressive or indeterminate bar
            theBusyCancelIndicator.IsIndeterminate = isIndeterminate;

            // Set the progress bar position (only visible if determinate)
            theBusyCancelIndicator.Percent = percent;

            // Update the text message
            theBusyCancelIndicator.Message = message;

            // Update the cancel button to reflect the cancelEnabled argument
            theBusyCancelIndicator.CancelButtonIsEnabled = isCancelEnabled;
            theBusyCancelIndicator.CancelButtonText = isCancelEnabled ? "Cancel" : "Writing data...";
        }
        #endregion

        #region OnFolderLoadingCompleteAsync
        /// <summary>
        /// When folder loading has completed add callbacks, prepare the UI, set up the image set, and show the image.
        /// </summary>
        private async Task OnFolderLoadingCompleteAsync(bool filesJustAdded)
        {
            // Show the image, hide the load button, and make the feedback panels visible
            ImageSetPane.IsActive = true;
            FileNavigatorSlider_EnableOrDisableValueChangedCallback(false);
            MarkableCanvas.Focus(); // We start with this having the focus so it can interpret keyboard shortcuts if needed. 

            // Adjust the visibility of the CopyPreviousValuesButton. Copyable controls will preview/highlight as one enters the CopyPreviousValuesButton
            CopyPreviousValuesButton.Visibility = Visibility.Visible;
            DataEntryControlPanel.IsVisible = true;

            // Show the File Player
            FilePlayer.Visibility = Visibility.Visible;

            // Set whether detections actually exist at this point.
            GlobalReferences.DetectionsExists = DataHandler.FileDatabase.DetectionsExists(true);

            // Sets the default bounding box threshold, either by using a default or reading it from the detection database table (if it exists)
            State.BoundingBoxDisplayThresholdResetToValueInDataBase();

            // Get the QuickPaste JSON from the database and populate the QuickPaste data structure with it
            quickPasteEntries = QuickPasteOperations.QuickPasteEntriesFromJSON(DataHandler.FileDatabase, DataHandler.FileDatabase.ImageSet.QuickPasteAsJSON);

            DataHandler.FileDatabase.FileSelectionEnum = DataHandler.FileDatabase.GetCustomSelectionFromJSON();
            if (DataHandler.FileDatabase.Database.TableExists(DBTables.Detections))
            {
                // Populate the detection categories
                DataHandler.FileDatabase.CreateDetectionCategoriesDictionaryIfNeeded();
                DataHandler.FileDatabase.CreateClassificationCategoriesDictionaryIfNeeded();
            }

            // If recognitions are selected, we set the over-ride of which bounding boxes are displayed by expanding the range to include the selection confidence values.
            CustomSelection.SetDetectionRanges(DataHandler.FileDatabase.CustomSelection.RecognitionSelections);

            // if this is completion of an existing .ddb open, set the current selection and the image index to the ones from the previous session with the image set
            // also if this is completion of import to a new .ddb
            long mostRecentFileID = DataHandler.FileDatabase.ImageSet.MostRecentFileID;

            if (filesJustAdded && (DataHandler.ImageCache.CurrentRow != DatabaseValues.InvalidRow && DataHandler.ImageCache.CurrentRow != DatabaseValues.InvalidRow))
            {
                // if this is completion of an add to an existing image set stay on the image, ideally, shown before the import
                if (DataHandler.ImageCache.Current != null)
                {
                    mostRecentFileID = DataHandler.ImageCache.Current.ID;
                }
                // This is heavier weight than desirable, but it's a one off.
                DataHandler.ImageCache.TryInvalidate(mostRecentFileID);
            }

            // PERFORMANCE - Initial but necessary Selection done in OnFolderLoadingComplete invoking this.FilesSelectAndShow to display selected image set 
            // PROGRESSBAR - Display a progress bar on this (and all other) calls to FilesSelectAndShow after a delay of (say) .5 seconds.
            await FilesSelectAndShowAsync(mostRecentFileID, DataHandler.FileDatabase.FileSelectionEnum).ConfigureAwait(true);

            // Add the metadata folders
            // Initialize FolderMetadata
            // - if there is any metadata, it will display tabs for those, otherwise only the instructions tab
            DataHandler.FileDatabase.CreateFolderMetadataTablesIfNeeded();
            DataHandler.FileDatabase.MetadataTableLoadRowsFromDatabase();
            MetadataUI.InitalizeFolderMetadataTabs();
            MetadataUI.RelativePathToCurrentImage = null;
            MetadataUI.RelativePathToCurrentImage = DataHandler.ImageCache.Current?.RelativePath;

            // A CamtrapDP data package is always needed, so it is created rather than waiting for the user to do it.
            // This also brings image sets created before this was done up to date.
            if (false == State.IsViewOnly && DataHandler.FileDatabase.MetadataTablesIsCamtrapDPStandard())
            {
                MetadataUI.CreateDataPackageIfNeeded();
            }

            // match UX availability to file availability
            EnableOrDisableMenusAndControls();

            // Reset the folder list used to construct the Select Folders menu
            this.MenuItemSelectByFolder_ResetFolderList();

            // Trigger updates to the datagrid pane, if its visible to the user.
            if (DataGridPane.IsVisible)
            {
                DataGridPane_IsActiveChanged(null, null);
            }

            // We have to do this again, to ensure that we have switched to the ImageSetPane
            ImageSetPane.IsActive = true;

            // Create  notification toasts UNLESS select or sort settings are the default ones.
            string sortMessage = ShowSortFeedback(true);

            this.ImageDogear = new(this.DataHandler);

            string selectMessage = "Select menu: is now displaying " + Environment.NewLine;
            // ReSharper disable once PossibleNullReferenceException
            switch (DataHandler.FileDatabase.FileSelectionEnum)
            {
                case FileSelectionEnum.All:
                    // As this is the default, don't bother displaying a notification
                    selectMessage = string.Empty;
                    break;
                case FileSelectionEnum.Folders:
                    selectMessage += "- Only files in the folder: " + DataHandler.FileDatabase.GetSelectedFolder;
                    break;
                case FileSelectionEnum.MarkedForDeletion:
                    selectMessage += "- Only files marked for deletion.";
                    break;
                case FileSelectionEnum.Custom:
                    selectMessage += "- Only a custom selection of your files.";
                    break;
                case FileSelectionEnum.Missing:
                    selectMessage += "- Only missing files in the current selection.";
                    break;
                default:
                    selectMessage += " Unknown, so make a selection.";
                    break;
            }

            var toastOptions = new NotificationOptions
            {
                // ShowCloseButton = false,
                CloseAfter = 8000 // 7 seconds
            };

            if (false == string.IsNullOrEmpty(selectMessage) && false == string.IsNullOrEmpty(sortMessage))
            {
                selectMessage += Environment.NewLine + Environment.NewLine;
            }

            if (false == string.IsNullOrEmpty(sortMessage))
            {
                // Combine the sort message with the select message
                selectMessage += "Sort menu:  files sorted by" + Environment.NewLine + "- " + sortMessage;
            }

            if (false == string.IsNullOrEmpty(selectMessage))
            {
                ToastNotifier.ShowInformation(selectMessage, toastOptions);
            }
        }

        #endregion

        #region Helpers
        // Given the location path of the template,  return:
        // - true if a database file was specified
        // - databaseFilePath: the path to the data database file (or null if none was specified).
        // - importImages: true when the database file has just been created, which means images still have to be imported.

        // The way this works. Given a root folder path (the templateDatabasePath)
        // - If there is only one ddb file, just use that 
        // - If there aren't any ddb files in the folder, then generate a file name that is the same as the template file (albeit with the ddb suffix)
        // - If there are several ddb files in the folder, ask the user to select one of them 
        // importImages will be true if its a new ddb database file, (meaning we should later ask the user to try to import some images)
        private bool TrySelectDatabaseFile(string templateDatabasePath, out string databaseFilePath, out bool importImages)
        {
            importImages = false;

            string databaseFileName;
            string directoryPath = Path.GetDirectoryName(templateDatabasePath);

            if (directoryPath == null)
            {
                // Null is returned if directory is a root drive (say) C:
                TracePrint.NullException(nameof(directoryPath));
                databaseFilePath = null;
                return false;
            }
            string[] fileDatabasePaths = Directory.GetFiles(directoryPath, "*.ddb");
            if (fileDatabasePaths.Length == 1)
            {
                // There is a single ddb file. Use that.
                databaseFileName = Path.GetFileName(fileDatabasePaths[0]); // Get the file name, excluding the path
            }
            else if (fileDatabasePaths.Length > 1)
            {
                // There is more than one ddb file. Ask the user which one they want to use
                ChooseFromListOfTimelapseFiles chooseDatabaseFile = new(this, fileDatabasePaths, templateDatabasePath);
                Cursor cursor = Mouse.OverrideCursor;
                Mouse.OverrideCursor = null;
                bool? result = chooseDatabaseFile.ShowDialog();
                Mouse.OverrideCursor = cursor;
                if (result == true)
                {
                    databaseFileName = chooseDatabaseFile.SelectedFile;
                }
                else
                {
                    // User cancelled .ddb selection
                    databaseFilePath = null;
                    return false;
                }
            }
            else
            {
                // There are no existing .ddb files. Generate a ddb file name from the template file
                string templateDatabaseFileName = Path.GetFileName(templateDatabasePath);
                if (String.Equals(templateDatabaseFileName, File.DefaultTemplateDatabaseFileName, StringComparison.OrdinalIgnoreCase))
                {
                    databaseFileName = File.DefaultFileDatabaseFileName;
                }
                else
                {
                    databaseFileName = Path.GetFileNameWithoutExtension(templateDatabasePath) + File.FileDatabaseFileExtension;
                }
                importImages = true;
            }

            databaseFilePath = Path.Combine(directoryPath, databaseFileName);
            return true;
        }
        #endregion
    }
}
