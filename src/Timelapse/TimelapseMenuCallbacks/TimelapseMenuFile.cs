using DialogUpgradeFiles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.ControlsMetadata;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.Util;
using File = Timelapse.Constant.File;
using FilePathTypeEnum = Timelapse.Enums.FilePathTypeEnum;
using Path = System.IO.Path;
// Removed System.Windows.Forms dialog aliases - now using Microsoft.Win32 (WPF native) dialogs

// File Menu Callbacks
// ReSharper disable once CheckNamespace
namespace Timelapse
{
    public partial class TimelapseWindow
    {
        #region File Submenu Opening 
        private void File_SubmenuOpening(object sender, RoutedEventArgs e)
        {
            FilePlayer_Stop(); // In case the FilePlayer is going
            MenuItemRecentImageSets_RefreshItems();

            // Enable / disable various menu items depending on whether we are looking at the single image view or overview
            MenuItemExportThisImage.IsEnabled = IsDisplayingSingleImage();
            MenuItemExportSelectedImages.IsEnabled = IsFileDatabaseAvailable();
            MenuItemCopyFiles.IsEnabled = IsFileDatabaseAvailable();
            //MenuItemExportDataIntoImageFile.IsEnabled = IsFileDatabaseAvailable() && IsDisplayingSingleImage();
        }
        #endregion

        #region Menu stub to test some code

        private void MenuItemTestSomeCode_Click(object sender, RoutedEventArgs e)
        {
            // Test ExceptionShutdownDialog — shows the dialog with a synthetic exception and log file contents
            try
            {
                throw new InvalidOperationException("This is a synthetic test exception to verify ExceptionShutdownDialog.");
            }
            catch (Exception ex)
            {
                AppLog.Error("Test: Synthetic exception to verify ExceptionShutdownDialog.", ex);
                ExceptionShutdownDialog dialog = new(this, ex);
                dialog.ShowDialog();
                // Note: no Close() / Shutdown() here — this is a test only
            }
        }

        #endregion

        #region Template Editor
        /// <summary>
        /// Opens the Template Editor as a modeless window.
        /// If the Template Editor is already open, brings it to the foreground.
        /// The Template Editor was integrated from a standalone application into Timelapse.
        /// </summary>
        private void MenuItemSwitchToTheTemplateEditor_Click(object sender, RoutedEventArgs e)
        {
            if (IsFileDatabaseAvailable())
            {
                // Warn the user that Timelapse will close the current image set before doing the switch
                if (State.SuppressSwitchBetweenTimelapseAndEditorWarning == false &&
                    Dialogs.MenuFileSwitchBetweenTimelapseAndEditorWarningDialog(this, true) == false)
                {
                    return;
                }
                // Close the current image set
                CloseImageSet();
            }
            DoSwitchToTheTemplateEditor(null);
        }

        private void MenuItemSwitchToTheTemplateEditorOnCurrentFile_Click(object sender, RoutedEventArgs e)
        {
            // Capture the template path before closing the image set
            string templateFilePath = templateDatabase?.FilePath;
            if (State.SuppressSwitchBetweenTimelapseAndEditorWarning == false &&
                Dialogs.MenuFileSwitchBetweenTimelapseAndEditorWarningDialog(this, true) == false)
            {
                return;
            }
            CloseImageSet();
            DoSwitchToTheTemplateEditor(templateFilePath);
        }

        private void DoSwitchToTheTemplateEditor(string templateFilePath)
        {
            // Check if Template Editor is already open
            foreach (Window window in Application.Current.Windows)
            {
                if (window is TimelapseTemplateEditor.TemplateEditorWindow)
                {
                    window.Activate();
                    this.Hide();
                    return;
                }
            }

            // Create and show new Template Editor window
            this.TimelapseTemplateEditor = new()
            {
                Owner = this,
                TimelapseWindow = this,
                PendingTemplateFilePath = templateFilePath
            };
            this.TimelapseTemplateEditor.Show();
            this.Hide();
        }
        #endregion

        #region Loading and adding image sets
        // Load template, images, and video files...
        private async void MenuItemLoadImages_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItemLoadImages_ClickAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("MenuItemLoadImages: Unhandled exception while loading image set.", ex);
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItemLoadImages_ClickAsync()
        {
            if (isOpeningImageSet)
            {
                // An image set is already opening (the menu can still be reached from the keyboard during it): ignore this
                return;
            }
            if (TryGetTemplatePath(out string templateDatabasePath))
            {
                // If its not a valid template, display a dialog and abort
                if (false == Dialogs.DialogIsFileValid(this, templateDatabasePath))
                {
                    if (SqlErrorState.HasError)
                    {
                        SQLiteWrapper.ResetAllReadErrorState();
                    }
                    return;
                }
                if (false == await DoLoadImages(templateDatabasePath) && false == openWasCancelled)
                {
                    StatusBar.SetMessage("Aborted. Images were not added to the image set.");
                }
                Mouse.OverrideCursor = null;
            }
        }

        public async Task TryOpenTemplateAsync(string templatePath)
        {
            if (isOpeningImageSet || string.IsNullOrEmpty(templatePath) || !System.IO.File.Exists(templatePath))
            {
                // Nothing to open, or an image set is already opening
                return;
            }
            if (Dialogs.DialogIsFileValid(this, templatePath))
            {
                if (false == await DoLoadImages(templatePath) && false == openWasCancelled)
                {
                    StatusBar.SetMessage("Aborted. Images were not added to the image set.");
                }
            }
        }

        private async Task<bool> DoLoadImages(string templateDatabasePath)
        {
            AppLog.Initialize(Path.GetDirectoryName(templateDatabasePath));

            Tuple<bool, string> results = await OpenImageSetWithBusyIndicatorAsync(
                () => TryOpenTemplateAndBeginLoadFoldersAsync(templateDatabasePath, allowCancel: true)).ConfigureAwait(true);
            if (results.Item1 == false)
            {
                StatusBar.SetMessage(openWasCancelled
                    ? "Opening the image set was cancelled."
                    : "Aborted. Images were not added to the image set.");
                if (false == string.IsNullOrWhiteSpace(results.Item2))
                {
                    // This is a first time load of a ddb, as indicated by the non-empty returned result of the ddb file path to delete.
                    // Since its failed, try to delete the empty .ddb file as otherwise its existance can be confusing to the user.
                    FilesFolders.TryDeleteFileIfExists(results.Item2);
                }
                return false;
            }
            return true;
        }

        #region The busy indicator while an image set opens
        // True while an image set is opening (see OpenImageSetWithBusyIndicatorAsync). The busy indicator covers the window but doesn't
        // disable the menu, which can still be reached from the keyboard (e.g., Alt+F, L) whenever the open waits on background work
        // (such as the integrity check, which can take minutes on a network drive), so the ways of opening check this and do nothing:
        // a second open during the first would share and overwrite its state.
        private bool isOpeningImageSet;

        // Open an image set (from the File menu, the recent image sets list or the command line) with the busy indicator showing,
        // and hide it afterwards whichever way the open ends, including an exception (which used to leave it showing).
        // Only one open at a time: if one is already under way, this does nothing and returns a failure (callers check isOpeningImageSet first).
        private async Task<Tuple<bool, string>> OpenImageSetWithBusyIndicatorAsync(Func<Task<Tuple<bool, string>>> open)
        {
            if (isOpeningImageSet)
            {
                return new(false, string.Empty);
            }
            isOpeningImageSet = true;
            bool opened = false;
            try
            {
                await OpeningShowBusyIndicatorAsync();
                Tuple<bool, string> results = await open().ConfigureAwait(true);
                opened = results.Item1;
                return results;
            }
            finally
            {
                OpeningHideBusyIndicator(opened);
                isOpeningImageSet = false;
            }
        }

        // Show the busy indicator while an image set opens. Its Cancel button is disabled here; the open enables it while it can be
        // cancelled (see "Cancelling an open"). While it shows, it's hidden whenever a dialog is showing over it (see OpeningDialogShowing).
        private async Task OpeningShowBusyIndicatorAsync()
        {
            // Note that this was not originally showing the busy indicator,
            // but the messy code below now does that albeit without animating the progress bar
            Mouse.OverrideCursor = Cursors.Wait;
            BusyCancelIndicator.ResetAndEnableImmediately();
            BusyCancelIndicator.Message = "Opening the template...";
            BusyCancelIndicator.CancelButtonIsEnabled = false;
            BusyCancelIndicator.CancelButtonText = "Processing...";
            BusyCancelIndicator.UseStaticProgressBar = true;
            var renderTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler renderingHandler = null;
            renderingHandler = (_, _) =>
            {
                CompositionTarget.Rendering -= renderingHandler;
                renderTcs.TrySetResult(true);
            };
            CompositionTarget.Rendering += renderingHandler;
            await renderTcs.Task;
            OpeningDialogHookOn();
        }

        // Say in the busy indicator what the open is doing (e.g., "Checking database health..."). Only while the indicator shows for an
        // open (OpenImageSetWithBusyIndicatorAsync), so internal reopens, such as after undoing a merge check-in, are unaffected.
        // render: let the message be drawn before the next step, for a slow step that keeps the user interface busy until it ends.
        // The open already yields like this at its cancel checkpoints, and a second open is refused meanwhile (isOpeningImageSet).
        private async Task OpeningStepAsync(string message, bool render = false)
        {
            if (false == isOpeningImageSet)
            {
                return;
            }
            BusyCancelIndicator.Message = message;
            if (render)
            {
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        // After an image set opened (opened = true) or didn't: hide the busy indicator shown by OpeningShowBusyIndicatorAsync.
        // But if a new image set's files are still being loaded in the background, leave the busy indicator (and its cancellation
        // source) to the load, which resets it when it completes or is cancelled.
        private void OpeningHideBusyIndicator(bool opened)
        {
            OpeningDialogHookOff();
            Mouse.OverrideCursor = null;
            if (false == opened || false == isFolderLoadInProgress)
            {
                BusyCancelIndicator.Reset(false);
            }
        }

        // While an image set opens, the busy indicator is hidden whenever a dialog shows over it, and shown again when the dialog closes:
        // the dialog is what needs attention, and the indicator can't be used behind it anyway. Modal dialogs (ShowDialog) are noticed
        // through ComponentDispatcher, which includes dialogs shown by code deeper in the open; Windows message boxes aren't, so code
        // showing one during an open calls OpeningDialogShowing itself. Only the indicator's visibility changes (not reset), so its
        // Cancel button and cancellation source are unaffected.
        private bool isOpeningDialogHookOn;
        private int openingDialogDepth;                 // dialogs showing (one can open another)
        private bool isBusyIndicatorHiddenForDialog;

        private void OpeningDialogHookOn()
        {
            if (isOpeningDialogHookOn)
            {
                return;
            }
            isOpeningDialogHookOn = true;
            openingDialogDepth = 0;
            isBusyIndicatorHiddenForDialog = false;
            ComponentDispatcher.EnterThreadModal += OpeningDialog_EnterThreadModal;
            ComponentDispatcher.LeaveThreadModal += OpeningDialog_LeaveThreadModal;
        }

        private void OpeningDialogHookOff()
        {
            if (false == isOpeningDialogHookOn)
            {
                return;
            }
            ComponentDispatcher.EnterThreadModal -= OpeningDialog_EnterThreadModal;
            ComponentDispatcher.LeaveThreadModal -= OpeningDialog_LeaveThreadModal;
            isOpeningDialogHookOn = false;
            openingDialogDepth = 0;
            if (isBusyIndicatorHiddenForDialog)
            {
                isBusyIndicatorHiddenForDialog = false;
                BusyCancelIndicator.IsBusy = true;
            }
        }

        private void OpeningDialog_EnterThreadModal(object sender, EventArgs e)
        {
            OpeningDialogShowing(true);
        }

        private void OpeningDialog_LeaveThreadModal(object sender, EventArgs e)
        {
            OpeningDialogShowing(false);
        }

        // A dialog opened (isShowing) or closed while an image set is opening: hide the busy indicator when the first one opens,
        // and show it again when the last one closes. Does nothing when no image set is opening.
        private void OpeningDialogShowing(bool isShowing)
        {
            if (false == isOpeningDialogHookOn)
            {
                return;
            }
            if (isShowing)
            {
                if (openingDialogDepth++ == 0 && BusyCancelIndicator.IsBusy)
                {
                    isBusyIndicatorHiddenForDialog = true;
                    BusyCancelIndicator.IsBusy = false;
                }
                return;
            }
            if (openingDialogDepth == 0)
            {
                return;
            }
            if (--openingDialogDepth == 0 && isBusyIndicatorHiddenForDialog)
            {
                isBusyIndicatorHiddenForDialog = false;
                BusyCancelIndicator.IsBusy = true;
            }
        }
        #endregion

        // Load a recently used image set
        private async void MenuItemRecentImageSet_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItemRecentImageSet_ClickAsync(sender);
            }
            catch (Exception ex)
            {
                AppLog.Error("MenuItemRecentImageSet: Unhandled exception while loading recent image set.", ex);
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItemRecentImageSet_ClickAsync(object sender)
        {
            if (isOpeningImageSet)
            {
                // An image set is already opening (the menu can still be reached from the keyboard during it): ignore this
                return;
            }
            string recentTemplatePath = (string)((MenuItem)sender).ToolTip;

            // If its not a valid template, display a dialog and abort
            if (false == Dialogs.DialogIsFileValid(this, recentTemplatePath))
            {
                return;
            }

            // (A cancelled open has already said so in the status bar)
            if (false == await DoLoadImages(recentTemplatePath) && false == openWasCancelled)
            {
                StatusBar.SetMessage("Aborted. Images were not added to the image set.");
            }
            Mouse.OverrideCursor = null;
        }

        // Add Images to Image Set 
        private async void MenuItemAddImagesToImageSet_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (ShowFolderSelectionDialog(RootPathToImages, out string folderPath))
                {
                    Mouse.OverrideCursor = Cursors.Wait;
                    StatusBar.SetMessage("Adding images, please wait...");
                    await TryBeginImageFolderLoadAsync(RootPathToImages, folderPath, false);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("MenuItemAddImagesToImageSet: Unhandled exception while adding images to the image set.", ex);
                TracePrint.CatchException(ex.Message);
                StatusBar.SetMessage("Images could not be added to the image set.");
                Mouse.OverrideCursor = null;
            }
        }
        #endregion

        #region Updating Timelapse files
        // Invoke the Update Timelapse files program
        private void MenuItemUpgradeTimelapseFiles_Click(object sender, RoutedEventArgs e)
        {
            DialogUpgradeFilesAndFolders dialogUpdateFiles = new(this, string.Empty, VersionChecks.GetTimelapseCurrentVersionNumber().ToString());
            dialogUpdateFiles.ShowDialog();
        }
        #endregion

        #region Merging: Create an empty database
        // Create an empty Timelapse database based upon the template.
        // Abort if the template does not exist or cannot be opened, generating the various error messages as needed.
        // The empty file is normally used for merging.
        private async void MenuItemCreateEmptyDatabaseForMerging_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItemCreateEmptyDatabaseForMerging_ClickAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("MenuItemCreateEmptyDatabase: Unhandled exception while creating empty database for merging.", ex);
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItemCreateEmptyDatabaseForMerging_ClickAsync()
        {
            string abortMessage = "Aborted. Empty database was not created.";
            string successMessage = "Empty database created.";
            State.RecentlyOpenedTemplateFiles.TryGetMostRecent(out string initialFolder);

            // Get the desired template path of the database
            MergeCreateEmptyDatabase mergeCreateEmptyDatabase = new(this, initialFolder);
            if (false == mergeCreateEmptyDatabase.ShowDialog())
            {
                StatusBar.SetMessage(abortMessage);
                return;
            }
            string templateDatabasePath = mergeCreateEmptyDatabase.TemplateTdbPath;
            string destinationDdbPath = mergeCreateEmptyDatabase.EmptyDatabaseDdbPath;

            // Add the template to the recency list
            State.RecentlyOpenedTemplateFiles.SetMostRecent(templateDatabasePath);

            // Because a non-empty destination Ddb path was provided, it will just load that Ddb even if other Ddb's are available in that folder
            Mouse.OverrideCursor = Cursors.Wait;
            Tuple<bool, string> results = await TryOpenTemplateAndBeginLoadFoldersAsync(templateDatabasePath, destinationDdbPath, false).ConfigureAwait(true);
            if (results.Item1 == false)
            {
                StatusBar.SetMessage(abortMessage);
                if (false == string.IsNullOrWhiteSpace(results.Item2))
                {
                    // This is a first time load of a ddb, as indicated by the non-empty returned result of the ddb file path to delete.
                    // Since its failed, try to delete the empty .ddb file as otherwise its existance can be confusing to the user.
                    FilesFolders.TryDeleteFileIfExists(results.Item2);
                }
            }
            StatusBar.SetMessage(successMessage);
            Mouse.OverrideCursor = null;
        }
        #endregion

        #region Merging: Check in one or more databases into the master
        private async void MenuItemCheckInDatabases_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItemCheckInDatabases_ClickAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("MenuItemCheckInDatabases: Unhandled exception during database check-in.", ex);
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItemCheckInDatabases_ClickAsync()
        {
            // Capture the current file's identity before the merge — RelativePath + File
            // survive an ID remap; the ID itself does not.
            string premergeRelativePath = DataHandler.ImageCache.Current?.RelativePath;
            string premergeFile         = DataHandler.ImageCache.Current?.File;

            // A check-in is undone by putting back a copy of the database from just before it (the database as it then is being set aside for redoing it),
            // so first save any typing, and let any edit being saved finish, so that the copy holds everything
            await DataHandler.UndoWaitForPendingEditsAsync();

            MergeCheckinDatabaseFiles mergeSelectedDatabaseFiles =
                new(this,
                    DataHandler.FileDatabase.FilePath,
                    DataHandler.FileDatabase.Database,
                    DataHandler.FileDatabase);
            // The copy is made only once the user starts the check-in, not when the dialog opens, as a large database takes a while to copy.
            // If the dialog checks in more than once, the copy from before the first check-in is kept.
            FileDatabase fileDatabaseBeforeMerge = DataHandler.FileDatabase;
            string undoBeforeCopy = null;
            float? undoThresholdBefore = null;
            bool isMergeStarted = false;
            mergeSelectedDatabaseFiles.BeforeMerge = () =>
            {
                if (!isMergeStarted)
                {
                    isMergeStarted = true;
                    undoThresholdBefore = fileDatabaseBeforeMerge.UndoGetBoundingBoxThreshold();
                    undoBeforeCopy = fileDatabaseBeforeMerge.UndoTryCopyDatabase("before");
                }
            };
            bool? result = mergeSelectedDatabaseFiles.ShowDialog();
            int mergedCount = mergeSelectedDatabaseFiles.MergedDatabaseCount;
            List<string> mergedPaths = mergeSelectedDatabaseFiles.MergedDatabaseRelativePaths;
            if (isMergeStarted && (mergedCount == 0 || undoBeforeCopy == null))
            {
                // Not recorded (e.g., nothing was checked in, or the copy couldn't be made), so earlier edits can no longer be undone.
                // Cleared whenever a merge started, as it may have been partly done before being cancelled. Not if the dialog was just closed.
                DataHandler.FileDatabase.UndoHistory.Clear("Databases were checked in (merged)");
                if (undoBeforeCopy != null)
                {
                    FilesFolders.TryDeleteFileIfExists(undoBeforeCopy);
                }
                undoBeforeCopy = null;
            }
            if (result == false)
            {
                return;
            }

            // Reset a bunch of stuff here, as I am not sure if its handled in the OnFolderLoadingComplete method
            if (DataHandler.FileDatabase.CustomSelection?.RecognitionSelections != null)
            {
                DataHandler.FileDatabase.CustomSelection.RecognitionSelections.DetectionConfidenceLowerForUI = -1; // this forces it to use the default in the new JSON
            }

            if (DataHandler?.FileDatabase != null)
            {
                DataHandler.FileDatabase.RefreshMarkers();
                if (DataHandler.FileDatabase.DetectionsExists(true))
                {
                    // Resetting the detectionIDs as part of the merge means we need to refresh the detection table
                    await DataHandler.FileDatabase.RefreshDetectionsDataTableAsync();
                }
            }

            // Resolve the post-reset ID for the pre-merge current file.
            // Fall back to InvalidID if the file no longer exists (e.g., deleted during merge),
            // which OnFolderLoadingCompleteAsync treats as "go to first file".
            long postmergeFileID = DatabaseValues.InvalidID;
            if (!string.IsNullOrEmpty(premergeFile))
            {
                long found = DataHandler!.FileDatabase!.GetFileIDFromRelativePathAndFile(premergeRelativePath, premergeFile);
                if (found > 0)
                {
                    postmergeFileID = found;
                }
            }
            DataHandler!.FileDatabase!.ImageSet.MostRecentFileID = postmergeFileID;
            DataHandler!.ImageCache.Reset();

            // Since we are effectively doing a new image load, invoke this as it resets alot of things
            await OnFolderLoadingCompleteAsync(true);

            // Record the check-in as undoable. No copy of the database as it now is is made: undoing sets the database itself aside, under the after path, for redoing it.
            // Earlier edits stay undoable: they apply once the check-in is undone, when the database is again as it was before it.
            if (undoBeforeCopy != null && DataHandler?.FileDatabase != null)
            {
                DataHandler.FileDatabase.UndoRecordCheckIn($"Check in ({mergedCount:N0} {(mergedCount == 1 ? "database" : "databases")})", undoBeforeCopy, DataHandler.FileDatabase.UndoDatabaseCopyPath("after"), mergedPaths, undoThresholdBefore);
            }
        }
        #endregion

        #region Merging: Check out a database
        private void MenuItemCheckOutDatabase_Click(object sender, RoutedEventArgs e)
        {
            // Get the relative and full path to the desired sub-folder location 
            MergeCheckoutChooseSubfolder mergeCheckoutChooseSubfolder =
                new(this, DataHandler.FileDatabase.RootPathToDatabase, templateDatabase.FilePath, DataHandler, DataHandler.FileDatabase.IsShortcutToImageFolder ? DataHandler.FileDatabase.RootPathToImages : null);

            StatusBar.SetMessage(false == mergeCheckoutChooseSubfolder.ShowDialog()
                ? "Check out database aborted."
                : "Check out database succeeded.");
        }
        #endregion

        #region Export/Import image CSV file
        // Export data for this image set as a .csv file
        // Export data for this image set as a .csv file and preview in Excel
        private async void MenuItemExportCsv_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItemExportCsv_ClickAsync(sender);
            }
            catch (Exception ex)
            {
                AppLog.Error("MenuItemExportCsv: Unhandled exception during CSV export.", ex);
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItemExportCsv_ClickAsync(object sender)
        {
            if (State.SuppressSelectedCsvExportPrompt == false &&
                DataHandler.FileDatabase.FileSelectionEnum != FileSelectionEnum.All)
            {
                // Export data for this image set as a.csv file, but confirm, as only a subset will be exported since a selection is active
                if (Dialogs.MenuFileExportCSVOnSelectionDialog(this) == false)
                {
                    return;
                }
            }

            // Generate the candidate file name/path
            string csvFileName = Path.Combine(DataHandler.FileDatabase.RootPathToDatabase, File.CSVImageDataFileName);

            // Get the selected filepath from the user
            if (false == Dialogs.TryGetFileFromUserUsingSaveFileDialog(
                "Export and save your data as a CSV file",
                csvFileName,
                String.Format("CSV files (*{0})|*{0}", File.CsvFileExtension),
                File.CsvFileExtension,
                out string selectedCSVFilePath))
            {
                // Abort, as file selection is cancelled
                StatusBar.SetMessage("Csv file export cancelled.");
                return;
            }

            if (System.IO.File.Exists(selectedCSVFilePath) && new FileInfo(selectedCSVFilePath).Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                // The file exists but its read only...
                Dialogs.FileCantOpen(GlobalReferences.MainWindow, selectedCSVFilePath, true);
                StatusBar.SetMessage("Csv file export cancelled.");
                return;
            }

            // Backup the csv file if it exists, as the export will overwrite it.
            StatusBar.SetMessage(FileBackup.TryCreateBackup(RootPathToDatabase, selectedCSVFilePath)
                ? "Backup of csv file made."
                : "No csv file backup was made.");

            try
            {
                // Show the Busy indicator, with cancellation enabled
                BusyCancelIndicator.Reset(true);
                bool success = await CsvReaderWriter.ExportToCsv(DataHandler.FileDatabase, DataEntryControls, selectedCSVFilePath,
                        State.CSVDateTimeOptions, State.CSVInsertSpaceBeforeDates, State.CSVIncludeFolderColumn, State.CSVUseASCIIEncoding,DataHandler.FileDatabase.ImageSet.RootFolderName,
                        GlobalReferences.CancelTokenSource.Token);
                bool wasCancelled = GlobalReferences.CancelTokenSource.IsCancellationRequested;
                BusyCancelIndicator.Reset(false);
                if (!success)
                {
                    if (!wasCancelled) Dialogs.FileCantOpen(GlobalReferences.MainWindow, selectedCSVFilePath, true);
                    return;
                }
            }
            catch (Exception exception)
            {
                // Can't write the spreadsheet file
                Dialogs.MenuFileCantWriteSpreadsheetFileDialog(this, selectedCSVFilePath, exception.GetType().FullName, exception.Message);
                return;
            }
            if (SqlErrorState.HasError)
            {
                SQLiteWrapper.ResetAllReadErrorState();
            }

            MenuItem mi = (MenuItem)sender;
            if (mi == MenuItemExportAsCsvAndPreview)
            {
                // Show the file in excel
                // Create a process that will try to show the file

                if (selectedCSVFilePath != null)
                {
                    ProcessStartInfo processStartInfo = new()
                    {
                        UseShellExecute = true,
                        RedirectStandardOutput = false,
                        FileName = selectedCSVFilePath
                    };
                    if (ProcessExecution.TryProcessStart(processStartInfo) == false)
                    {
                        // Can't open excel
                        Dialogs.MenuFileCantOpenExcelDialog(this, selectedCSVFilePath);
                        return;
                    }
                }
                else
                {
                    // Can't open excel
                    Dialogs.MenuFileCantOpenExcelDialog(this, "<No file was indicated>");
                    return;
                }
            }
            else if (State.SuppressCsvExportDialog == false)
            {
                Dialogs.MenuFileCSVDataExportedDialog(this, selectedCSVFilePath);
            }
            StatusBar.SetMessage("Data exported to " + selectedCSVFilePath);
        }

        // Import data from a CSV file. Display instructions and error messages as needed.
        private async void MenuItemImportFromCsv_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItemImportFromCsv_ClickAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("MenuItemImportFromCsv: Unhandled exception during CSV import.", ex);
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItemImportFromCsv_ClickAsync()
        {
            if (State.SuppressCsvImportPrompt == false)
            {
                // Tell the user how importing CSV files work. Give them the opportunity to abort.
                if (Dialogs.MenuFileHowImportingCSVWorksDialog(this) == false)
                {
                    return;
                }
            }

            string csvFileName = Path.GetFileNameWithoutExtension(DataHandler.FileDatabase.FileName) + File.CsvFileExtension;
            if (Dialogs.TryGetFileFromUserUsingOpenFileDialog(
                                 "Select a .csv file to merge into the current image set",
                                 Path.Combine(DataHandler.FileDatabase.RootPathToDatabase, csvFileName),
                                 String.Format("Comma separated value files (*{0})|*{0}", File.CsvFileExtension),
                                 File.CsvFileExtension,
                                 out string csvFilePath) == false)
            {
                return;
            }

            // Create a backup database file
            StatusBar.SetMessage(
                FileBackup.TryCreateBackup(RootPathToDatabase, DataHandler.FileDatabase.FileName)
                    ? "Backup of data file made."
                    : "No data file backup was made.");

            try
            {
                // Show the Busy indicator, with cancellation enabled for Parts 1-4 of the import
                BusyCancelIndicator.Reset(true);

                // The import's writes (its rows, then each set of duplicates) are undone together as one step
                (CSVReadingResult, List<string>) resultAndImportErrors;
                bool isUndoGroup = DataHandler.FileDatabase.UndoHistory.BeginGroup(CsvReaderWriter.CsvImportUndoName);
                try
                {
                    resultAndImportErrors = await CsvReaderWriter.TryImportFromCsv(csvFilePath, DataHandler.FileDatabase, GlobalReferences.CancelTokenSource.Token).ConfigureAwait(true);
                }
                finally
                {
                    if (isUndoGroup)
                    {
                        DataHandler.FileDatabase.UndoHistory.EndGroup();
                    }
                }

                bool wasCancelled = GlobalReferences.CancelTokenSource.IsCancellationRequested;
                BusyCancelIndicator.Reset(false);

                if (wasCancelled)
                {
                    StatusBar.SetMessage("CSV file import cancelled.");
                    Dialogs.MenuFileImportCSVFileCancelledDialog(this);
                }
                else if (resultAndImportErrors.Item1 == CSVReadingResult.FileNotReadable)
                {
                    // Can't import CSV File
                    Dialogs.MenuFileImportCSVFileCannotBeReadDialog(this, Path.GetFileName(csvFilePath), resultAndImportErrors.Item2);
                }
                else if (resultAndImportErrors.Item1 == CSVReadingResult.NoDataPresent)
                {
                    Dialogs.MenuFileImportCSVFileNoDataPresentDialog(this, Path.GetFileName(csvFilePath), resultAndImportErrors.Item2);
                }
                else if (resultAndImportErrors.Item1 == CSVReadingResult.AbortedAsHeaderErrors)
                {
                    Dialogs.MenuFileImportCSVAbortedAsHeaderErrors(this, Path.GetFileName(csvFilePath), resultAndImportErrors.Item2);
                }
                else if (resultAndImportErrors.Item1 == CSVReadingResult.AbortedAsDataErrors)
                {
                    Dialogs.MenuFileImportCSVAbortedAsDataErrors(this, Path.GetFileName(csvFilePath), resultAndImportErrors.Item2);
                }
                else
                {
                    // Importing done.


                    // Reload the data
                    BusyCancelIndicator.IsBusy = true;
                    await FilesSelectAndShowAsync().ConfigureAwait(true);
                    BusyCancelIndicator.IsBusy = false;
                    StatusBar.SetMessage("CSV file imported.");
                    Dialogs.MenuFileCSVFileImportedDialog(this, Path.GetFileName(csvFilePath), resultAndImportErrors.Item2);
                }
            }
            catch (Exception exception)
            {
                // Can't import the .csv file for some unknown reason
                Dialogs.MenuFileCantImportCSVFileDialog(this, Path.GetFileName(csvFilePath), exception.Message);
            }
        }
        #endregion

        #region Export All data to CSV
        private async void MenuItem_ExportAllDataToCSV_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItem_ExportAllDataToCSV_ClickAsync();
            }
            catch (Exception ex)
            {
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItem_ExportAllDataToCSV_ClickAsync()
        {
            if (DataHandler?.FileDatabase == null) return;

            // If we are not viewing all files, generate a warning and exit.
            int filesTotalCount = DataHandler.FileDatabase.CountAllFilesMatchingSelectionCondition(FileSelectionEnum.All);
            int filesSelectedCount = DataHandler.FileDatabase.FileTable.RowCount;
            if (filesTotalCount != filesSelectedCount)
            {
                Dialogs.MenuFileExportRequiresAllFilesSelected(this, "all your data ");
                StatusBar.SetMessage("Export cancelled.");
                return;
            }

            // Get the folder path
            string initialFolderPath = DataHandler.FileDatabase.RootPathToDatabase;

            if (false == Dialogs.TryGetFolderFromUserUsingOpenFileDialog(
                    $"Select a folder to contain the {File.CsvExportFolder} folder and its csv files",
                    initialFolderPath, out string csvExportFolder))
            {
                StatusBar.SetMessage("Csv file export cancelled.");
                return;
            }

            // Create the export folder and ensure it exists
            csvExportFolder = Path.Combine(csvExportFolder, File.CsvExportFolder);
            if (false == Directory.Exists(csvExportFolder))
            {
                Directory.CreateDirectory(csvExportFolder);
            }

            // Lists used For error checking
            List<string> filesThatExist = [];
            List<string> filesThatExistReadOnly = [];

            // Compose the image file path
            string imageFilePath = Path.Combine(csvExportFolder, File.CSVImageDataFileName);
            if (System.IO.File.Exists(imageFilePath))
            {
                filesThatExist.Add(File.CSVImageDataFileName);
                if (new FileInfo(imageFilePath).Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    filesThatExistReadOnly.Add(File.CSVImageDataFileName);
                }
            }

            //Compose the folder level data files
            List<string> filesToBeWritten = [File.CSVImageDataFileName];
            foreach (MetadataInfoRow infoRow in DataHandler.FileDatabase.MetadataInfo)
            {
                string tentativeFileName = Path.Combine(csvExportFolder, infoRow.Alias + ".csv");
                string tempAlias = MetadataUI.CreateTemporaryAliasIfNeeded(infoRow.Level, infoRow.Alias);
                filesToBeWritten.Add(tempAlias + ".csv");
                if (System.IO.File.Exists(tentativeFileName))
                {
                    filesThatExist.Add(tempAlias + ".csv");
                    if (new FileInfo(tentativeFileName).Attributes.HasFlag(FileAttributes.ReadOnly))
                    {
                        filesThatExistReadOnly.Add(tempAlias + ".csv");
                    }
                }
            }

            if (filesThatExistReadOnly.Count > 0)
            {
                Dialogs.FilesCannotBeModified(this, filesThatExistReadOnly);
                StatusBar.SetMessage("Csv file export cancelled.");
                // Hide the Busy indicator
                BusyCancelIndicator.IsBusy = false;
                return;
            }

            if (filesThatExist.Count > 0)
            {
                // The file exists ...
                if (false == Dialogs.OverwriteListOfExistingFiles(this, filesThatExist))
                {
                    StatusBar.SetMessage("Csv file export cancelled.");
                    return;
                }
            }

            // TODO We don't currently backup existing csv files if the export will overwrite it. But not sure we really need to

            // Export the Image data
            try
            {
                // Show the Busy indicator, with cancellation enabled
                BusyCancelIndicator.Reset(true);
                bool success = await CsvReaderWriter.ExportToCsv(DataHandler.FileDatabase, DataEntryControls, imageFilePath,
                        State.CSVDateTimeOptions, State.CSVInsertSpaceBeforeDates, State.CSVIncludeFolderColumn, State.CSVUseASCIIEncoding,DataHandler.FileDatabase.ImageSet.RootFolderName,
                       GlobalReferences.CancelTokenSource.Token);
                bool wasCancelled = GlobalReferences.CancelTokenSource.IsCancellationRequested;
                BusyCancelIndicator.Reset(false);
                if (!success)
                {
                    if (!wasCancelled) Dialogs.FileCantOpen(GlobalReferences.MainWindow, imageFilePath, true);
                    StatusBar.SetMessage("Csv file export cancelled.");
                    return;
                }
            }
            catch (Exception exception)
            {
                // Can't write the spreadsheet file
                BusyCancelIndicator.Reset(false);
                Dialogs.MenuFileCantWriteSpreadsheetFileDialog(this, imageFilePath, exception.GetType().FullName, exception.Message);
                StatusBar.SetMessage("Csv file export cancelled.");
                return;
            }

            try
            {
                // Show the Busy indicator
                BusyCancelIndicator.IsBusy = true;
                if (false == await CsvReaderWriter.ExportMetadataToCsv(DataHandler.FileDatabase, csvExportFolder, State.CSVDateTimeOptions, State.CSVInsertSpaceBeforeDates, State.CSVUseASCIIEncoding))
                {
                    // Hide the Busy indicator
                    BusyCancelIndicator.IsBusy = false;
                    Dialogs.FileCantOpen(GlobalReferences.MainWindow, csvExportFolder, true);
                    return;
                }
                // Data files successfully exported
                BusyCancelIndicator.IsBusy = false;
                Dialogs.AllDataExportedToCSV(this, csvExportFolder, filesToBeWritten, true);
            }
            catch (Exception ex)
            {
                // Can't write the spreadsheet file
                AppLog.Error("MenuItemExportAllFilesToCsv: Failed to export data files to CSV.", ex);
                BusyCancelIndicator.IsBusy = false;
                Dialogs.FileCantOpen(GlobalReferences.MainWindow, csvExportFolder, true);
            }
        }
        #endregion

        #region export data into Image files
        private void MenuItemExportDataIntoImageFile_Click(object sender, RoutedEventArgs e)
        {
            Dialog.FileMetadataExportDataIntoFiles dialog = new Dialog.FileMetadataExportDataIntoFiles(this);
            dialog.ShowDialog();
        }


        #endregion

        #region Export the current image or video _file
        private void MenuItemExportThisImage_Click(object sender, RoutedEventArgs e)
        {
            if (DataHandler.ImageCache.Current == null)
            {
                TracePrint.NullException(nameof(DataHandler.ImageCache.Current));
                Dialogs.MenuFileCantExportCurrentImageDialog(this);
                return;
            }

            if (!DataHandler.ImageCache.Current.IsDisplayable(RootPathToImages))
            {
                // Can't export the currently displayed image as a file
                Dialogs.MenuFileCantExportCurrentImageDialog(this);
                return;
            }
            // Get the file name of the current image
            string sourceFile = DataHandler.ImageCache.Current.File;
            string extension = Path.GetExtension(DataHandler.ImageCache.Current.File);

            // Use the wrapper method for consistency with other dialogs
            if (Dialogs.TryGetFileFromUserUsingSaveFileDialog(
                "Export a copy of the currently displayed file",
                sourceFile,
                string.Format("*{0}|*{0}", extension),
                extension,
                out string destFileName,
                this // owner parameter for proper modal behavior
                )) // overwritePrompt = true is the default
            {
                // Set the source and destination file names, including the complete path
                string sourcePath = DataHandler.ImageCache.Current.GetFilePath(RootPathToImages);

                // Try to copy the source file to the destination, overwriting the destination file if it already exists.
                // And giving some feedback about its success (or failure) 
                try
                {
                    System.IO.File.Copy(sourcePath, destFileName, true);
                    StatusBar.SetMessage(sourceFile + " copied to " + destFileName);
                }
                catch (Exception exception)
                {
                    TracePrint.PrintMessage($"Copy of '{sourceFile}' to '{destFileName}' failed. {exception}");
                    StatusBar.SetMessage($"Could not copy '{sourceFile}' for some reason.");
                }
            }
        }

        private void MenuItemExportAllSelectedImages_Click(object sender, RoutedEventArgs e)
        {
            ExportAllSelectedFiles exportAllSelectedFiles = new(this, DataHandler.FileDatabase);
            {
                exportAllSelectedFiles.ShowDialog();
            }
        }
        #endregion

        #region Rename the data file
        private void MenuItemRenameFileDatabaseFile_Click(object sender, RoutedEventArgs e)
        {
            RenameFileDatabaseFile renameFileDatabase = new(DataHandler.FileDatabase.FileName, this)
            {
                Owner = this
            };
            if (true == renameFileDatabase.ShowDialog())
            {
                if (IsCondition.IsPathLengthTooLong(Path.Combine(RootPathToDatabase, renameFileDatabase.NewFilename), FilePathTypeEnum.DDB))
                {
                    Dialogs.DatabaseRenamedPathTooLongDialog(this, Path.Combine(RootPathToDatabase, renameFileDatabase.NewFilename));
                    StatusBar.SetMessage("Database file not renamed");
                    return;
                }
                if (System.IO.File.Exists(Path.Combine(RootPathToDatabase, renameFileDatabase.NewFilename)))
                {
                    Dialogs.FileExistsDialog(this, renameFileDatabase.NewFilename);
                    return;
                }
                DataHandler.FileDatabase.RenameFileDatabase(renameFileDatabase.NewFilename);
                StatusBar.SetMessage("Database file renamed");
                Title = $"{Defaults.MainWindowBaseTitle} ({renameFileDatabase.NewFilename})";
                if (IsCondition.IsPathLengthTooLong(Path.Combine(RootPathToDatabase, renameFileDatabase.NewFilename), FilePathTypeEnum.Backup))
                {
                    Dialogs.BackupPathTooLongDialog(this);
                }
                return;
            }
            StatusBar.SetMessage("Database file could not be renamed");
        }
        #endregion

        #region Close image set / Exit Timelapse
        // Close Image Set
        public void MenuFileCloseImageSet_Click(object sender, RoutedEventArgs e)
        {
            CloseImageSet();
            StatusBar.SetMessage("Image set closed");
        }

        // Exit Timelapse
        private void MenuItemExit_Click(object sender, RoutedEventArgs e)
        {
            CloseImageSet();
            Close();
            Application.Current.Shutdown();
        }
        #endregion
    }
}
