using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Timelapse.Controls;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.Util;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Help Menu Callbacks
    public partial class TimelapseWindow
    {
        #region Help sub-menu opening
        private void Help_SubmenuOpening(object sender, RoutedEventArgs e)
        {
            FilePlayer_Stop(); // In case the FilePlayer is going
            MenuItemCheckDatabaseIntegrityOfOpened.IsEnabled = IsFileDatabaseAvailable();
        }
        #endregion

        #region Utilities: Check database integrity
        // Check a .ddb with SQLite's integrity check (PRAGMA quick_check, the same check done when an image set is opened), in the
        // background, with the busy indicator showing its progress and a Cancel button. The check only reads the file.
        private bool isDatabaseIntegrityCheckRunning;

        private async void MenuItemCheckDatabaseIntegrityOfOpened_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (IsFileDatabaseAvailable())
                {
                    await CheckDatabaseIntegrityAsync(DataHandler.FileDatabase.FilePath);
                }
            }
            catch (Exception ex)
            {
                TracePrint.CatchException("Check database integrity of the opened database: " + ex.Message);
            }
        }

        private async void MenuItemCheckDatabaseIntegrityOfChosen_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string initialFolder = IsFileDatabaseAvailable() ? Path.GetDirectoryName(DataHandler.FileDatabase.FilePath) : ".";
                if (false == Dialogs.TryGetFileFromUserUsingOpenFileDialog(
                        "Select a database (.ddb) file to check",
                        initialFolder,
                        string.Format("Database files (*{0})|*{0}", Constant.File.FileDatabaseFileExtension),
                        Constant.File.FileDatabaseFileExtension,
                        out string ddbPath, this))
                {
                    // The user cancelled
                    return;
                }
                await CheckDatabaseIntegrityAsync(ddbPath);
            }
            catch (Exception ex)
            {
                TracePrint.CatchException("Check database integrity of a chosen database: " + ex.Message);
            }
        }

        // Check ddbPath and say what was found. If it is the open image set's .ddb, it's checked through that file database, and a pass
        // counts as its full check (see DatabaseIntegrityRecord.FullCheckPassed), so the routine check at open waits another 30 days.
        // Any other file is only read: quietly probed first (as reading a damaged file through SQLiteWrapper would shut Timelapse down),
        // then checked on a connection of its own, which is closed afterwards.
        private async Task CheckDatabaseIntegrityAsync(string ddbPath)
        {
            if (isDatabaseIntegrityCheckRunning || string.IsNullOrEmpty(ddbPath))
            {
                return;
            }
            isDatabaseIntegrityCheckRunning = true;
            FileDatabase openedDatabase = IsFileDatabaseAvailable() && IsSameFilePath(DataHandler.FileDatabase.FilePath, ddbPath)
                ? DataHandler.FileDatabase
                : null;
            string message = "Checking the integrity of your database. This can take several minutes for large databases on network drives...";
            DispatcherTimer progressTimer = null;
            Cursor savedCursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;
            DatabaseIntegrityCheckOutcome outcome;
            try
            {
                long size;
                try
                {
                    size = new FileInfo(ddbPath).Length;
                }
                catch
                {
                    size = -1;
                }

                if (size < 0)
                {
                    outcome = DatabaseIntegrityCheckOutcome.Unreachable;
                }
                else if (size == 0)
                {
                    // SQLite treats an empty file as an empty database, which passes its check: but it holds no Timelapse data
                    outcome = DatabaseIntegrityCheckOutcome.Empty;
                }
                else
                {
                    BusyCancelIndicator.Reset(true);
                    BusyCancelIndicator.UseStaticProgressBar = false;
                    BusyCancelIndicator.Message = message;
                    BusyCancelIndicator.CancelButtonText = "Cancel";
                    BusyCancelIndicator.CancelButtonIsEnabled = true;
                    CancellationToken token = GlobalReferences.CancelTokenSource.Token;

                    // Its progress and the time left, estimated from the bytes read (see ReadProgressEstimate)
                    ReadProgressEstimate estimate = new(size);
                    BusyCancelIndicator.IsIndeterminate = false == estimate.CanEstimate;
                    BusyCancelIndicator.Percent = 0;
                    if (estimate.CanEstimate)
                    {
                        progressTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
                        progressTimer.Tick += (_, _) =>
                        {
                            (double fraction, TimeSpan? timeLeft) = estimate.Sample();
                            BusyCancelIndicator.Percent = fraction * 100;
                            // Formatted explicitly: Timelapse runs with the invariant culture, whose percent format adds a space ("51 %")
                            BusyCancelIndicator.Message = $"{message}{Environment.NewLine}{(int)Math.Round(fraction * 100)}%"
                                                          + (timeLeft == null ? string.Empty : $" ({ReadProgressEstimate.Describe(timeLeft.Value)})");
                        };
                        progressTimer.Start();
                    }

                    // The token isn't passed to Task.Run: a cancel before the task started would then throw, rather than return Cancelled
                    // ReSharper disable once MethodSupportsCancellation
                    outcome = await Task.Run(() => CheckDatabaseIntegrity(ddbPath, openedDatabase, token)).ConfigureAwait(true);
                }
            }
            finally
            {
                progressTimer?.Stop();
                // Leave a fresh cancellation source, as this one may have been cancelled to stop the check
                BusyCancelIndicator.Reset(false);
                Mouse.OverrideCursor = savedCursor;
                isDatabaseIntegrityCheckRunning = false;
            }

            if (outcome == DatabaseIntegrityCheckOutcome.Cancelled)
            {
                StatusBar.SetMessage("The database integrity check was cancelled.");
                return;
            }
            if (outcome == DatabaseIntegrityCheckOutcome.Ok && openedDatabase != null && ReferenceEquals(openedDatabase, DataHandler?.FileDatabase))
            {
                // Remembered so the clean close can record it
                DatabaseIntegrityRecord.FullCheckPassed(ddbPath);
            }
            Dialogs.DatabaseIntegrityCheckResultDialog(this, ddbPath, outcome, openedDatabase != null);
        }

        // Whether two paths name the same file (Windows paths ignore case)
        private static bool IsSameFilePath(string path1, string path2)
        {
            try
            {
                return string.Equals(Path.GetFullPath(path1), Path.GetFullPath(path2), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        // Runs in the background (see CheckDatabaseIntegrityAsync)
        private static DatabaseIntegrityCheckOutcome CheckDatabaseIntegrity(string ddbPath, FileDatabase openedDatabase, CancellationToken token)
        {
            SQLiteWrapper database = openedDatabase?.Database;
            if (database == null)
            {
                switch (DatabaseIntegrityRecord.ProbeReadable(ddbPath))
                {
                    case DatabaseIntegrityRecord.Readability.Damaged:
                        return DatabaseIntegrityCheckOutcome.ProblemsFound;
                    case DatabaseIntegrityRecord.Readability.InUse:
                        return DatabaseIntegrityCheckOutcome.InUse;
                    case DatabaseIntegrityRecord.Readability.Unreachable:
                        return DatabaseIntegrityCheckOutcome.Unreachable;
                }
                if (token.IsCancellationRequested)
                {
                    return DatabaseIntegrityCheckOutcome.Cancelled;
                }
                if (false == System.IO.File.Exists(ddbPath))
                {
                    // Checked again just before, as the wrapper would create a missing file
                    return DatabaseIntegrityCheckOutcome.Unreachable;
                }
                database = new(ddbPath);
            }
            return database.PragmaQuickCheck(token) switch
            {
                QuickCheckResultEnum.Ok => DatabaseIntegrityCheckOutcome.Ok,
                QuickCheckResultEnum.Busy => DatabaseIntegrityCheckOutcome.InUse,
                QuickCheckResultEnum.Cancelled => DatabaseIntegrityCheckOutcome.Cancelled,
                _ => DatabaseIntegrityCheckOutcome.ProblemsFound
            };
        }
        #endregion

        private void MenuItem_KeyboardShortcuts_Click(object sender, RoutedEventArgs e)
        {
            Dialogs.ShowKeyboardShortcutsForTimelapse(this);
        }

        #region Timelapse web site: home, tutorial manual, sample images
            // Timelapse web page (via your browser): Timelapse home page
        private void MenuTimelapseWebPage_Click(object sender, RoutedEventArgs e)
        {
            ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseHomePage));
        }

        // Tutorial guides (via your browser) 
        private void MenuItemGuidesAndManuals_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi)
            {
                switch (mi.Name)
                {
                    case "MenuItemGuidesPage":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseGuidesPage));
                        break;
                    case "MenuItemQuickStartGuide":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseGuideQuickStart));
                        break;
                    case "MenuItemReferenceGuide":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseGuideReference));
                        break;
                    case "MenuItemTemplateGuide":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseGuideTemplate));
                        break;
                    case "MenuItemImageRecognitionGuide":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseGuideImageRecognition));
                        break;
                    case "MenuItemMetadataGuide":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseGuideMetadata));
                        break;
                    case "MenuItemDatabaseGuide":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseGuideDatabase));
                        break;
                }
            }
        }
        #endregion

        #region FAQ page
        private void MenuItemFAQ_Click(object sender, RoutedEventArgs e)
        {
            ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseFAQPage));
        }
        #endregion

        #region Timelapse web site: videos
        public void MenuVideoPlay_Click(object sender, RoutedEventArgs e)
        {
            string prefix = "https://saul.cpsc.ucalgary.ca/timelapse/uploads/Videos/";
            if (sender is MenuItem mi)
            {
                switch (mi.Name)
                {
                    // Companion Videos
                    case "MenuItemVideosPage":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosPage));
                        break;

                    case "MenuItemVideoCompanionQuickStart":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosQuickStart));
                        break;
                    case "MenuItemVideoCompanionTemplateEditor":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosTemplateEditor));
                        break;
                    case "MenuItemVideoCompanionImageRecognition":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosImageRecognition));
                        break;

                    // Presentations
                    case "MenuItemVideoWhirlwindTour":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosWhirlwindTourOfTimelapse));
                        break;

                    case "MenuItemVideoImageRecognitionForCameraTraps":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideoImageRecognitionPresentation));
                        break;

                    // Lessons
                    case "MenuItemVideoInstallingTimelapse":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosInstallingTimelapse));
                        break;
                    case "MenuItemVideoAddingImagesOverTime":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosIncrementallyAddingImages));
                        break;
                    case "MenuItemVideoViewingVideos":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosViewingVideos));
                        break;

                    case "MenuItemVideoQuickPaste":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosQuickPaste));
                        break;
                    case "MenuItemVideoDuplicatingRecords":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosDuplicatingRecords));
                        break;

                    case "MenuItemVideoUsingAddaxAI":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosUsingAddaxAI));
                        break;
                    case "MenuItemImageRecognitionForVideos":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosImageRecognitionForVideos));
                        break;
                        
                    case "MenuItemVideoUsingOverview":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosUsingTheOverview));
                        break;
                    case "MenuItemVideoRandomSampling":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosRandomSampling));
                        break;

                    case "MenuItemVideoImageRecnWebinar":
                        ProcessExecution.TryProcessStart(new Uri(Constant.ExternalLinks.TimelapseVideosImageRecognitionTalk));
                        break;
                    // OLDER
                    case "MenuItemVideoClassifyingDarkImages":
                        ProcessExecution.TryProcessStart(new Uri(prefix + "Options-DarkThresholds.mp4"));
                        break;
                    case "MenuItemVideoRepositionDataEntryPanel":
                        ProcessExecution.TryProcessStart(new Uri(prefix + "RepositioningTabsAndPanels.mp4"));
                        break;

                    case "MenuItemVideoPopulateEpisodeData":
                        ProcessExecution.TryProcessStart(new Uri(prefix + "PopulateEpisodeData.mp4"));
                        break;
                    case "MenuItemVideoViewingPopups":
                        ProcessExecution.TryProcessStart(new Uri(prefix + "EpisodePopups.mp4"));
                        break;
                }
            }
        }

        #endregion

        #region Timelapse mailing list - Join and/or send email
        // Timelapse mailing list - Join it(via your web browser)
        private void MenuJoinTimelapseMailingList_Click(object sender, RoutedEventArgs e)
        {
            ProcessExecution.TryProcessStart(new Uri("http://mailman.ucalgary.ca/mailman/listinfo/timelapse-l"));
        }

        // Timelapse mailing list - Send email
        private void MenuMailToTimelapseMailingList_Click(object sender, RoutedEventArgs e)
        {
            ProcessExecution.TryProcessStart(new Uri("mailto:timelapse-l@mailman.ucalgary.ca"));
        }
        #endregion

        #region Mail the timelapse developers
        private void MenuMailToTimelapseDevelopers_Click(object sender, RoutedEventArgs e)
        {
            ProcessExecution.TryProcessStart(new Uri("mailto:saul@ucalgary.ca"));
        }
        #endregion

        #region About: Display a message describing the version,check for updates etc.
        private void MenuItemAbout_Click(object sender, RoutedEventArgs e)
        {
            AboutTimelapse about = new(this);
            if ((about.ShowDialog() == true) && about.MostRecentCheckForUpdate.HasValue)
            {
                State.MostRecentCheckForUpdates = about.MostRecentCheckForUpdate.Value;
            }
        }
        #endregion

        #region Open Error Log
        private void MenuItemOpenErrorLog_Click(object sender, RoutedEventArgs e)
        {
            string logPath = AppLog.DefaultLogFilePath;
            if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
            {
                MessageBox.Show(
                    "No error log file exists yet. A log is only created if certain (but not all) warnings or errors have occurred.",
                    "No Error Log", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            ProcessExecution.TryProcessStart(logPath);
        }
        #endregion

        #region Email the Timelapse developer - submenu opened
        private void MenuEmailTimelapseDeveloper_SubmenuOpened(object sender, RoutedEventArgs e)
        {
            string logPath = AppLog.DefaultLogFilePath;
            MenuItemEmailErrorLog.IsEnabled = !string.IsNullOrEmpty(logPath)
                && File.Exists(logPath)
                && new FileInfo(logPath).Length > 0;
        }
        #endregion

        #region Email Error Log
        private void MenuItemEmailErrorLog_Click(object sender, RoutedEventArgs e)
        {
            string logPath = AppLog.DefaultLogFilePath;
            if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
            {
                MessageBox.Show(
                    "No error log file exists yet. A log is only created if certain (but not all) warnings or errors have occurred.",
                    "No Error Log", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string logContents;
            try
            {
                string[] lines = File.ReadAllLines(logPath);
                const int maxLines = 1000;
                logContents = lines.Length > maxLines
                    ? string.Join(Environment.NewLine, lines, lines.Length - maxLines, maxLines)
                    : string.Join(Environment.NewLine, lines);
            }
            catch { logContents = "(Could not read log file contents)"; }

            // Put the log where the user can get it into the email themselves: on the clipboard
            // (paste as text) and selected in File Explorer (drag in as an attachment). This avoids
            // embedding the log in the mailto URI, which can silently fail once the encoded body
            // exceeds what ShellExecute will accept for a large, SQL-dump-heavy log.
            // Another process can briefly hold the clipboard open (OpenClipboardFailed). If so, the user can still attach the selected file
            bool copiedToClipboard = true;
            try
            {
                Clipboard.Clear();
                Clipboard.SetText(logContents);
            }
            catch
            {
                copiedToClipboard = false;
            }
            ProcessExecution.TryProcessStartUsingFileExplorerToSelectFile(logPath);

            string body = (copiedToClipboard
                        ? $"1. Paste the log file into this email (Ctrl+V). Alternately, Timelapse raised a File Explorer "
                          + $"window with the file {Path.GetFileName(logPath)} selected, which you can attach to your email."
                        : $"1. Attach the log file to this email. Timelapse raised a File Explorer "
                          + $"window with the file {Path.GetFileName(logPath)} selected, which you can drag into your email.")
                        + Environment.NewLine + Environment.NewLine
                        + "2. Add details describing the problem you are having, as that will help the Timelapse developer try to figure out what is going on.";

            Uri uri = new($"mailto:{Constant.ExternalLinks.EmailAddress}?subject=Timelapse error log&body={Uri.EscapeDataString(body)}");
            if (!ProcessExecution.TryProcessStart(uri))
            {
                MessageBox.Show(
                    (copiedToClipboard
                        ? $"Could not open your email client. The error log has been copied to your clipboard (paste it with Ctrl+V) "
                          + $"and selected in File Explorer, so you can paste or attach it into an email to {Constant.ExternalLinks.EmailAddress} manually."
                        : $"Could not open your email client. The error log has been selected in File Explorer, "
                          + $"so you can attach it to an email to {Constant.ExternalLinks.EmailAddress} manually.")
                    + $"{Environment.NewLine}Log file: {logPath}",
                    "Email Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        #endregion
    }
}
