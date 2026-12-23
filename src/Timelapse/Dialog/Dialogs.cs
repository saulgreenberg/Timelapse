using Microsoft.WindowsAPICodePack.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms; // Still needed for Screen API (multi-monitor support)
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Timelapse.Constant;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using Timelapse.Enums;
using Timelapse.Util;
using TimelapseTemplateEditor;
using TimelapseWpf.Toolkit;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Control = Timelapse.Constant.Control;
using Cursor = System.Windows.Input.Cursor;
using File = Timelapse.Constant.File;
// Use WPF native file dialogs instead of Windows Forms
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Rectangle = System.Drawing.Rectangle;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using UnhandledExceptionEventArgs = System.UnhandledExceptionEventArgs;
using WebBrowser = System.Windows.Controls.WebBrowser;

namespace Timelapse.Dialog
{
    public static class Dialogs
    {
        // Ensures TimelapseNeedsToShutDownAsSQLErrorDialog is shown at most once per process lifetime.
        // Multiple concurrent read or write failures can arrive on background threads
        // simultaneously; only the first one that wins the CAS reaches the dialog-and-shutdown
        // logic - shared across both failure kinds so a read and a write failure racing each
        // other can't both pop a fatal dialog at once.
        private static int _shutdownDialogShown; // 0 = not yet shown; 1 = shown or showing

        #region Common test strings
        private static readonly string backupsLinkAndDirections =
            $"See the [link:{Constant.ExternalLinks.TimelapseFAQPage}|Timelapse Web site: FAQ page (Timelapse Crashes and Backups)] for how to do this.";

        private static readonly string dontShowMessageAgainInstructions =
            "Click [i]Don't show this message again[/i] to hide this message. Select [b]Options|Show or hide...[/b] to unhide it.";

        private static readonly string emailSaulForHelp =
            $"email [link: mailto:{ExternalLinks.EmailAddress}|{ExternalLinks.EmailAddress}] and explain what happened";

        private static readonly string downloadTimelapseInstructions =
            $"Download the latest version from the [link:{Constant.ExternalLinks.TimelapseDownloadPage}|Timelapse Downloads page]";

        private static readonly string mergingFilesInstructions =
            $"Consider reading about [b]Merging files[/b] in the [link:{Constant.ExternalLinks.TimelapseGuideReference}|Timelapse Reference Guide]";
        #endregion

        #region Dialog Box Positioning and Fitting

        // Most (but not all) invocations of SetDefaultDialogPosition and TryFitDialogWndowInWorkingArea 
        // are done together, so collapse it into a single call
        public static void TryPositionAndFitDialogIntoWindow(Window window)
        {
            SetDefaultDialogPosition(window);
            TryFitDialogInWorkingArea(window);
        }


        // Position the dialog box within its owner's window
        public static void SetDefaultDialogPosition(Window window)
        {
            // Check the arguments for null 
            if (window == null)
            {
                // this should not happen
                TracePrint.StackTrace("Window's owner property is null. Is a set of it prior to calling ShowDialog() missing?", 1);
                // Treat it as a no-op
                return;
            }

            window.Left = window.Owner.Left + (window.Owner.Width - window.ActualWidth) / 2; // Center it horizontally
            window.Top = window.Owner.Top + 20; // Offset it from the windows'top by 20 pixels downwards
        }

        // Used to ensure that the window is positioned within the screen
        // Note that all uses of this method is by dialog box windows (which should be initialy positioned relative to the main timelapse window) by a call to SetDefaultDialogPosition), 
        // rather than the main timelapse window (whose position, size and layout  is managed by the TimelapseAvalonExtension methods). 
        // We could likely collapse the two, but its not worth the bother. 
        // This will sort of fail if a window's minimum size is larger than the available screen space. It should still show the window, but it may cut off the bottom of it.
        public static bool TryFitDialogInWorkingArea(Window window)
        {
            int minimumWidthOrHeightValue = 200;
            int makeItATouchSmaller = 10;
            if (window == null)
            {
                return false;
            }

            if (Double.IsNaN(window.Left))
            {
                window.Left = 0;
            }

            if (Double.IsNaN(window.Top))
            {
                window.Top = 0;
            }

            // Get DPI factor from the main window
            // Not sure how this would all work if multi-monitors had different dpis...
            double dpiWidthFactor = 1;
            double dpiHeightFactor = 1;
            Window mainWindow = Application.Current.MainWindow;
            if (mainWindow == null)
            {
                // This shouldn't happen
                TracePrint.NullException(nameof(mainWindow));
                return false;
            }

            PresentationSource presentationSource = PresentationSource.FromVisual(mainWindow);
            if (presentationSource != null)
            {
                CompositionTarget compositionTarget = presentationSource.CompositionTarget;
                if (compositionTarget == null)
                {
                    // This shouldn't happen
                    TracePrint.NullException(nameof(compositionTarget));
                    return false;
                }

                Matrix m = compositionTarget.TransformToDevice;
                //Matrix m = PresentationSource.FromVisual(System.Windows.Application.Current.MainWindow).CompositionTarget.TransformToDevice;
                dpiWidthFactor = m.M11;
                dpiHeightFactor = m.M22;
            }

            // Get the monitor screen that this window appears to be on
            Screen screenInDpi = Screen.FromHandle(new WindowInteropHelper(window).Handle);

            // A user reported a bug where the window height was negative. Not sure what value we should
            // really be testing against... Maybe MinWidth? Anyways, this should at least catch the worst of it.
            if (window.Width * dpiWidthFactor <= minimumWidthOrHeightValue || window.Height * dpiHeightFactor <= minimumWidthOrHeightValue)
            {
                return false;
            }

            // Get a rectangle defining the current window, converted to dpi
            Rectangle windowPositionInDpi = new(
                (int)(window.Left * dpiWidthFactor),
                (int)(window.Top * dpiHeightFactor),
                (int)(window.Width * dpiWidthFactor),
                (int)(window.Height * dpiHeightFactor));

            // Get a rectangle defining the working area for this window, which should be dpi
            // We will compare the two to see how the window fits into the working area.
            Rectangle workingAreaInDpi = Screen.GetWorkingArea(windowPositionInDpi);

            // If needed, adjust the window's height to be somewhat smaller than the screen's height 
            // Allow some space for the task bar at the screen's bottom and place
            // the window at the screen's top. Note that this won't cater for the situation when
            // the task bar is at the top of the screen, but so it goes.
            if (windowPositionInDpi.Height > screenInDpi.WorkingArea.Height)
            {
                double height = (screenInDpi.WorkingArea.Height - makeItATouchSmaller) / dpiHeightFactor;
                if (height < minimumWidthOrHeightValue || height < 0)
                {
                    return false;
                }

                window.Height = height;
                window.Top = 0;
            }

            bool windowFitsInWorkingArea = true;
            // move window up if it extends below the working area
            if (windowPositionInDpi.Bottom > workingAreaInDpi.Bottom)
            {
                int dpiToMoveUp = Convert.ToInt32(windowPositionInDpi.Bottom) - workingAreaInDpi.Bottom;
                if (dpiToMoveUp > windowPositionInDpi.Top)
                {
                    // window is too tall and has to shorten to fit screen
                    window.Top = 0;
                    double height = workingAreaInDpi.Bottom / dpiHeightFactor - makeItATouchSmaller;
                    if (height < minimumWidthOrHeightValue || height < 0)
                    {
                        return false;
                    }

                    window.Height = height;
                    windowFitsInWorkingArea = false;
                }
                else if (dpiToMoveUp > 0)
                {
                    // move window up
                    window.Top -= dpiToMoveUp / dpiHeightFactor;
                }
            }

            // move window left if it extends right of the working area
            if (windowPositionInDpi.Right > workingAreaInDpi.Right)
            {
                int dpiToMoveLeft = windowPositionInDpi.Right - workingAreaInDpi.Right;
                if (windowPositionInDpi.Left >= 0 && dpiToMoveLeft > windowPositionInDpi.Left)
                {
                    // window is too wide and has to narrow to fit screen
                    window.Left = 0;
                    // So we don't get massively sized windows in case its a large working area with multiple monitors
                    window.Width = Math.Min(workingAreaInDpi.Width, windowPositionInDpi.Width);
                    windowFitsInWorkingArea = false;
                }
                else if (dpiToMoveLeft > 0)
                {
                    // move window left
                    window.Left -= dpiToMoveLeft / dpiWidthFactor;
                }
            }

            return windowFitsInWorkingArea;
        }

        #endregion

        #region OpenFileDialog: Get file or folder
        // Prompt the user for a file location via an an open file dialog. Set selectedFilePath.
        // <returns>True if the user indicated one, else false. selectedFilePath contains the selected path, if any, otherwise null </returns>
        public static bool TryGetFileFromUserUsingOpenFileDialog(string title, string defaultFilePath, string filter, string defaultExtension, out string selectedFilePath, Window owner = null)
        {
            // Get the template file, which should be located where the images reside
            // Note: Microsoft.Win32 dialogs don't implement IDisposable, so no 'using' statement needed
            OpenFileDialog openFileDialog = new()
            {
                Title = title,
                CheckFileExists = true,
                CheckPathExists = true,
                Multiselect = false,
                // Note: AutoUpgradeEnabled removed - Microsoft.Win32 dialogs use modern Vista+ style by default
                DefaultExt = defaultExtension,
                Filter = filter
            };

            // If (say) you had previously opened a file in a drive (say F:) and that drive was later removed,
            // Windows would crash when trying to open the dialog. So we check that the drive exists.
            // If it doesn't, we default to My Documents.Oddly, windows doesn't do this drive check itself, while
            // it does the check for folders
            if (string.IsNullOrWhiteSpace(defaultFilePath) || false == Path.Exists(Path.GetPathRoot(defaultFilePath)))
            {
                openFileDialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }
            else
            {
                openFileDialog.InitialDirectory = Path.GetDirectoryName(defaultFilePath) ?? string.Empty;
                openFileDialog.FileName = Path.GetFileName(defaultFilePath);
            }

            // ShowDialog with optional owner parameter for proper modal behavior
            bool? result = owner != null ? openFileDialog.ShowDialog(owner) : openFileDialog.ShowDialog();
            if (result == true) // WPF dialogs return bool? instead of DialogResult
            {
                selectedFilePath = openFileDialog.FileName;
                return true;
            }

            selectedFilePath = null;
            return false;
        }

        /// <summary>
        /// Prompt the user for a folder location via an an open file dialog. 
        /// </summary>
        /// <returns>The selected path, otherwise null </returns>
        public static bool TryGetFolderFromUserUsingOpenFileDialog(string title, string initialFolder, out string selectedFolderPath)
        {
            selectedFolderPath = string.Empty;
            using CommonOpenFileDialog folderSelectionDialog = new();
            folderSelectionDialog.Title = title;
            folderSelectionDialog.DefaultDirectory = initialFolder;
            folderSelectionDialog.IsFolderPicker = true;
            folderSelectionDialog.EnsurePathExists = false;
            folderSelectionDialog.Multiselect = false;
            folderSelectionDialog.InitialDirectory = folderSelectionDialog.DefaultDirectory;
            if (folderSelectionDialog.ShowDialog() == CommonFileDialogResult.Ok)
            {
                selectedFolderPath = folderSelectionDialog.FileName;
                return true;
            }

            return false;
        }

        /// <summary>
        /// File dialog where the user can only select a file within a sub-folder of the root folder path
        /// It returns the path to the selected folder
        /// If fileNameToLocate is not empty, it displays that a desired folder to select in the dialog title.
        /// </summary>
        /// <param name="initialFolder">The path to the root folder containing the template</param>
        /// <param name="title">The title to be displayed in the dialog</param>
        /// <param name="extensionInUsersLanguage">The file type using the user's language, usually something like "Timelapse data (ddb) files"</param>
        /// <param name="extension">The file type, usually a .tdb or .ddb extension</param>
        /// <returns></returns>
        // ReSharper disable once UnusedMember.Global
        public static string LocateFileBelowInitialFolderUsingOpenFileDialog(string initialFolder, string title, string extensionInUsersLanguage, string extension)
        {
            if (initialFolder == null)
            {
                return string.Empty;
            }

            CommonFileDialogFilter filter = new(extensionInUsersLanguage, extension)
            {
                ShowExtensions = true
            };

            using CommonOpenFileDialog fileSelectionDialog = new();
            fileSelectionDialog.Title = title;
            fileSelectionDialog.DefaultDirectory = initialFolder;
            fileSelectionDialog.IsFolderPicker = false;
            fileSelectionDialog.Multiselect = false;
            fileSelectionDialog.DefaultExtension = extension;
            fileSelectionDialog.EnsureFileExists = true;
            fileSelectionDialog.EnsurePathExists = true;
            fileSelectionDialog.Filters.Add(filter);
            fileSelectionDialog.InitialDirectory = fileSelectionDialog.DefaultDirectory;
            fileSelectionDialog.FolderChanging += FolderSelectionDialog_FolderChanging;
            if (fileSelectionDialog.ShowDialog() == CommonFileDialogResult.Ok)
            {
                // Trim the root folder path from the folder name to produce a relative path. 
                return fileSelectionDialog.FileName;
            }

            return null;
        }

        /// <summary>
        /// Folder dialog where the user can only select a sub-folder of the root folder path
        /// It returns the relative path to the selected folder
        /// If folderNameToLocate is not empty, it displays that a desired folder to select in the dialog title.
        /// </summary>
        /// <param name="initialFolder">The path to the root folder containing the template</param>
        /// <param name="folderNameToLocate">If folderNameToLocate is not empty, it displays that a desired folder to select.</param>
        /// <returns></returns>
        public static string LocateRelativePathUsingOpenFileDialog(string initialFolder, string folderNameToLocate)
        {
            if (initialFolder == null)
            {
                return string.Empty;
            }

            using CommonOpenFileDialog folderSelectionDialog = new();
            folderSelectionDialog.Title = "Locate folder" + folderNameToLocate + "...";
            folderSelectionDialog.DefaultDirectory = initialFolder;
            folderSelectionDialog.IsFolderPicker = true;
            folderSelectionDialog.Multiselect = false;
            folderSelectionDialog.InitialDirectory = folderSelectionDialog.DefaultDirectory;
            folderSelectionDialog.FolderChanging += FolderSelectionDialog_FolderChanging;
            if (folderSelectionDialog.ShowDialog() == CommonFileDialogResult.Ok && folderSelectionDialog.FileName != null)
            {
                // Trim the root folder path from the folder name to produce a relative path. 
                return (folderSelectionDialog.FileName.Length > initialFolder.Length) ? folderSelectionDialog.FileName[(initialFolder.Length + 1)..] : string.Empty;
            }

            return null;
        }

        // Limit the folder selection to only those that are sub-folders of the folder path
        private static void FolderSelectionDialog_FolderChanging(object sender, CommonFileDialogFolderChangeEventArgs e)
        {
            if (sender is not CommonOpenFileDialog dialog)
            {
                return;
            }


            // require folders to be loaded be either the same folder as the .tdb and .ddb or subfolders of it
            if (dialog.DefaultDirectory == null || e.Folder?.StartsWith(dialog.DefaultDirectory, StringComparison.OrdinalIgnoreCase) == false)
            {
                e.Cancel = true;
            }
        }

        #endregion

        #region SaveFileDialog: Get file or folder

        // Prompt the user for a file location via an an save file dialog. Set selectedFilePath.
        public static bool TryGetFileFromUserUsingSaveFileDialog(string title, string defaultFilePath, string filter, string defaultExtension, out string selectedFilePath, Window owner = null, bool overwritePrompt = true)
        {
            // Get the template file, which should be located where the images reside
            // Note: Microsoft.Win32 dialogs don't implement IDisposable, so no 'using' statement needed
            SaveFileDialog saveFileDialog = new()
            {
                Title = title,
                CheckFileExists = false,
                CheckPathExists = true,
                OverwritePrompt = overwritePrompt,
                // Note: AutoUpgradeEnabled removed - Microsoft.Win32 dialogs use modern Vista+ style by default
                DefaultExt = defaultExtension,
                Filter = filter
            };
            if (string.IsNullOrWhiteSpace(defaultFilePath))
            {
                saveFileDialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }
            else
            {
                saveFileDialog.InitialDirectory = Path.GetDirectoryName(defaultFilePath) ?? string.Empty;
                saveFileDialog.FileName = Path.GetFileName(defaultFilePath);
            }

            // ShowDialog with optional owner parameter for proper modal behavior
            bool? result = owner != null ? saveFileDialog.ShowDialog(owner) : saveFileDialog.ShowDialog();
            if (result == true) // WPF dialogs return bool? instead of DialogResult
            {
                selectedFilePath = saveFileDialog.FileName;
                return true;
            }

            selectedFilePath = null;
            return false;
        }

        #endregion

        #region DragDrop Close template and open a new template

        // Confirm closing this template and creating a new one
        public static bool? CloseTemplateAndOpenNewTemplate(Window owner, string newTemplateFileName)
        {
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Close this template and open another one",
                What = $"Close the current template and open this one instead?[br]" +
                       $"[li] #DarkSlateGray[[e]{newTemplateFileName}[/e]]",
                Icon = DialogIconType.Question
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog();
        }

        #endregion

        #region Cannot read/write file

        public static void FileCantOpen(Window owner, string path, bool isFile)
        {
            string entity = isFile ? "file" : "folder";
            AppLog.Error($"FileCantOpen: Could not open {entity}: '{path}'.");
            // Tell the user we could not read or write the file
            string title = "Could not open the " + entity;

            string solution = $"Check to see if:[br 2]" +
                              $"[li] the folder exists or if you can create it" +
                              "[li] you can create a file in that folder";

            if (isFile)
            {
                solution += $"[li] another application is using that file (e.g., Excel)";
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                // Height = 430,
                What = $"This {entity} could not be opened:[br 2]" +
                       $"[li] #DarkSlateGray[[e]{path}[/e]]",
                Reason = $"There are many possible reasons, including:[br 2]" +
                         $"[li] the folder may not be accessible or may not exist," +
                         $"[li] you may not have permission to access the {entity}," +
                         $"[li] another application may be using the {entity}.",
                Solution = solution,
                Hint = $"Try logging off and then back on. This may release the {entity} if another application is using it.",
                Icon = DialogIconType.Error
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region Prompt to apply operation if partial selection.

        // Warn the user that they are currently in a selection displaying only a subset of files, and make sure they want to continue.
        public static bool MaybePromptToApplyOperationOnSelectionDialog(Window owner, FileDatabase fileDatabase, bool promptState, string operationDescription,
            Action<bool> persistOptOut)
        {
            if (CheckIfPromptNeeded(promptState, fileDatabase, out int filesTotalCount, out int filesSelectedCount) == false)
            {
                // if showing all images, or if users had elected not to be warned, then no need for showing the warning message
                return true;
            }

            // Warn the user that the operation will only be applied to an image set.
            string title = $"Apply '{operationDescription}' to this selection?";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Question,
                What = $"[e]{operationDescription}[/e] will be applied only to a subset of your images." +
                        $"[br]Is this what you want?",
                Reason = $"A [i]file selection[/i] is active, where you are currently viewing {filesSelectedCount}/{filesTotalCount} of your total files.[br 2]"
                         + $"[li] Only these selected images will be affected by this operation."
                         + "[li] Data for other unselected images will be unaffected.",
                Solution = "Select:[br 2]"
                           + $"[li] [b]Ok[/b] to continue to [i]{operationDescription}[/i] for these selected files"
                           + "[li] [b]Cancel[/b] to abort",
                Hint = $"This is not an error. "
                       + $"We are just reminding you that you have an active selection that is displaying only a subset of your images.[br 2]"
                       + $"[li] You can apply this operation to only this subset. [br 18]"
                       + $"{dontShowMessageAgainInstructions}",

                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                },
            };

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            bool proceedWithOperation = dialog.BuildAndShowDialog() == true;
            if (proceedWithOperation && dialog.DontShowAgain.IsChecked.HasValue && persistOptOut != null)
            {
                persistOptOut(dialog.DontShowAgain.IsChecked.Value);
            }

            return proceedWithOperation;
        }

        // Check if a prompt dialog is needed
        private static bool CheckIfPromptNeeded(bool promptState, FileDatabase fileDatabase, out int filesTotalCount, out int filesSelectedCount)
        {
            filesTotalCount = 0;
            filesSelectedCount = 0;
            if (fileDatabase == null)
            {
                // This should not happen. Maybe raise an exception?
                // In any case, don't show the prompt
                return false;
            }

            if (promptState)
            {
                // We don't show the prompt as the user has turned it off.
                return false;
            }

            // We want to show the prompt only if the promptState is true, and we are  viewing all images
            filesTotalCount = fileDatabase.CountAllFilesMatchingSelectionCondition(FileSelectionEnum.All);
            filesSelectedCount = fileDatabase.FileTable.RowCount;
            return filesTotalCount != filesSelectedCount;
        }

        #endregion

        #region Overwrite Files?

        // Check if a prompt dialog is needed
        public static bool OverwriteExistingFiles(Window owner, int existingFilesCount)
        {
            // Warn the user that the operation will overwrite existing files.
            const string title = "Overwrite existing files?";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                // Height = 320,
                What = $"Overwrite {existingFilesCount} files with the same name?",
                Reason = $"The destination folder already has {existingFilesCount} files with the same name",
                Solution = $"Select:[br 2]" +
                           "[li] [b]Ok[/b] for Timelapse to overwrite those files" + Environment.NewLine +
                           "[li] [b]Cancel[/b] to abort",
                Icon = DialogIconType.Question
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog() == true;
        }

        // Check if a prompt dialog is needed
        public static bool OverwriteListOfExistingFiles(Window owner, List<string> files)
        {
            // Warn the user that the operation will overwrite existing files
            string s = files.Count == 1 ? "" : "s";
            string title = $"Overwrite file{s}?";
            string fileList = $"Files with the same name:[br 2]";
            foreach (string file in files)
            {
                fileList += $"[li] {file}";
            }

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Width = 500,
                What = $"Overwrite {files.Count} file{s} with the same name?",
                Reason = $"The destination folder already has {files.Count} file{s} with the same name.[br 2]" +
                         $"[li] Click [b]Details[/b] below to see a list of them.",
                Solution = $"Select: [br 2]" +
                           "[li] [b]Ok[/b] for Timelapse to overwrite those files" + Environment.NewLine +
                           "[li] [b]Cancel[/b] to abort",
                Details = fileList,
                Icon = DialogIconType.Question
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog() == true;
        }

        #endregion

        #region FilesCannotBeModified

        public static bool FilesCannotBeModified(Window owner, List<string> files)
        {
            // Warn the user that these files cannot be modified
            string s = files.Count == 1 ? "" : "s";
            string title = $"File{s} cannot be modified";

            string fileList = $"Files that cannot be modified:[br 2]";
            foreach (string file in files)
            {
                fileList += $"[li] {file}";
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                // Height = 400,
                Problem = "Some files you are trying to write already exist and cannot be modified",
                Reason = $"The destination folder already has {files.Count} file{s} with the same name, and whose permissions disallow modification." +
                         $"[br 2] [li] Click [b]Details[/b] below to see a list of them.",
                Solution = $"Using the Window's [i]File Explorer[/i], try changing the security setting on the file.[br 2]" +
                           $"[ni] Click its [i]Property[/i] setting," +
                           $"[ni] Go to the [i]Attributes[/i]' row," +
                            "[ni] Unclick the [i]Read only[/i] checkbox.",
                Icon = DialogIconType.Question,
                Details = fileList
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog() == true;
        }

        #endregion

        #region File Exists

        public static void FileExistsDialog(Window owner, string filePath)
        {
            const string title = "The file already exists.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                // Height = 270,
                Problem = $"This file already exists, so nothing was done.[br 2]" +
                          $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Solution = "Use a different file name.",
                Icon = DialogIconType.Error
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region Original file cannot be overwritten

        public static void FileCannotBeOverwrittenDialog(Window owner, string filePath)
        {
            const string title = "The file cannot be over-written";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 320,
                Problem = $"As the original file (below) cannot be overwritten, nothing was done.[br 2]" +
                          $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Reason = $"Overwriting a file requires deleting the original file and then creating the new file.[br]" +
                         $"However, if another application is using the original file, it may block deletion.",
                Solution = "Check if another application is using that file. If so, close that application and retry.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region System.Windows.MessageBox: Missing dependencies

        public static void DependencyFilesMissingDialog(string missingAssemblies)
        {
            AppLog.Error($"DependencyFilesMissingDialog: Missing assemblies: {missingAssemblies}.");
            // can't use DialogMessageBox to show this message as that class requires the Timelapse window to be displayed.
            string messageTitle = $"Timelapse needs to be in its original downloaded folder.";
            StringBuilder message = new("Problem:" + Environment.NewLine);
            message.AppendFormat("Timelapse won't run properly as it was not correctly installed.{0}{0}", Environment.NewLine);
            message.AppendLine("Reason:");
            message.AppendFormat("When you downloaded Timelapse, it was in a folder with several other files and folders it needs. You probably dragged Timelapse out of that folder.{0}",
                Environment.NewLine);
            message.AppendLine("Solution:");
            message.AppendFormat("Move the Timelapse program back to its original folder, or download it again.{0}{0}", Environment.NewLine);
            message.AppendLine("Hint:");
            message.AppendFormat("Create a shortcut if you want to access Timelapse outside its folder:{0}", Environment.NewLine);
            message.AppendLine("1. From its original folder, right-click the Timelapse program icon.");
            message.AppendLine("2. Select 'Create Shortcut' from the menu.");
            message.AppendFormat("3. Drag the shortcut icon to the location of your choice.{0}{0}", Environment.NewLine);
            message.AppendLine("Details:");
            message.AppendLine("The following assemblies were not found:");
            message.AppendFormat("- {0}", missingAssemblies);
            // This is shown during startup, so close the splash, which would otherwise hide it
            SplashWindow.CloseIfShown();
            System.Windows.MessageBox.Show(message.ToString(), messageTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        #endregion

        #region Path too long warnings - several versions
        // This version is for hard crashes. however, it may disappear from display too fast as the program will be shut down.
        public static void FilePathTooLongDialog(Window owner, UnhandledExceptionEventArgs e)
        {
            string title = "Your File Path Names are Too Long to Handle";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 360,

                Problem = "Timelapse has to shut down as one or more of your file paths are too long.",
                Solution = $"[li] Shorten the path name by moving your image folder higher up the folder hierarchy, or" +
                               "[li] Use shorter folder or file names.",
                Reason = "Windows cannot perform file operations if the folder path combined with the file name is more than " + File.MaxPathLength + " characters."
                             + "Timelapse will shut down until you fix this.",
                Hint = "File paths to files created in your " + File.BackupFolder + " folder must also be less than " + File.MaxPathLength + " characters."
            };
            if (e?.ExceptionObject != null)
            {
                // Another process can briefly hold the clipboard open (OpenClipboardFailed). Copying the error is a nicety, so don't let it stop the dialog
                try
                {
                    Clipboard.SetText(e.ExceptionObject.ToString() ?? string.Empty);
                }
                catch
                {
                    // Nothing to do: the dialog below still explains the problem
                }
            }
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // Overload for use when only an Exception is available (e.g. from DispatcherUnhandledException).
        public static void FilePathTooLongDialog(Window owner, Exception e)
        {
            string title = "Your File Path Names are Too Long to Handle";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                Problem = "Timelapse has to shut down as one or more of your file paths are too long.",
                Solution = $"[li] Shorten the path name by moving your image folder higher up the folder hierarchy, or" +
                               "[li] Use shorter folder or file names.",
                Reason = "Windows cannot perform file operations if the folder path combined with the file name is more than " + File.MaxPathLength + " characters."
                             + "Timelapse will shut down until you fix this.",
                Hint = "File paths to files created in your " + File.BackupFolder + " folder must also be less than " + File.MaxPathLength + " characters."
            };
            if (e != null)
            {
                // Another process can briefly hold the clipboard open (OpenClipboardFailed). Copying the error is a nicety, so don't let it stop the dialog
                try
                {
                    Clipboard.SetText(e.ToString());
                }
                catch
                {
                    // Nothing to do: the dialog below still explains the problem
                }
            }
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // This version detects and displays warning messages.
        public static void FilePathTooLongDialog(Window owner, List<string> folders)
        {
            ThrowIf.IsNullArgument(folders, nameof(folders));

            const string title = "Some of your image file paths are too long";

            string problem = "Timelapse skipped reading some of your images in the folders below, as their file paths are too long.";
            string fileList = "These are the long file paths:[br 2]";
            if (folders.Count > 0)
            {
                foreach (string folder in folders)
                {
                    fileList += $"[li] {folder}";
                }
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 440,
                Problem = problem,
                Reason = $"Windows cannot perform file operations if the folder path combined with the file name is more than {File.MaxPathLength} characters.",
                Solution = $"Try reloading this image set after shortening the file path. Here are two strategies:[br 2]" +
                           $"[ni] Shorten the path name by moving your image folder up the folder hierarchy." +
                           $"[ni] Use shorter folder or file names.",
                Hint = $"Files created in your [e]{File.BackupFolder}[/e] folder must also be less than {File.MaxPathLength} characters.",

                Details = fileList,
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // tooLongCount of the totalCount files to delete have paths too long to back up: those are deleted outright, and the rest are backed up
        public static bool FilePathDeletedFileTooLongDialog(Window owner, int tooLongCount, int totalCount)
        {
            AppLog.Warning($"FilePathDeletedFileTooLongDialog: {tooLongCount} of {totalCount} deleted file paths too long — those files will not be backed up to the Deleted folder.");
            bool isAll = tooLongCount == totalCount;
            bool isOne = totalCount == 1;
            string title = isAll
                ? $"The {(isOne ? "file" : "files")} you want to delete won't be backed up"
                : $"{tooLongCount:N0} of the {totalCount:N0} files you want to delete won't be backed up";
            string which = isAll
                ? (isOne ? "this file's path in that folder is" : "these files' paths in that folder are")
                : $"the paths of {tooLongCount:N0} of these files in that folder are";
            string solution = isAll
                ? $"[li] [b]Okay[/b] deletes {(isOne ? "this file without backing it" : "these files without backing them")} up. Undo can't put {(isOne ? "it" : "them")} back, or"
                : $"[li] [b]Okay[/b] deletes those {tooLongCount:N0} files without backing them up, and backs up the others as usual. " +
                  "Undo can then put back only the backed-up files, or";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                // Height = 380,
                Problem = $"As a precaution, Timelapse normally backs up deleted files by moving them into the [e]{File.DeletedFilesFolder}[/e] folder. " +
                          $"However, {which} too long for Windows to do this.",
                Reason = $"Windows cannot perform file operations if the file path is more than {File.MaxPathLength + 8} characters.",
                Solution = solution +
                           $"[li] [b]Cancel[/b] aborts this operation.",
                Hint = $"Alternately, shorten the path to your files. Here are two strategies:[br 2]" +
                           $"[ni] Move your image folder higher up the folder hierarchy, or" +
                           $"[ni] Use shorter folder or file names.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog() == true;
        }

        //public static void CouldNotSaveControlOrderDialog(Window owner)
        //{
        //    ThrowIf.IsNullArgument(owner, nameof(owner));
        //    var dialog = new FormattedDialog(MessageBoxButtonType.OK)
        //    {
        //        Owner = owner,
        //        DialogTitle = "Could not save the new control order",
        //        Icon = DialogIconType.Warning,
        //        Problem = "Timelapse could not save the new control order to your template file.",
        //        Reason = "This is likely a temporary issue caused by:" +
        //                 "[ni] OneDrive or a network share locking the template file during its internal syncronizatino, or" +
        //                 "[ni] an issue with your drive, e.g., a removable drive being disconnected.",
        //        Solution = "[ni] Try the operation again in a moment." +
        //                   "[ni] If the problem persists, check your drives."
        //    };
        //    FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
        //    dialog.BuildAndShowDialog();
        //}

        public static void CouldNotDeleteFoldlerOnExitDialog(Window owner, string folder)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Warning($"CouldNotDeleteFoldlerOnExitDialog: Could not delete folder '{folder}' on exit.");
            const string title = "Timelapse could not delete you Deleted folder";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,

                Problem = "You have your options set for Timelapse to delete your [e]Deleted[/e] folder on exit, which permanently removes all your deleted images and/or video files." +
                          "[br] However, Timelapse was unable to delete that folder.",
                Reason =  "Your options are set for Timelapse to delete your [e]Deleted[/e] folder on exit, which contains copies of all your deleted images and/or video files." + 
                         "[br 14] However, deletion likely failed because of permission issues, or because you are using OneDrive (whose structure makes folder deletion fragile).",
                Solution = $"You can:" +
                           $"[li] Just ignore this - its not critical, or" +
                           $"[li] Use your Windows file explorer to go to the [e]Deleted[/e] folder and delete it manually." +
                           $"[li 2]Folder location: {folder}"
            };
            dialog.BuildAndShowDialog();
        }




        // notify the user when the path is too long
        public static void TemplatePathTooLongDialog(Window owner, string templateDatabasePath)
        {
            AppLog.Error($"TemplatePathTooLongDialog: '{templateDatabasePath}'.");
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Timelapse could not open the template",
                Icon = DialogIconType.Error,
                // Height = 345,
                Problem = $"Timelapse could not open this template ([i].tdb[/i]) file as its name is too long:[br 2]" +
                          $"[li] #DarkSlateGray[[e]{templateDatabasePath}[/e]]",
                Reason = $"Windows imposes a file name length limit (including its folder path) of around {File.MaxPathLength} characters.",
                Solution = $"Shorten the path name. Here are two strategies:[br 2]" +
                           $"[ni] Move your image folder higher up the folder hierarchy, or" +
                           $"[ni] Use shorter folder or file names.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // notify the user the template couldn't be loaded because its path is too long
        public static void DatabasePathTooLongDialog(Window owner, string databasePath)
        {
            AppLog.Error($"DatabasePathTooLongDialog: '{databasePath}'.");
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Timelapse could not load the database",
                Icon = DialogIconType.Error,
                // Height = 345,
                Problem = $"Timelapse could not load the database (.ddb) file as its name is too long:[br 2]" +
                          $"[li] #DarkSlateGray[[e]{databasePath}[/e]]",
                Reason = $"Windows imposes a file name length limit (including its folder path) of around {File.MaxPathLength} characters.",
                Solution = $"Shorten the path name. Here are two strategies:[br 2]" +
                           $"[ni] Move your image folder higher up the folder hierarchy, or" +
                           $"[ni] Use shorter folder or file names.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // Warn the user if backups may not be made
        public static void BackupPathTooLongDialog(Window owner)
        {
            AppLog.Warning("BackupPathTooLongDialog: Backup path too long — backups will not be created.");
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Timelapse can't back up your files",
                Icon = DialogIconType.Warning,
                // Height = 425,
                Problem = $"Timelapse will continue, but without backing up your files. " +
                          $"The issue is that the backup file can't be created as its name is too long for Windows to handle.",
                Reason = $"Timelapse normally creates time-stamped backup files of your template, database, and [i].csv[/i] files within a [e]{File.BackupFolder}[/e] folder. [br 18]" +
                         $"However, Windows imposes a file name length limit (including its folder path) of around {File.MaxPathLength} characters.",
                Solution = $"Shorten the path name. Here are two strategies:[br 2]" +
                           $"[ni] Move your image folder higher up the folder hierarchy, or" +
                           $"[ni] Use shorter folder or file names.",
                Hint = "You can still use Timelapse, but backup files will not be created.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // notify the user the template couldn't be loaded because its path is too long
        public static void DatabaseRenamedPathTooLongDialog(Window owner, string databasePath)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Timelapse could not rename the database",
                // Height = 345,
                Icon = DialogIconType.Error,
                Problem = $"Timelapse could not rename the database (.ddb) file as its name would be too long:[br 2]" +
                          $"[li] #DarkSlateGray[[e]{databasePath}[/e]]",
                Reason = $"Windows imposes a file name length limit (including its folder path) of around {File.MaxPathLength} characters.",
                Solution = $"Shorten the path name. Here are two strategies:[br 2]" +
                           $"[ni] Move your image folder higher up the folder hierarchy, or" +
                           $"[ni] Use shorter folder or file names.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region .tdb is in a root or system folder

        public static void TemplateInDisallowedFolder(Window owner, bool isDrive, string path)
        {
            AppLog.Error($"TemplateInDisallowedFolder: path '{path}', isDrive: {isDrive}.");
            const string title = "Your template file is in a problematic location";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                Problem = $"The location of your template is problematic. It should be in a normal folder.",
                Solution = "Create a new folder, and try moving your files to that folder."

            };
            if (isDrive)
            {
                dialog.Problem +=
                    $"[br 2][li] The issue is that your files are located in the top-level root drive [e]{path}[/e] rather than a folder."
                    + "[li] Timelapse disallows this as the entire drive would have to be searched for images. ";
                dialog.Reason = $"Timelapse cannot tell if this top-level root drive is:[br 2]" +
                                 $"[li] a massive drive containing all your files (which would take ages to search and retrieve every single image on it), or" +
                                  "[li] an [i]SD card[/i] that only contains your image set images.";
            }
            else
            {
                dialog.Problem += $"[br 2]The issue is that your files are located in a system or hidden folder:[br 2]" +
                                  $"[li] #DarkSlateGray[[e]{path}[/e]]";
                dialog.Reason = "Timelapse expects templates and images to be in a normal folder.[br 2]" +
                                 "[li] As system or hidden folders shouldn't normally contain user files, this could lead to future problems.";
                dialog.Solution += $"[br 4]Or, you may be able to change the folder's attributes by selecting [i]Properties[/i] from "
                                   + "that folder's context menu, and reviewing the [i]Attributes[/i] settings on the [i]General[/i] tab";
            }

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }


        #endregion

        #region template includes a control of an unknown type

        public static void TemplateIncludesControlOfUnknownType(Window owner, string unknownTypes)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"TemplateIncludesControlOfUnknownType: Unknown types: '{unknownTypes}'.");
            // notify the user the template couldn't be loaded rather than silently doing nothing
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Your template file has an issue.",
                Icon = DialogIconType.Error,
                // Height = 380,
                Problem = "Your template has an issue",
                Reason = $"Your template contains data controls of unknown types.[br 2]" +
                         $"[li] #DarkSlateGray[[e]{unknownTypes}[/e]][br 4]" +
                         $"This could happen if you are trying to open a template with an old version of Timelapse, as newer Timelapse versions may have new types of controls.",
                Solution = $"[ni] {downloadTimelapseInstructions}. Then try reloading your files." +
                            $"[ni] If the error persists, {emailSaulForHelp}. He will check those files to see if there is a fixable bug.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region Corrupted template
        public static void TemplateFileNotLoadedAsCorruptDialog(Window owner, string templateDatabasePath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"TemplateFileNotLoadedAsCorruptDialog: '{templateDatabasePath}'.");
            string title = "Timelapse could not load the Template file.";
            // notify the user the template couldn't be loaded rather than silently doing nothing
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 380,
                Problem = $"Timelapse could not load the Template File:[br 2]"
                              + $"[li] [li] #DarkSlateGray[[e]{templateDatabasePath}[/e]]",
                Reason = $"That template may be corrupted, unreadable, or otherwise invalid.",
                Solution = $"Try one or more of the following:[br 2]"
                               + $"[ni] Recreate the template, or use another copy of it."
                               + $"[ni] Check if there is a valid template file in your [e]{File.BackupFolder}[/e] folder. " +
                               $"{backupsLinkAndDirections}"
                               + $"[ni] {emailSaulForHelp}" +
                               $"He will likely ask you for a copy of your [i]{File.TemplateDatabaseFileExtension}[/i] file.",
                Result = "Timelapse did not affect any of your other files.",

            };

            if (owner.Name.Equals("Timelapse")) // Only displayed in Timelapse, not the template editor
            {
                dialog.Hint = $"See if you can open and examine the template file in the Timelapse Template Editor.[br 18]"
                              + $"If you can't, and if you don't have a copy elsewhere, you will likely have to recreate it.";
            }
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region Corrupted .ddb file (no primary key)

        public static void DatabaseFileNotLoadedAsCorruptDialog(Window owner, string ddbDatabasePath, bool isEmpty)
        {
            AppLog.Error($"DatabaseFileNotLoadedAsCorruptDialog: '{ddbDatabasePath}'. Is empty: {isEmpty}.");
            // notify the user the database couldn't be loaded because there is a problem with it
            string title = "Timelapse could not load your database file.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 440,
                Problem = "Timelapse could not load your database [i].ddb[/i] file:[br 2]"
                              + $"[li] #DarkSlateGray[[e]{ddbDatabasePath}[/e]]",
                Reason = isEmpty
                        ? "Your database file is empty. Possible reasons include: [br 2]"
                        : "Your database is unreadable or corrupted. Possible reasons include: [br 2]",
                Solution = $"[li] If you have not analyzed any images yet, delete the [i].ddb[/i] file and try again."
                               + $"[li] Also, check for valid backups of your database in your [e]{File.BackupFolder}[/e] folder that you can reuse. ",
                Hint = $"If you are stuck, {emailSaulForHelp}.",
            };
            dialog.Reason += $"[ni] Timelapse was shut down (or crashed) in the midst of:"
                              + $"[li 2] loading your image set for the first time, or"
                              + $"[li 2] writing your data into the file, or"
                              + $"[ni] System, security or network  restrictions prohibited file reading and writing, or"
                              + "[ni] The file itself was somehow damaged (e.g., during copying or moving), or"
                              + "[ni] Some other unknown reason.";

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// The template (.tdb) or database (.ddb) file couldn't be opened because another program kept it locked while
        /// Timelapse was checking it. Unlike the dialogs above, this doesn't suggest the file is corrupt.
        /// </summary>
        public static void DatabaseFileInUseDialog(Window owner, string filePath, bool isTemplate)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Warning($"DatabaseFileInUseDialog: '{filePath}' was locked by another program while being checked.");
            string what = isTemplate ? "template" : "database";
            string extension = isTemplate ? File.TemplateDatabaseFileExtension : File.FileDatabaseFileExtension;
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = $"Your {what} file is in use by another program",
                Icon = DialogIconType.Warning,
                Problem = $"Timelapse could not open your {what} [i]{extension}[/i] file, as another program is using it:[br 2]"
                          + $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Reason = "Another program kept the file locked while Timelapse tried to check it. For example:[br 2]"
                         + "[ni] it is open in another copy of Timelapse or in the Template Editor, perhaps by someone else if the file is on a shared drive, or"
                         + "[ni] backup or file-syncing software (e.g., OneDrive, Dropbox) is copying it, or"
                         + "[ni] antivirus software is scanning it.",
                Solution = "Close any other program that may be using the file, or wait a moment, and then open the image set again.",
                Result = "Timelapse did not change your files. This does not mean that the file is damaged.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// The template (.tdb) or database (.ddb) file exists, but couldn't be opened or read (e.g., a network or drive problem).
        /// Like the dialog above, this doesn't suggest the file is corrupt.
        /// </summary>
        public static void DatabaseFileUnreachableDialog(Window owner, string filePath, bool isTemplate)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Warning($"DatabaseFileUnreachableDialog: '{filePath}' could not be opened or read while being checked.");
            string what = isTemplate ? "template" : "database";
            string extension = isTemplate ? File.TemplateDatabaseFileExtension : File.FileDatabaseFileExtension;
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = $"Timelapse could not read your {what} file",
                Icon = DialogIconType.Warning,
                Problem = $"Timelapse could not open or read your {what} [i]{extension}[/i] file:[br 2]"
                          + $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Reason = "The file is there, but reading it failed. For example:[br 2]"
                         + "[ni] it is on a network drive, and the connection dropped or is very slow, or"
                         + "[ni] it is on a removable drive that was disconnected, or"
                         + "[ni] system or security software blocked Timelapse from reading it.",
                Solution = "Check that the drive or network is available, and then open the image set again.",
                Result = "Timelapse did not change your files. This does not mean that the file is damaged.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// What Help/Utilities "Check database integrity" found in the .ddb at ddbPath (not used for Cancelled).
        /// isOpened: it's the open image set's database
        /// </summary>
        public static void DatabaseIntegrityCheckResultDialog(Window owner, string ddbPath, DatabaseIntegrityCheckOutcome outcome, bool isOpened)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string fileLine = $"[li] #DarkSlateGray[[e]{ddbPath}[/e]]";
            string useABackup = $"Check your [e]{File.BackupFolder}[/e] folder (next to your database file) for a recent backup of it. "
                                + "Check that backup with this same check, and if it has no problems, use it in place of your database file"
                                + (isOpened ? " (close this image set first)." : ".");
            var dialog = new FormattedDialog(MessageBoxButtonType.OK) { Owner = owner };
            switch (outcome)
            {
                case DatabaseIntegrityCheckOutcome.Ok:
                    dialog.DialogTitle = "No problems found in your database";
                    dialog.Icon = DialogIconType.Information;
                    dialog.What = $"Timelapse checked the integrity of your database [i].ddb[/i] file:[br 2]{fileLine}";
                    dialog.Result = "No problems were found.";
                    dialog.Hint = "This check looks for damage to the file itself. It does not check whether the data you entered is correct.";
                    break;

                case DatabaseIntegrityCheckOutcome.ProblemsFound:
                    AppLog.Error($"DatabaseIntegrityCheckResultDialog: problems found in '{ddbPath}'.");
                    dialog.DialogTitle = "Problems found in your database";
                    dialog.Icon = DialogIconType.Error;
                    dialog.Problem = $"Timelapse found problems in your database [i].ddb[/i] file, so it may be damaged:[br 2]{fileLine}";
                    dialog.Reason = "Possible reasons include:[br 2]"
                                    + "[ni] Timelapse was shut down (or crashed) while writing your data into the file, or"
                                    + "[ni] System, security or network restrictions interfered with reading or writing the file, or"
                                    + "[ni] The file itself was somehow damaged (e.g., during copying or moving), or"
                                    + "[ni] Some other unknown reason.";
                    dialog.Solution = useABackup;
                    dialog.Result = isOpened
                        ? "Timelapse did not change your file. Working with a damaged database may lose data or stop Timelapse."
                        : "Timelapse did not change your file.";
                    dialog.Hint = $"If you are stuck, {emailSaulForHelp}.";
                    break;

                case DatabaseIntegrityCheckOutcome.Empty:
                    AppLog.Warning($"DatabaseIntegrityCheckResultDialog: '{ddbPath}' is empty.");
                    dialog.DialogTitle = "Your database file is empty";
                    dialog.Icon = DialogIconType.Error;
                    dialog.Problem = $"Your database [i].ddb[/i] file is empty, so it holds no data:[br 2]{fileLine}";
                    dialog.Solution = useABackup;
                    dialog.Result = "Timelapse did not change your file.";
                    break;

                case DatabaseIntegrityCheckOutcome.InUse:
                    AppLog.Warning($"DatabaseIntegrityCheckResultDialog: '{ddbPath}' was locked by another program.");
                    dialog.DialogTitle = "Your database could not be checked";
                    dialog.Icon = DialogIconType.Warning;
                    dialog.Problem = $"Another program is using your database [i].ddb[/i] file, so Timelapse could not check it:[br 2]{fileLine}";
                    dialog.Reason = "For example, another copy of Timelapse has it open, or a program is copying or backing it up.";
                    dialog.Solution = "Close the other program (or wait until it is done), and then try again.";
                    dialog.Result = "Timelapse did not change your file. This does not mean that the file is damaged.";
                    break;

                default:
                    AppLog.Warning($"DatabaseIntegrityCheckResultDialog: '{ddbPath}' could not be opened or read.");
                    dialog.DialogTitle = "Your database could not be checked";
                    dialog.Icon = DialogIconType.Warning;
                    dialog.Problem = $"Timelapse could not open or read your database [i].ddb[/i] file, so it could not check it:[br 2]{fileLine}";
                    dialog.Reason = "For example:[br 2]"
                                    + "[ni] it is on a network drive, and the connection dropped or is very slow, or"
                                    + "[ni] it is on a removable drive that was disconnected, or"
                                    + "[ni] system or security software blocked Timelapse from reading it.";
                    dialog.Solution = "Check that the drive or network is available, and then try again.";
                    dialog.Result = "Timelapse did not change your file. This does not mean that the file is damaged.";
                    break;
            }
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region FileData columns missing from / extra in database

        // Shows the schema-mismatch dialog and returns a result describing what the user chose to repair.
        // missingDataLabels: DataLabels in TemplateTable absent from the FileData table.
        // extraColumns:      Columns in FileData with no matching DataLabel in TemplateTable.
        public static DatabaseSchemaMismatchResult DatabaseColumnsMissingDialog(
            Window owner, List<string> missingDataLabels, List<string> extraColumns, FileDatabase fileDatabase)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"DatabaseColumnsMissingDialog: {missingDataLabels?.Count ?? 0} missing column(s), {extraColumns?.Count ?? 0} extra column(s).");
            var dialog = new DatabaseSchemaMismatchDialog(owner, missingDataLabels, extraColumns, fileDatabase);
            dialog.ShowDialog();
            return dialog.Result ?? new DatabaseSchemaMismatchResult { UserChoseRepair = false };
        }

        #endregion

        #region Not a Timelapse File

        public static void FileNotATimelapseFile(Window owner, string templateDatabasePath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"FileNotATimelapseFile: '{templateDatabasePath}'.");
            // notify the user the template couldn't be loaded rather than silently doing nothing
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Could not load the Timelapse file.",
                // Height = 335,
                Icon = DialogIconType.Error,
                Problem = $"The file does not appear to be a timelapse file:[br 2]" +
                          $"[li] #DarkSlateGray[[e]{templateDatabasePath}[/e]]",
                Reason = $"Timelapse files are either:[br 2]" +
                         $"[li] template files with a suffix [i]{File.TemplateDatabaseFileExtension}[/i]" +
                         $"[li] data files with a suffix [i]{File.FileDatabaseFileExtension}[/i]",
                Solution = "Load only template and database files with those suffixes.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region DataEntryHandler Confirmations / Warnings for Propagate, Copy Forward, Propagate to here

        // Display a dialog box saying there is nothing to propagate. 
        public static void DataEntryNothingToPropagateDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Nothing to propagate",
                // Height = 235,
                Problem = "There is nothing to propagate.",
                Reason = "All the files before this have nothing in this field, so there are no values to propagate.",
                Icon = DialogIconType.Warning
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // Display a dialog box saying there is nothing to copy forward. 
        public static void DataEntryNothingToCopyForwardDialog(Window owner)
        {
            // Display a dialog box saying there is nothing to propagate. Note that this should never be displayed, as the menu shouldn't be highlit if there is nothing to propagate
            // But just in case...
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Nothing to copy forward",
                // Height = 235,
                Problem = "Nothing to copy forward, as there are no files after this one.",
                Reason = "You are on the last file.",
                Icon = DialogIconType.Warning
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Tell the user Timelapse can't copy to all a null value
        /// </summary>
        public static void DataEntryCantCopyAsNullDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Can't do this operation",
                Icon = DialogIconType.Warning,
                // Height = 350,
                What = "Timelapse cannot do this operation.",
                Reason = "The control has, for some reason, a [i]null[/i] value that can't be copied.",
                Solution = $"Try one of the following:[br 2]" +
                           $"[li] Retype the value in this control with an appropriate value (including empty)" +
                           $"[li] Navigate to a different image and then back to this one and try to do this again.",
                Result = "Nothing has been changed.",

            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Ask the user to confirm value propagation from the last value
        /// </summary>
        public static bool? DataEntryConfirmCopyForwardDialog(Window owner, string text, int imagesAffected, bool checkForZero)
        {
            text = string.IsNullOrEmpty(text) ? string.Empty : text.Trim();
            string title = "Confirm «Copy Forward» for this field";
            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Question,
                // Height = 290,
                // Width = 630,
                What = "[i]Copy Forward[/i] can overwrite existing values. You can undo it afterwards ([i]Edit > Undo[/i] or Ctrl+Z).",
            };
            string emptyText = !checkForZero && string.IsNullOrEmpty(text)
                ? "(empty)"
                : string.Empty;
            dialog.Result += $"This operation will copy the current {emptyText} value \u00AB[b]{text}[/b]\u00BB from here to the last file of your selected files. {imagesAffected} files will be affected.";

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Ask the user to confirm value propagation to all selected files
        /// </summary>
        public static bool? DataEntryConfirmCopyCurrentValueToAllDialog(Window owner, String text, int filesAffected, bool checkForZero)
        {
            text = string.IsNullOrEmpty(text) ? string.Empty : text.Trim();
            string title = "Confirm «Copy to All» for this field";

            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Question,
                // Height = 290,
                What = "[i]Copy to All[/i] can overwrite existing values. You can undo it afterwards ([i]Edit > Undo[/i] or Ctrl+Z).",
            };
            dialog.Result += !checkForZero && string.IsNullOrEmpty(text)
                ? $"This operation will clear this field across all {filesAffected} of your selected files."
                : $"This operation will set this field to \u00AB[b]{text}[/b]\u00BB across all selected files. {filesAffected} files will be affected.";

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog();
        }

        public static bool DataEntryConfirmPropagateFromLastValueDialog(Window owner, string text, int imagesAffected)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Confirm «Propagate to Here» for this field";
            text = string.IsNullOrEmpty(text) ? string.Empty : text.Trim();
            string plural = imagesAffected > 1 ? "s" : string.Empty;

            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                Icon = DialogIconType.Question,
                DialogTitle = title,
                // Height = 315,
                What = "[i]Propagate to Here[/i] can overwrite existing values. You can undo it afterwards ([i]Edit > Undo[/i] or Ctrl+Z).",
                Reason = $"[li] The last non-empty value «[b]{text}[/b]» was seen {imagesAffected} file{plural} back."
                         + $"[li] That value will be used to update the selected field for those files between that last file and the current one. {imagesAffected} file{plural} will be affected.",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                },
            };

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            bool proceedWithOperation = dialog.BuildAndShowDialog() == true;
            if (proceedWithOperation && dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressPropagateFromLastNonEmptyValuePrompt = dialog.DontShowAgain.IsChecked.Value;
            }

            return proceedWithOperation;
        }
        #endregion

        #region MarkableCanvas Can't Open External PhotoViewer

        /// <summary>
        /// // Can't Open the External Photo Viewer. 
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="extension"></param>

        public static void MarkableCanvasCantOpenExternalPhotoViewerDialog(Window owner, string extension)
        {
            // Can't open the image file. Note that file must exist at this pint as we checked for that above.
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Can't open a photo viewer",
                // Height = 305,
                Reason = $"You probably don't have a default program set up to display a photo viewer for [i]{extension}[/i] files",
                Solution = $"Set up a photo viewer in your Windows Settings. Here are two ways to do this.[br 2]" +
                           $"[ni] Go to [i]Default apps[/i], select [i]Photo Viewer[/i] and then choose a desired photo viewer." +
                           $"[ni] Or, right-click on an [i]{extension}[/i] file and set the default viewer using [i]Open with...[/i]",
                Icon = DialogIconType.Error
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region No Updates Available / Timeout

        public static void NoUpdatesAvailableDialog(Window owner, string applicationName, Version currentVersionNumber)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = $"No updates to {applicationName} are available.",
                Icon = DialogIconType.Information,
                // Height = 230,
                Reason = $"You are running the latest version:[br 2]" +
                         $"[li] #DarkSlateGray[[b]{applicationName} v{currentVersionNumber}[/b]]",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static void CheckUpdatesTimedOutDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Timelapse could not check for newer versions.",
                Icon = DialogIconType.Information,
                // Height = 285,
                What = "Timelapse could not check to see if a newer version is available.",
                Reason = "The request timed out. Either the network is slow or the server is down.",
                Hint = "Try again later.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region MessageBox: File Selection

        /// <summary>
        /// // No files were missing in the current selection
        /// </summary>
        public static void FileSelectionNoFilesAreMissingDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "No Files are Missing.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 285,
                What = "No files are missing in the current selection.",
                Reason = "All files in the current selection were checked, and all are present.",
                Result = "No changes were made.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static void FileSelectionResettngSelectionToAllFilesDialog(Window owner, FileSelectionEnum selection)
        {
            // These cases are reached when 
            // 1) datetime modifications result in no files matching a custom selection
            // 2) all files which match the selection get deleted
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = "Resetting selection to <All files> as no files match the current selection";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 335,
                Result = "The [b]All files[/b] selection will be applied, where all files in your image set are displayed."
            };

            switch (selection)
            {
                case FileSelectionEnum.Custom:
                    dialog.Problem = "No files currently match the custom selection, so nothing can be shown.";
                    dialog.Reason = "No files match the criteria set in the current Custom selection.";
                    dialog.Hint = "Create a different custom selection and apply it view the matching files.";
                    break;
                case FileSelectionEnum.Folders:
                    dialog.Problem = "No files and/or image data were found for the selected folder, so nothing can be shown.";
                    dialog.Reason = "Perhaps they were deleted during this session?";
                    dialog.Hint = "Try other folders or another selection. ";
                    break;
                case FileSelectionEnum.Missing:
                    // We should never invoke this, as its handled earlier.
                    dialog.Problem = "Missing files were previously selected. However, none of the files appear to be missing, so nothing can be shown.";
                    break;
                case FileSelectionEnum.MarkedForDeletion:
                    dialog.Problem = "Files marked for deletion were previously selected, but no files are currently marked so nothing can be shown.";
                    dialog.Reason = "No files have their [b]Delete?[/b] field checked.";
                    dialog.Hint = $"If you have files you think should be marked for deletion, check their [b]Delete?[/b] field and then reselect files marked for deletion.";
                    break;
                case FileSelectionEnum.All:
                default:
                    throw new NotSupportedException($"Unhandled selection {selection}.");
            }

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region MissingFilesNotFound / Missing Folders

        public static void MissingFileSearchNoMatchesFoundDialog(Window owner, string fileName)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = $"Timelapse could not find any matches to {fileName}";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                // Height = 430,
                What = "Timelapse tried to find the missing image with no success.",
                Reason = $"Timelapse searched the other folders in this image set, but could not find another file that:[br 2]" +
                         $"[li] was named  #DarkSlateGray[[e]{fileName}[/e]], and" +
                         $"[li] was not already associated with an existing entry.",
                Hint = $"If the original file was[br 2]" +
                       $"[li] [b]deleted[/b]: check your [e]{File.DeletedFilesFolder}[/e] folder to see if its there." +
                       $"[li] [b]moved[/b] outside of this image set: try to find it and move it back in." +
                       $"[li] [b]renamed[/b]: you have to find it yourself and restore its original name.[br 12]" +
                       $"Of course, you can just leave things as they are, or delete this image's data field if it has little value to you.",
                Icon = DialogIconType.Question
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Offered when a search of every folder in the image set is taking a while (see TimelapseWindow.RunSearchOfferingToLocateAsync):
        /// keep searching, or locate what's wanted yourself. Returned unshown, as the search may finish (and close it) while it shows.
        /// Its OK button (returns true) is relabelled locateButtonText; its Cancel button (returns false, as do Escape and closing the
        /// window) is relabelled "Keep searching", so dismissing it just lets the search carry on.
        /// </summary>
        public static FormattedDialog SearchTakingAWhileDialog(Window owner, string title, string what, string locateButtonText, string locateResult)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog(MessageBoxButtonType.OKCancel)
            {
                Owner = owner,
                DialogTitle = title,
                What = what + "[br 18]For large image sets on network drives, this can take several minutes.",
                Solution = "[li] [e]Keep searching[/e]: Timelapse carries on, and shows what it finds when it's done. You can still cancel it later."
                           + $"[li] [e]{locateButtonText}[/e]: {locateResult} This is much faster if you know where to look.",
                Icon = DialogIconType.Information
            };
            RelabelDialogButton(dialog, "OkButton", locateButtonText);
            RelabelDialogButton(dialog, "CancelButton", "Keep searching");
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog;
        }

        // Give one of a FormattedDialog's buttons new text, letting it grow to fit (its buttons are a fixed 80 wide, which clips longer text)
        private static void RelabelDialogButton(FormattedDialog dialog, string buttonName, string text)
        {
            if (dialog.FindName(buttonName) is Button button)
            {
                button.Content = text;
                button.MinWidth = button.Width;
                button.Width = double.NaN;
                button.Padding = new Thickness(12, 0, 12, 0);
            }
        }

        /// <summary>
        /// Before the integrity check of an image set's data file, when there's reason to think something may be wrong (see
        /// DatabaseIntegrityRecord.CheckNeed.PossibleIssue): say so, and let the user do the check or skip it. Returns true to do it.
        /// Escape and closing the window skip the check, as does "Skip the check"; the image set carries on opening either way.
        /// </summary>
        public static bool IntegrityCheckConfirmDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;
            var dialog = new FormattedDialog(MessageBoxButtonType.OKCancel)
            {
                Owner = owner,
                DialogTitle = "A potential issue with your database",
                What = "Timelapse detected a potential issue with your database, and would like to perform an integrity check on it."
                       + " This is just a precaution, but we do recommend that you allow it."
                       + " Depending on the size and location of your database, this could take a few seconds to several minutes.",
                Solution = "[li] [e]Do the check[/e]: recommended. You can still skip it while it runs."
                           + "[li] [e]Skip the check[/e]: the image set opens without it, and Timelapse will ask again the next time you open it.",
                Hint = "If you skip the check, you can do it later via [e]Help | Utilities | Check database integrity...[/e]",
                Icon = DialogIconType.Warning,
                // A set width, so the dialog's height is measured at the width it shows at (see FormattedDialog.OptimizeDialogSizeSimple),
                // with room for all the text and the buttons
                Width = 620
            };
            RelabelDialogButton(dialog, "OkButton", "Do the check");
            RelabelDialogButton(dialog, "CancelButton", "Skip the check");
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            bool doTheCheck = dialog.BuildAndShowDialog() == true;
            Mouse.OverrideCursor = cursor;
            return doTheCheck;
        }

        /// <summary>
        /// Some database files picked for checking in aren't in a sub-folder of the image set's root folder, so can't be checked in
        /// </summary>
        public static void CheckInDatabasesNotUnderRootFolderDialog(Window owner, string rootFolderPath, List<string> leftOutPaths)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = leftOutPaths.Count == 1 ? "A database file can't be checked in" : $"{leftOutPaths.Count} database files can't be checked in",
                Problem = "These database files aren't in a folder inside your image set's root folder:"
                          + string.Concat(leftOutPaths.Take(10).Select(path => $"[li] #DarkSlateGray[[e]{path}[/e]]"))
                          + (leftOutPaths.Count > 10 ? $"[li] ...and {leftOutPaths.Count - 10} more" : string.Empty),
                Reason = $"Only database files in a folder inside the root folder can be checked in, as their folders become part of the image set:[br 2][li] #DarkSlateGray[[e]{rootFolderPath}[/e]]",
                Solution = "Move them (with their images) into a folder inside the root folder, then check them in.",
                Icon = DialogIconType.Warning
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static void MissingFoldersInformationDialog(Window owner, int count)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;

            string title = $"{count} of your folders could not be found";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Problem = $"Timelapse checked for the folders containing your image and video files, and noticed that {count} are missing.",
                Reason = "These folders may have been moved, renamed, or deleted since Timelapse last recorded their location.",
                Solution = $"If you want to try to locate missing folders and files, select:" +
                $"[li] [e]Edit | Try to find missing folders...[/e] to have Timelapse help locate those folders, or" +
                $"[li] [e]Edit | Try to find this (and other) missing files...[/e] to have Timelapse help locate one or more missing files in a particular folder.",
                Hint = $"Everything will still work as normal, except that a [i]Missing file[/i] placeholder image will be displayed instead of the actual image.[br 18]" +
                       $"Searching for the missing folders is optional.",
                Icon = DialogIconType.Warning
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
            Mouse.OverrideCursor = cursor;
        }

        #endregion

        #region ImageSetLoading

        /// <summary>
        /// No images were found in the root folder or subfolders, so there is nothing to do
        /// </summary>
        public static void ImageSetLoadingNoImagesOrVideosWereFoundDialog(Window owner, string selectedFolderPath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "No images or videos were found.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                Problem = $"No images or videos were found in this folder or its subfolders:[br 2]" +
                          $"[li] #DarkSlateGray[[e]{selectedFolderPath}[/e]]",
                Reason = $"Neither the folder nor its sub-folders contain:[br 2]" +
                         $"[li] image ([i].jpg[/i]) files " +
                         $"[li] video ([i].avi[/i] or [i].mp4[/i]) files",
                Solution = $"Timelapse aborted the load operation.",
                Hint = $"Locate your template in a folder containing (or whose subfolders contain) image or video files.",
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region FormattedDialog MenuFile CSV Export

        /// <summary>
        /// Export data for this image set as a.csv file, but confirm, as only a subset will be exported since a selection is active
        /// </summary>
        public static bool? MenuFileExportCSVOnSelectionDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Exporting to a .csv file on a selected view";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                // Height = 420,
                What = "Only a subset of your data will be exported to the .csv file.",
                Reason = "As your selection (in the [i]Select[/i] menu) is not set to view [i]All files[/i], "
                             + "only data for these selected files will be exported. ",
                Solution = "Click:" +
                           "[li] [b]Okay[/b] to export just this subset. "
                           + "[li] [b]Cancel[/b] to export data for all your files instead, after which you should:"
                               + $"[ni 2] Select [b]Select | All Files[/b]"
                               + "[ni 2] Retry exporting your data as a [i].csv[/i] file.",
                Hint = $"{dontShowMessageAgainInstructions}",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                }
            };
            bool? exportCsv = dialog.BuildAndShowDialog();

            if (dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressSelectedCsvExportPrompt = dialog.DontShowAgain.IsChecked.Value;
            }
            return exportCsv;
        }

        /// <summary>
        /// Export data for this image set as a.csv file, but confirm, as only a subset will be exported since a selection is active
        /// </summary>
        public static void MenuFileExportFailedForUnknownReasonDialog(Window owner, string fileName)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Exporting failed for an unkown reason...";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                // Height = 280,
                Title = title,
                What = $"Exporting your data to the file below failed for an unknown reason[br 2]" +
                           $"[li]  #DarkSlateGray[[e]{fileName}[/e]]",
                Hint = $"If you continue to have this issue, {emailSaulForHelp}.",
            };

            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Cant write the spreadsheet file
        /// </summary>
        public static void MenuFileCantWriteSpreadsheetFileDialog(Window owner, string csvFilePath, string exceptionName, string exceptionMessage)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"MenuFileCantWriteSpreadsheetFileDialog: '{csvFilePath}'. {exceptionName}: {exceptionMessage}");
            const string title = "Can't write the spreadsheet file.";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 340,
                Title = title,
                Problem = $"The following file can't be written:[br 2]" +
                          $"[li] #DarkSlateGray[[e]{csvFilePath}[/e]]",
                Reason = "You may already have it open in Excel or another application.",
                Solution = "If the file is open in another application, close it and try again.",
                Hint = $"{exceptionName}: {exceptionMessage}"
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Export data for this image set as a.csv file, but confirm, as only a subset will be exported since a selection is active
        /// </summary>
        public static void MenuFileExportRequiresAllFilesSelected(Window owner, string whereToExport)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = $"Can't do the {whereToExport} export, as only a subset of your files are selected ";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                // Height = 280,
                Title = title,
                What = $"Exporting [e]{whereToExport}[/e] requires that you have all your files selected, " +
                        "but you are only viewing a subset of them",
                Solution = $"Do [e]Select | All files[/e] and then try exporting again.",
            };

            dialog.BuildAndShowDialog();
        }
        #endregion

        #region CamtrapDP-specific exporting

        // Confirm closing this template and creating a new one
        public static bool? ExportToCamtrapDPExplanation(Window owner)
        {
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Export all data as CamtrapDP files",
                Icon = DialogIconType.Question,
                // Height = 480,
                What = $"To export all your data as CamtrapDP files, you will be asked to select a folder. " +
                       $"Timelapse will then create a new folder within that called [i]{File.CamtrapDPExportFolder}[/i], " +
                       $"and will export four files as required by the CamtrapDP standard into that folder.[br 2]" +
                       $"[li] #DarkSlateGray[[e]{File.CamtrapDPDataPackageJsonFilename}[/e]]" +
                       $"[li] #DarkSlateGray[[e]{File.CamtrapDPDeploymentCSVFilename}[/e]]" +
                       $"[li] #DarkSlateGray[[e]{File.CamtrapDPMediaCSVFilename}[/e]]" +
                       $"[li] #DarkSlateGray[[e]{File.CamtrapDPObservationsCSVFilename}[/e]]",
                Result = $"You should be able to upload these files to a CamptrapDP-compatable data repository, " +
                         $"as Timelapse configures each one to conform to the CamtrapDP standard.",
                Hint = $"CamptrapDP requires filled in values for various fields. " +
                       $"Timelapse will warn you if some are missing.[br 14]" +
                       $"CamtrapDP csv files, if opened in Excel, may display accented characters oddly.[br 14]" +
                       $"See CamtrapDP web site for:" +
                       $"[li] [link:{ExternalLinks.CamtrapWebSite}|CamtrapDP specifications] detailing the CamtrapDP standard" +
                       $"[li] [link:{ExternalLinks.CamtrapWebSiteValidation}|CamtrapDP validation page] for testing and validating your files before uploading.",

            };
            return dialog.BuildAndShowDialog();
        }
        #endregion

        #region DataExported To CSV
        // A message saying that the folder data was exported to various CSV files
        public static void AllDataExportedToCSV(Window owner, string folderPath, List<string> files, bool imageDataIncluded)
        {
            // Warn the user that these files cannot be modified
            string title = "The following CSV files were written";
            string fileList = string.Empty;
            foreach (string file in files)
            {
                fileList += $"[li] #DarkSlateGray[[e]{file}[/e]]";
            }

            string result = imageDataIncluded
                ? $"[li] Image data was exported to #DarkSlateGray[[e]{File.CSVImageDataFileName}[/e]] " +
                  $"(data in that file can be altered and imported back into Timelapse)."
                : string.Empty;

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 355,
                What = $"All data was exported to files located under this folder:[br 1]#DarkSlateGray[[b]{folderPath}[/b]][br 1]" +
                       $"{fileList}",
                Result = $"{result}[li] Each folder data level was exported to a file whose name is the same as the folder data level."
            };
            dialog.BuildAndShowDialog();
        }

        // Cant open the file using Excel
        public static void MenuFileCantOpenExcelDialog(Window owner, string csvFilePath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Can't open Excel.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 265,
                Problem = $"Excel could not be opened to display this file:[br 2]" +
                          $"[li] #DarkSlateGray[[e]{csvFilePath}[/e]]",
                Solution = "You can manually start Excel and then open the [i].csv[/i] file via Excel.",

            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Give the user some feedback about the CSV export operation
        /// </summary>
        public static void MenuFileCSVDataExportedDialog(Window owner, string csvFileName)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Data exported.";
            // since the exported file isn't shown give the user some feedback about the export operation
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 395,
                // Width = 630,
                Title = title,
                What = "The selected data was exported to [br 2]"
                           + $"[li] #DarkSlateGray[[e]{csvFileName}[/e]]",
                Result =
                        $"This file is overwritten every time you export it. Backups can be found in the [e]{File.BackupFolder}[/e] folder.",
                Hint = $"[li] You can open this file with most spreadsheet programs, such as Excel." +
                           $"[li] If you make changes in the spreadsheet file, you will need to import it to see those changes." +
                           $"[li] If needed, select [e]Options|Preferences[/e] to change the [i]Date[/i] and [i]Time[/i] formats.[br 12]" +
                           $"{dontShowMessageAgainInstructions}",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                }
            };

            bool? result = dialog.BuildAndShowDialog();
            if (result.HasValue && result.Value && dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressCsvExportDialog = dialog.DontShowAgain.IsChecked.Value;
            }
        }
        #endregion

        #region Data Imported To CSV
        private static readonly string importingCSVRules = $"[b]The first row[/b] in the [i].csv[/i] file must comprise column headers, where:[br 2]"
                                           + $"[li] [b]File[/b] must be included."
                                           + $"[li] [b]RelativePath[/b] must be included if any of your images are in subfolders."
                                           + $"[li] [b]Other headers[/b] are a subset of your template's DataLabels (columns can be omitted)."
                                           + $"[li] [b]Header labels[/b] must match its corresponding DataLabel labels"
                                           + $"[br 14][b]Subsequent rows[/b] define the data for each file, where data must match the Header/Template type:"
                                           + $"[li] [b]File[/b] data must match the name of the file you want to update."
                                           + $"[li] [b]RelativePath[/b] data should match the sub-folder path containing that file, if any."
                                           + $"[li] [b]Counter, Integer and Decimal[/b] data must be blank, 0, or a positive integer."
                                           + $"[li] [b]DateTime[/b], [b]Date[/b] and [b]Time[/b] data must follow the specific date/time formats (see [e]File|Export data[/e])."
                                           + $"[li] [b]Flag[/b] and [b]DeleteFlag[/b] data must be [i]true[/i] or [i]false[/i]."
                                           + $"[li] [b]FixedChoice[/b] and [b]MultiChoice[/b] data should exactly match a corresponding list item defined in the template, or empty."
                                           + $"[li] [b]Folder[/b] and [b]ImageQuality[/b] columns, if included, are skipped over."
                                           + $"[br 14][b]Important:[/b] The [i]csv[/i] row is skipped if its [b]RelativePath/File[/b] location does not match a file in the Timelapse database.";

        private static readonly string importingCSVRulesDetailsHeading = $"Expand this section to see rules for importing CSV files.";


        /// <summary>
        /// Tell the user how importing CSV files work. Give them the opportunity to abort.
        /// </summary>
        public static bool? MenuFileHowImportingCSVWorksDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "How importing .csv data works";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                // Height = 580,
                // Width = 640,
                Title = title,
                What = "Importing data from a [i].csv[/i] (comma separated value) file follows the rules below.[br 14]" + importingCSVRules,
                Hint = $"Warnings will be generated if Timelapse encounters any issues in your [i].csv[/i] file.[br 18]"
                       + $"{dontShowMessageAgainInstructions}",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                }
            };
            bool? result = dialog.BuildAndShowDialog();
            if (dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressCsvImportPrompt = dialog.DontShowAgain.IsChecked.Value;
            }

            return result;
        }

        // CSV import Cancelled on user's request
        public static void MenuFileImportCSVFileCancelledDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Importing of data from CSV file cancelled.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 265,
                What = $"Importing of data from a CSV file was cancelled by you",
                Result = "Nothing was imported, so your data remains unchanged.",
                DetailsHeading = importingCSVRulesDetailsHeading,
                Details = importingCSVRules

            };
            dialog.BuildAndShowDialog();
        }

        // CSV import Cancelled as can't read file
        public static void MenuFileImportCSVFileCannotBeReadDialog(Window owner, string csvFileName, List<string> resultAndImportErrors)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Timelapse could not open or read your .csv file.";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                Title = title,
                Problem = $"The file #DarkSlateGray[[e]{csvFileName}[/e]] could not be opened or read.",
                Solution = "The solution depends on which of the following caused the issue.",
                Result = "Importing of data from the CSV file was aborted. No changes were made.",
                DetailsHeading = importingCSVRulesDetailsHeading,
                Details = importingCSVRules
            };


            if (resultAndImportErrors != null)
            {
                foreach (string importError in resultAndImportErrors)
                {
                    string prefix = "[li] ";
                    dialog.Solution += prefix + importError;
                }
            }

            dialog.BuildAndShowDialog();
        }

        // CSV import Cancelled as it doesn't contain any data rows (perhaps just headers, or is blank)
        public static void MenuFileImportCSVFileNoDataPresentDialog(Window owner, string csvFileName, List<string> resultAndImportErrors)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Your .csv file does not contain any data";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                Title = title,
                Problem = $"The file #DarkSlateGray[[e]{csvFileName}[/e]] does not contain any data.",
                Reason = "This is what Timelapse saw.",
                Result = "Importing of data from the CSV file was aborted. No changes were made.",
                DetailsHeading = importingCSVRulesDetailsHeading,
                Details = importingCSVRules
            };

            if (resultAndImportErrors != null)
            {
                foreach (string importError in resultAndImportErrors)
                {
                    string prefix = "[li] ";
                    dialog.Reason += prefix + importError;
                }
            }

            dialog.BuildAndShowDialog();
        }

        // CSV import Cancelled as the csv file contains headers that do not match those in the template
        public static void MenuFileImportCSVAbortedAsHeaderErrors(Window owner, string csvFileName, List<string> resultAndImportErrors)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Importing aborted as your CSV file header contains errors";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                Title = title,
                Problem = $"The header (first row) in your file #DarkSlateGray[[e]{csvFileName}[/e]] contains errors.",
                Reason = "This is what Timelapse saw.",
                Result = "Importing of data from the CSV file was aborted. No changes were made.",
                DetailsHeading = importingCSVRulesDetailsHeading,
                Details = importingCSVRules
            };

            if (resultAndImportErrors != null)
            {
                foreach (string importError in resultAndImportErrors)
                {
                    string prefix = "[li] ";
                    dialog.Reason += prefix + importError;
                }
            }

            dialog.BuildAndShowDialog();
        }

        // CSV import Cancelled as csv data columns contain errors
        public static void MenuFileImportCSVAbortedAsDataErrors(Window owner, string csvFileName, List<string> resultAndImportErrors)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Importing aborted as your CSV file data contains errors";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                Title = title,
                Problem = $"The data in your file #DarkSlateGray[[e]{csvFileName}[/e]] contains errors.",
                Reason = "This is what Timelapse saw.",
                Result = "Importing of data from the CSV file was aborted. No changes were made.",
                DetailsHeading = importingCSVRulesDetailsHeading,
                Details = importingCSVRules
            };

            if (resultAndImportErrors != null)
            {
                foreach (string importError in resultAndImportErrors)
                {
                    string prefix = "[li] ";
                    dialog.Reason += prefix + importError;
                }
            }
            
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// CSV file imported, perhaps with warnings
        /// </summary>
        public static void MenuFileCSVFileImportedDialog(Window owner, string csvFileName, List<string> warnings)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            bool warningsExist = warnings.Count > 0;
            string title = "CSV file imported";
            if (warningsExist)
            {
                title += " but with warnings";
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                What = $"The file #DarkSlateGray[[e]{csvFileName}[/e]] was successfully imported.",
                Hint = $"Check your data. If it is not what you expect, restore your data by using latest backup file in [e]{File.BackupFolder}[/e]. {backupsLinkAndDirections}"
            };
            if (warningsExist)
            {
                dialog.Result = "Warnings are listed below, where some fields may not have been updated.";
                foreach (string warning in warnings)
                {
                    string prefix = warning[0] == '-' ? "   " : "[li] ";
                    dialog.Result += Environment.NewLine + prefix + warning;
                }

                dialog.Details = importingCSVRules;
                dialog.DetailsHeading = importingCSVRulesDetailsHeading;
            }

            dialog.BuildAndShowDialog();

        }

        /// <summary>
        /// Can't import the .csv file (fallback, unknown reason)
        /// </summary>
        public static void MenuFileCantImportCSVFileDialog(Window owner, string csvFileName, string exceptionMessage)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"MenuFileCantImportCSVFileDialog: '{csvFileName}'. {exceptionMessage}");
            const string title = "Can't import the .csv file.";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                Problem = $"The file #DarkSlateGray[[e]{csvFileName}[/e]] could not be opened or its rows read.",
                Reason = "The [b]Details[/b] section below provides a technical explanation",
                Result = "Importing of data from the CSV file was aborted. No changes were made.",
                DetailsHeading = "Expand to see the technical reason behind this issue.",
                Details = $"[li] {exceptionMessage}"
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region ExportCurrentImage
        /// <summary>
        /// Can't export the currently displayed image as a file
        /// </summary>
        public static void MenuFileCantExportCurrentImageDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Can't export this file!";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                Problem = "Timelapse can't export a copy of the current image or video file.",
                Reason = "It is likely a corrupted or missing file.",
                Solution = "Make sure you have navigated to, and are displaying, a valid file before you try to export a copy of it."
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region MenuEdit

        /// <summary>
        /// Tell the user how duplicates work, including showing a problem statement if the sort order isn't optimal. Give them the opportunity to abort.
        /// THe various flags determine whether to show or hide the duplicate information, and how to deal with the DontShowAgain checkbox, as we always want
        /// the problem message to appear regardless of the state of DontShowAgain.
        /// </summary>
        /// TODO: The text and fromatting can be cleaned up a bit, but not crucial
        public static bool? MenuEditHowDuplicatesWorkDialog(Window owner, bool sortTermsOKForDuplicateOrdering, bool showProblemDescriptionOnly)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Duplicate this record - What it is for, and caveats";

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 355,
                // Width = 640,
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                }
            };

            if (false == sortTermsOKForDuplicateOrdering)
            {
                dialog.What =
                    "[b]Duplicate this record[/b] works best with [e]Sorting[/e] set to either [e]Sort | By relative Path + DateTime[/e], or [e]Sort |by DateTime[/e]. Otherwise, duplicate records may not appear next to each other.";
                if (showProblemDescriptionOnly)
                {
                    dialog.Hint += "You may want to change your sort order before proceeding.";
                }
                else
                {
                    dialog.What += "[br 2]* You may want to change your sort order before proceeding.";
                }
            }

            if (showProblemDescriptionOnly == false)
            {
                dialog.What += $"[li] [e]Duplicating a record[/e] creates a new copy of the current record."
                               + $"[li] Using duplicates, you can have the same field describe multiple things in your image.[br 14]"
                               + $"For example, let's say you have a [b]Choice[/b] box called [i]Species[/i] used to identify animals in your image. "
                               + $"If more than one animal is in the image, you can use the original image to record the first species (e.g., Deer) "
                               + $"and then use one (or more) dupicate records to record the other species that are present (e.g., Elk)";
                dialog.Result = $"[li]A duplicate record will be created linked to the image or video file. The file itself is not duplicated." +
                                $"[li]If you export your data to a CSV file, each duplicates will appear in its own row ";

                dialog.Hint = $"Duplicates come with several caveats.[br 2]"
                              + $"[li] Use [b]Sort | Relative Path + Date Time (default)[/b] to ensure that duplicates appear in sequence."
                              + $"[li] In the overview, a duplicate is created for each selected record, and the records are then unselected."
                              + $"[li] Duplicates in the exported CSV file are identifiable as rows with the same relative path and file name."
                              + $"[li] [e]Deleting duplicates[/e]: Duplicate records are associated with the same single image or video file. "
                              + $"Consequently, if you delete the image or video file associated with a duplicate record, other duplicates to that image or video will no longer be able to display that file.[br 18]"
                              + $"{dontShowMessageAgainInstructions}";
            }

            bool? result = dialog.BuildAndShowDialog();
            if (dialog.DontShowAgain.IsChecked.HasValue && showProblemDescriptionOnly == false)
            {
                GlobalReferences.TimelapseState.SuppressHowDuplicatesWork = dialog.DontShowAgain.IsChecked.Value;
            }

            return result;
        }

        public static bool? MenuEditDuplicateSelectedRecordsConfirmDialog(Window owner, int count, bool useCurrentValues)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = $"Duplicate {count:N0} records?",
                Icon = DialogIconType.Question,
                What = $"You have selected {count:N0} records in the overview.",
                Result = $"[li]{count:N0} duplicate records will be created, filled in with {(useCurrentValues ? "their current" : "default")} values."
                         + "[li]The records will then be unselected.",
                Hint = "You can remove all of these duplicates at once by undoing ([i]Edit > Undo[/i] or Ctrl+Z)."
            };
            return dialog.BuildAndShowDialog();
        }

        public static void MenuEditDuplicateSelectedRecordsProblemDialog(Window owner, bool databaseUnchanged, string reason)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "A problem occurred while duplicating the selected records",
                Icon = DialogIconType.Error,
                Problem = databaseUnchanged
                    ? "Timelapse could not duplicate the selected records."
                    : "The duplicates were created, but Timelapse could not show them as usual.",
                Reason = reason,
                Result = databaseUnchanged
                    ? "No records were changed or added."
                    : "Timelapse selected the files again from the database. Some of the duplicates may not appear, depending on your current selection and sort order."
            };
            dialog.BuildAndShowDialog();
        }

        public static void MenuEditDuplicatesPleaseWait(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Please wait a bit before trying multiple duplications";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 305,
                Problem = "Duplication needs to wait until the previous duplication is completed",
                Reason = $"[li] When you duplicate a file, Timelapse updates the database, which takes a bit of time." +
                         "[li] Wait until the previous duplication finishes  before duplicating again.",
                Hint = "The cursor will change to a normal cursor when the previous duplication is done.",
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region FormattedDialog VideoFrames
        public static bool? MenuEditExtractVideoFrameSortOrderWarning(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Extract video frame - the sort order is not ideal";

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 335,
                Problem =
                       $"[e]Extract video frame and create record[/e] works best with [i]Sorting[/i] set to either:[br 2]" +
                        $"[li] [b]Sort | By relative Path + DateTime (default)[/b], or" +
                        $"[li] [b]Sort | By DateTime[/b].",
                Result = "If you continue, the video record and the extracted frame record may not appear in sequence.",
                Hint = "This is not an error. Still, consider changing your sort order before proceeding."
            };
            return dialog.BuildAndShowDialog();
        }

        public static void MenuEditExtractVideoFrameProblem(Window owner, string reason)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Could not extract the video frame";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 335,
                Problem = "Timelapse can't extract a video frame from the currently displayed video.",
                Reason = reason,
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region FormattedDialog for Quickpaste
        public static void MenuEditCouldNotImportQuickPasteEntriesDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Could not import QuickPaste entries";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 335,
                Problem = "Timelapse could not find any [i]QuickPaste[/i] entries in the selected database",
                Reason = "When an analyst creates [i]QuickPaste[/i] entries, those entries are stored in the database file "
                         + "associated with the image set being analyzed.[br 18]" +
                         "Since none were found, it is likely that no one had created any [i]QuickPaste[/i] entries when analyzing that image set.",
                Hint = "Perhaps the [i]QuickPaste[/i] entries you want are stored in a different database?",
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region FormattedDialog Populate DataFields
        /// <summary>
        /// There are no displayable images, and thus no metadata to choose from
        /// </summary>
        public static void MenuEditPopulateDataFieldWithMetadataDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error("MenuEditPopulateDataFieldWithMetadataDialog: Current image or video is missing or corrupted.");
            const string title = "Timelapse could not extract metadata";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 335,
                Problem = $"Timelapse can't extract any metadata, as the currently displayed image or video is missing or corrupted.",
                Reason = "Timelapse tries to examines the currently displayed image or video for its metadata.",
                Hint = "Navigate to a displayable image or video, and try again.",

            };
            dialog.BuildAndShowDialog();
        }

        public static void MenuEditRereadDateTimesFromMetadataDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Timelapse could not re-read date metadata";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Error,
                // Height = 335,
                Problem = $"Timelapse can't extract any date metadata, as the currently displayed image or video is missing or corrupted.",
                Reason = "Timelapse tries to examines the currently displayed image or video for its date metadata.",
                Hint = "Navigate to a displayable image or video, and try again.",
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Some of the recognition categories that would populate a Choice field don't match its menu items.
        /// categoryKind is "detection" or "classification".
        /// Returns true if the user clicks Ok to populate the field anyway, or the Update button to update the template first
        /// (then updateTemplate is true). Returns false if the user cancels.
        /// </summary>
        public static bool PopulateChoiceFieldWithMismatchedCategoriesDialog(Window owner, string choiceFieldLabel, string categoryKind, List<string> mismatchedCategories, out bool updateTemplate)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            ThrowIf.IsNullArgument(mismatchedCategories, nameof(mismatchedCategories));
            updateTemplate = false;
            string categories = $"{categoryKind} categories";
            List<string> sortedMismatches = [.. mismatchedCategories];
            sortedMismatches.Sort(StringComparer.OrdinalIgnoreCase);
            StringBuilder mismatchList = new();
            foreach (string mismatch in sortedMismatches)
            {
                mismatchList.Append($"[li] {mismatch}");
            }

            // A short list of mismatched categories is shown in What; a longer one goes in the collapsible, scrollable Details section
            const int maxCategoriesInWhat = 6;
            bool isShortList = sortedMismatches.Count <= maxCategoriesInWhat;
            string notSelectable = $"They will still be shown in the field, but you won't be able to select them from its menu.";
            string what = isShortList
                ? $"These {categories}, found in your selected files, aren't items in the [e]{choiceFieldLabel}[/e] menu. {notSelectable}[br 2]{mismatchList}"
                : $"{sortedMismatches.Count} {categories} found in your selected files aren't items in the [e]{choiceFieldLabel}[/e] menu (see [e]Details[/e] below).[br]{notSelectable}";

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = $"Some {categories} aren't in the {choiceFieldLabel} menu",
                // Slightly wider than the default (MaxWidth 640) so the Update line in Solution doesn't wrap
                MaxWidth = 700,
                Width = 700,
                Icon = DialogIconType.Warning,
                What = what,
                Result = $"Updating adds the categories to this template's [e]{choiceFieldLabel}[/e] menu. Copies of this template used elsewhere won't have them.",
                Solution = $"[li] [b]Update [i]{choiceFieldLabel}[/i]'s menu items to include these categories[/b] adds them, then populates the field,"
                           + "[li] [b]Ok[/b] populates the field without changing the menu,"
                           + "[li] [b]Cancel[/b] returns without populating the field.",
                Hint = "[li] You can modify menu items yourself in the Template Editor:"
                       + $"[li 2] edit the [e]{choiceFieldLabel}[/e] [i]List[/i], or"
                       + $"[li 2] use the [i]Species Editor[/i] (Template's [i]File[/i] menu) to extract the {categories} from the recognition file.",
                Details = isShortList ? string.Empty : mismatchList.ToString(),
                DetailsHeading = $"Click to show the {sortedMismatches.Count} {categories} that aren't in the menu",
            };

            // The Update button goes at the left of the button row, apart from Ok and Cancel
            Button updateButton = dialog.ExtraButton;
            // The button shows the field name in bold italics, matching how it appears in the dialog text
            TextBlock updateButtonText = new();
            updateButtonText.Inlines.Add(new Run("Update "));
            updateButtonText.Inlines.Add(new Run(choiceFieldLabel) { FontWeight = FontWeights.Bold, FontStyle = FontStyles.Italic });
            updateButtonText.Inlines.Add(new Run("'s menu items to include these categories"));
            updateButton.Content = updateButtonText;
            updateButton.Visibility = Visibility.Visible;
            if (updateButton.Parent is System.Windows.Controls.Panel { Parent: Grid dialogGrid } buttonPanel)
            {
                buttonPanel.Children.Remove(updateButton);
                Grid.SetRow(updateButton, Grid.GetRow(buttonPanel));
                Grid.SetColumn(updateButton, 0);
                Grid.SetColumnSpan(updateButton, dialogGrid.ColumnDefinitions.Count);
                updateButton.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                updateButton.Margin = new(10);
                dialogGrid.Children.Add(updateButton);
            }
            bool updateClicked = false;
            updateButton.Click += (_, _) =>
            {
                updateClicked = true;
                dialog.DialogResult = true;
            };

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            bool proceed = dialog.BuildAndShowDialog() == true;
            updateTemplate = proceed && updateClicked;
            return proceed;
        }

        /// <summary>
        /// Populating a data field would overwrite existing, different values in some of the selected files.
        /// Returns true if the user clicks Ok to overwrite them, or false if the user cancels.
        /// </summary>
        public static bool PopulateFieldOverwriteWarningDialog(Window owner, string fieldLabel, int overwriteCount, int selectedCount)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string files = selectedCount == 1 ? "file" : "files";
            string has = overwriteCount == 1 ? "has" : "have";
            string values = overwriteCount == 1 ? "value" : "values";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = $"Overwrite existing data in {fieldLabel}?",
                Icon = DialogIconType.Warning,
                What = $"{overwriteCount:N0} of {selectedCount:N0} selected {files} already {has} a different value in [e]{fieldLabel}[/e]. "
                       + $"Populating the field will overwrite those {values}.",
                Solution = "Select:"
                           + "[li] [b]Ok[/b] to overwrite them and populate the field,"
                           + "[li] [b]Cancel[/b] to return without populating the field.",
                Hint = "Overwritten values can't be recovered, so cancel if you want to keep them.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog() == true;
        }

        #endregion

        #region FormattedDialog Deletions and Missing
        public static void MenuEditNoFilesMarkedForDeletionDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "No files are marked for deletion";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 270,
                Problem = "You are trying to delete files marked for deletion, but no files have their [b]Delete?[/b] field checked.",
                Hint = "If you have files that you think should be deleted, check-mark their [b]Delete?[/b] field.",
            };
            dialog.BuildAndShowDialog();
        }

        public static void MenuEditNoFoldersAreMissing(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "No folders appear to be missing";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 270,
                What = "You asked to to find any missing folders, but none appear to be missing.",
                Hint = "You don't normally have to do this check yourself, as a check for missing folders is done automatically whenever you start Timelapse.",
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region MenuOptions
        public static void MenuOptionsCantPopulateDataFieldWithEpisodeAsNoFilesDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Cannot populate a field with Episode data";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 285,
                Problem = $"Timelapse cannot currently populate any fields with [i]Episode[/i] data.",
                Reason = "There are no files in the current selection.",
                Hint = "Expand the current selection, or add some images or videos. Then try again."
            };
            dialog.BuildAndShowDialog();
        }

        public static void MenuOptionsCantPopulateDataFieldWithEpisodeAsNoNoteFields(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Cannot populate a field with Episode data";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 305,
                Problem = $"Timelapse cannot currently populate any fields with Episode data.",
                Reason = "Episode data would be put in a [i]Note[/i] field, but none of your fields are [i]Notes[/i].",
                Hint = $"Using the Timelapse Template Editor, modify your template [i].tdb[/i] file to include a [i]Note[/i] field."
            };
            dialog.BuildAndShowDialog();
        }

        public static bool MenuOptionsCantPopulateDataFieldWithEpisodeAsSortIsWrong(Window owner, bool searchTermsOk, bool sortTermsOk)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "You may not want to populate this field with Episode data";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                Problem = "You may not want to populate this field with [i]Episode[/i] data.",
                Solution = $"Select:[br 2]" +
                           $"[li] [b]Okay[/b] to populate this field anyways, or" +
                           $"[li] [b]Cancel[/b] to abort populating this field with [i]Episode[/i] data"
            };


            string reason = "";
            string hint = "";

            if (!searchTermsOk)
            {
                if (!sortTermsOk)
                {
                    reason += "1. ";
                }

                reason += "Your current file selection includes search terms that may omit files in an Episode.";
                hint += $"Use the [i]Select[/i] menu to select either:[br 2]" +
                        $"[li] [b]All file[/b], or" +
                        $"[li] [b]All files in a folder and its subfolders[/b]";
                if (!sortTermsOk)
                {
                    reason += Environment.NewLine;
                    hint += Environment.NewLine;
                }
            }

            if (!searchTermsOk && !sortTermsOk)
            {
                hint += "[br 6]";
                dialog.Height += 60;
            }

            if (sortTermsOk)
            {
                dialog.Reason = reason;
                dialog.Hint = hint;
                return dialog.BuildAndShowDialog() == true;
            }

            if (!searchTermsOk)
            {
                reason += "2. ";
            }

            reason += "Your files should be sorted in ascending date order for this to make sense.";
            hint += $"Use the [i]Sort[/i] menu to sort either by:[br 2]" +
                    $"[li] [b]RelativePath[/b] then [b]DateTime[/b] (both in ascending order), or" +
                    $"[li] [b]DateTime only[/b]  (in ascending order)";

            dialog.Reason = reason;
            dialog.Hint = hint;
            return dialog.BuildAndShowDialog() == true;
        }

        public static bool RandomSelectionDoesntMakeSenseDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Doing a Random Selection your currently selected images doesn't make much sense.";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                // Height = 340,
                Problem = "Your current selection has [i]include all files in an episode[/i] turned on in the Custom Select dialog.[br]This means that a random selection could return:" +
                          "[li]images that fit your selection criteria" +
                          "[li]other images associated with matching episodes that don't fit your selection criteria",
                Solution = "Select:[li][e]Okay[/e] to continue with the random selection, or [li][e]Cancel[/e] to cancel the random selection.",
                Hint = "This is just a warning, as we just wanted to make sure that this is what you wanted to do."
            };
            return true == dialog.BuildAndShowDialog();
        }

        #endregion

        #region related to DateTime

        public static void DateTimeNewTimeShouldBeLaterThanEarlierTimeDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Your new time has to be later than the earliest time";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                // Height = 340,
                Problem = "Your new time has to be later than the earliest time   ",
                Reason = "Even the slowest clock gains some time.",
                Solution = "The date/time was unchanged from where you last left it.",
                Hint = "The image on the left shows the earliest time recorded for images in this filtered view  shown over the left image"
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region MessageBox: related to Arguments to start a particular template or to constrain to a particular relative path

        // Tell the user that Timelapse is currently restricted to the folder designated by a particulare relative path
        public static void ArgumentRelativePathDialog(Window owner, string folderName)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = $"Timelapse is currently restricted to the folder #DarkSlateGray[[e]{folderName}[/e]][br 12]";
            //string title = $"Timelapse is currently restricted to the folder folderName";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 350,
                What = $"{title}[br 4]This means that:[br 2]" +
                       $"[li] you will only be able to view and analyze files in that folder and its subfolders" +
                       $"[li] any reference by Timelapse to [b]All files[/b] means '[b]All files in the folder[/b] #DarkSlateGray[[e]{folderName}[/e]]'" +
                       $"[li] to avoid confusion, you will not be able to open a different image set in this session",
                Reason = $"Timelapse was started with the instruction to restrict itself to that folder. " +
                         $"This is usually done to narrow analysis to a particular subset of files of interest"
            };
            dialog.BuildAndShowDialog();
        }

        public static void ArgumentDataFileButNoTemplateDialog(Window owner, string ddbfile, string folder)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = "Timelapse cannot open your data [i].ddb[/i] file as the template ([i].tdb[/i]) file is missing";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                What = $"{title}[br 2]",
                Reason = $"You selected #DarkSlateGray[{ddbfile}] in the folder:" +
                         $"[li] #DarkSlateGray[{folder}]." +
                         $"[br]However, no accompanying template [i].tdb[/i] file was found in that folder. Templates are required, as they define the data fields you would fill in.",
                Solution = "[li] Use the [b]TemplateEditor[/b] to create a template in that folder, or" +
                           $"[li] copy an existing template [i].tdb[/i] file into that folder."
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region MessageBox: related to selecting Episodes in the custom select

        // There are two version of this warning dialog
        // - If the flag is true, the text informs that Timelapse could not find a data field in the expected episode format
        // - If the flag is false, the text informs that the currently selected data field is not in the expected format
        public static void CustomSelectEpisodeDataLabelProblem(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Timelapse cannot enable searches for Episode-related files";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                // Height = 425,
                // Width = 640,
                What = $"For Timelapse to expand the search to include episodes, you must have a data field populated with your files' [i]Episode[/i] data, " +
                       $"where the [i]Episode[/i] data is in the expected format.[br 18]" +
                       $"None of your data fields, at least for the current file, includes the expected [i]Episode[/i] data.",
                Reason = $"When you choose this option, Timelapse searches for episodes having at least one file matching your search criteria. " +
                         $"If so, all files contained in those episodes are then displayed.[br 18]" +
                         $"For this to work properly, one of your data fields must have been filled in using [br 2]" +
                         $"[li] [b]Edit | Populate a field with episode data[/b], where:" +
                         $"[li 2] the episode format includes the episode sequence number as its prefix, e.g. [i]25:1|3[/i]," +
                         $"[li 2] all currently selected files were populated with [i]Episode[/i] information at the same time.",
                Hint = $"See the [link:{Constant.ExternalLinks.TimelapseGuideReference}|Timelapse Reference Guide] about how this operation works, what is required, and what it is for."
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region MessageBox: opening messages when Timelapse is started

        /// <summary>
        /// Give the user various opening messages
        /// </summary>
        // ReSharper disable once UnusedMember.Global
        public static void OpeningMessage(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Opening Message ...";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 425,
                What = "This update ... [br 2]"
                             + $"[li] stuff"
                             + "[li] more stuff",
                Reason = "The reason is  [br 2]"
                            + "[ni] Point, " + Environment.NewLine
                            + "[ni] Another point",
                Hint = $"{dontShowMessageAgainInstructions}",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                }
            };
            bool? result = dialog.BuildAndShowDialog();
            if (result.HasValue && result.Value && dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressOpeningMessageDialog = dialog.DontShowAgain.IsChecked.Value;
            }
        }

        #endregion

        #region Opening in a viewonly state

        /// Give the user various opening mesages
        public static void OpeningMessageViewOnly(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "You are using the Timelapse 'View only' version ...";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                // Height = 360,
                What = $"You started the [i]view-only[/i] version of Timelapse.[br 18]" +
                       $"[li] You can open and view existing images, videos and any previously entered data." +
                       $"[li] You will not be able to edit or alter that data, or create a new image set." +
                       $"[li] Menu items that alter data are hidden from view, and data entry controls are disabled.",
                Reason = "This Timelapse version is handy if you only want to view an image set and its data, as it ensures that no accidental changes to the data will be made.",
                Hint = "If you want to edit data, then you should start the normal Timelapse program.",
            };
            dialog.BuildAndShowDialog();
        }

        public static void ViewOnlySoDatabaseCannotBeCreated(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "You are using the Timelapse 'View only' version. ";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                // Height = 340,
                What = $"Creating a new image set is not allowed when Timelapse is started as [i]view-only[/i].",
                Reason = $"You tried to open a template on an image set that has no data associated with it. " +
                         $"Timelapse normally looks for images in this folder, and creates a database holding data for each image. " +
                         $"In view-only mode, creating a new database is not permitted",
                Hint = "If you want to load these images for the first time, then you should start the normal Timelapse program.",

            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region MessageBox: ddb or tdb file opened with an older version of Timelapse than recorded in it

        public static bool? TimelapseFilesOpenedWithOlderVersionOfTimelapse(Window owner, string filePath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "You are opening your Timelapse files with an older Timelapse version";
            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;
            string fileType = string.Equals(Path.GetExtension(filePath).ToLower(), ".ddb", StringComparison.Ordinal) ? "database [i].ddb[/i]" : "template [i].tdb[/i]";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                Title = title,
                What = $"You are opening your Timelapse {fileType} with an older version of Timelapse.[br 18]"
                            + $"You previously saved this file with a later version of Timelapse. "
                            + "This is just a warning, as its rarely a problem.",
                Reason = "Using the newest Timelapse version can minimize incompatabilities (if any) that could occur due to changes in the way data is saved.",
                Solution = $"Click:[br 2]"
                           + "[li] [b]Ok[/b] to keep going. It will likely work."
                           + $"[li] [b]Cancel[/b] to abort. {downloadTimelapseInstructions}.",
                Hint = $"{dontShowMessageAgainInstructions}",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                },
            };
            bool? result = dialog.BuildAndShowDialog();
            if (dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressOpeningWithOlderTimelapseVersionDialog = dialog.DontShowAgain.IsChecked.Value;
            }

            Mouse.OverrideCursor = cursor;
            return result;
        }

        #endregion

        #region MessageBox: ddb file opened with an older version of Timelapse than recorded in it
        public static void DatabaseFileOpenedWithIncompatibleVersionOfTimelapse(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error("DatabaseFileOpenedWithIncompatibleVersionOfTimelapse: Database file is incompatible with this version of Timelapse.");
            const string title = "You are using an old incompatible version of Timelapse";
            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;
            // notify the user the template couldn't be loaded rather than silently doing nothing
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 350,
                // Width = 640,
                What = $"You are using an old incompatible version of the Timelapse program to open this image set.[br 18]" +
                       $"To open this image set, you must update Timelapse to the latest version.",
                Reason = $"This image set was previously opened by a later version of Timelapse, " +
                         $"which updated your files in a way that is no longer compatible with the version of Timelapse you are using.",
                Solution = $"{downloadTimelapseInstructions}. Then try again.",
                Hint = "Its always best to use the latest Timelapse version to minimize any incompatabilities."
            };
            dialog.BuildAndShowDialog();
            Mouse.OverrideCursor = cursor;
        }

        public static void DatabaseFileBeingMergedIsIncompatibleWithParent(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Warning("DatabaseFileBeingMergedIsIncompatibleWithParent: Merge candidate database is incompatible with the parent.");
            const string title = "You are trying to merge an old incompatible database.";
            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;
            // notify the user the template couldn't be loaded rather than silently doing nothing
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 425,
                // Width = 640,
                What = $"You are trying to merge an incompatible database into the parent database.[br 18]" +
                       $"To merge this database, you must open it within Timelapse, which will update it to the latest version.",
                Reason = $"The database you are trying to merge was created with an earlier version of Timelapse. " +
                         $"Its internals are not compatible with the latest database structure.",
                Solution = $"[ni] Use Timelapse to open the template and/or database located in the folder you are trying to merge." +
                           $"[ni] Timelapse will then update the database." +
                           $"[ni] Then try to merge again",
                Hint = "Its always best to use the latest Timelapse version to minimize any incompatabilities."
            };
            dialog.BuildAndShowDialog();
            Mouse.OverrideCursor = cursor;
        }

        #endregion

        #region DialogIsFileValid checks for valid database file and displays appropriate dialog if it isn't

        public static bool DialogIsFileValid(System.Windows.Window owner, string filePath)
        {
            switch (FilesFolders.QuickCheckDatabaseFile(filePath))
            {
                case DatabaseFileErrorsEnum.Ok:
                    return true;
                case DatabaseFileErrorsEnum.OkButOpenedWithAnOlderTimelapseVersion:
                    if (GlobalReferences.MainWindow.State.SuppressOpeningWithOlderTimelapseVersionDialog == false)
                    {
                        if (GlobalReferences.TimelapseState.AlreadyWarnedAboutOpenWithOlderVersionOfTimelapse == false)
                        {
                            GlobalReferences.TimelapseState.AlreadyWarnedAboutOpenWithOlderVersionOfTimelapse = true;
                            return true == Dialogs.TimelapseFilesOpenedWithOlderVersionOfTimelapse(owner, filePath);
                        }
                    }
                    return true;
                case DatabaseFileErrorsEnum.PreVersion2300:
                case DatabaseFileErrorsEnum.UTCOffsetTypeExistsInUpgradedVersion:
                    Mouse.OverrideCursor = null;
                    DialogUpgradeFiles.DialogUpgradeFilesAndFolders dialogUpdateFiles =
                        new(owner, Path.GetDirectoryName(filePath), VersionChecks.GetTimelapseCurrentVersionNumber().ToString());
                    dialogUpdateFiles.ShowDialog();
                    return false;
                case DatabaseFileErrorsEnum.IncompatibleVersion:
                    Mouse.OverrideCursor = null;
                    DatabaseFileOpenedWithIncompatibleVersionOfTimelapse(owner);
                    return false;
                case DatabaseFileErrorsEnum.PathTooLong:
                    Mouse.OverrideCursor = null;
                    TemplatePathTooLongDialog(owner, filePath);
                    return false;
                case DatabaseFileErrorsEnum.FileInRootDriveFolder:
                    Mouse.OverrideCursor = null;
                    TemplateInDisallowedFolder(owner, true, Path.GetDirectoryName(filePath));
                    return false;
                case DatabaseFileErrorsEnum.FileInSystemOrHiddenFolder:
                    Mouse.OverrideCursor = null;
                    TemplateInDisallowedFolder(owner, false, Path.GetDirectoryName(filePath));
                    return false;
                case DatabaseFileErrorsEnum.InvalidDatabase:
                    Mouse.OverrideCursor = null;
                    if (Path.GetExtension(filePath) == File.TemplateDatabaseFileExtension)
                    {
                        TemplateFileNotLoadedAsCorruptDialog(owner, filePath);
                    }
                    else
                    {
                        DatabaseFileNotLoadedAsCorruptDialog(owner, filePath, false);
                    }

                    return false;
                case DatabaseFileErrorsEnum.NotATimelapseFile:
                    Mouse.OverrideCursor = null;
                    FileNotATimelapseFile(owner, filePath);
                    return false;
                case DatabaseFileErrorsEnum.InUse:
                    Mouse.OverrideCursor = null;
                    DatabaseFileInUseDialog(owner, filePath, Path.GetExtension(filePath) == File.TemplateDatabaseFileExtension);
                    return false;
                case DatabaseFileErrorsEnum.Unreachable:
                    Mouse.OverrideCursor = null;
                    DatabaseFileUnreachableDialog(owner, filePath, Path.GetExtension(filePath) == File.TemplateDatabaseFileExtension);
                    return false;
                case DatabaseFileErrorsEnum.DoesNotExist:
                case DatabaseFileErrorsEnum.TemplateElementsDiffer:
                case DatabaseFileErrorsEnum.TemplateElementsSameButOrderDifferent:
                case DatabaseFileErrorsEnum.DetectionCategoriesIncompatible:
                case DatabaseFileErrorsEnum.ClassificationCategoriesIncompatible:
                default:
                    return true;
            }
        }

        #endregion

        #region Merging errors

        // Invalid file
        public static void MergeErrorDatabaseFileAppearsCorruptDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error("MergeErrorDatabaseFileAppearsCorruptDialog: Database .ddb file appears corrupt.");
            string title = $"Your database {File.FileDatabaseFileExtension} file  is likely corrupted.";
            // notify the user the database appears corrupt
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 385,
                Problem = $"The selected #DarkSlateGray[[e]{File.FileDatabaseFileExtension}[/e]] file does not contain a valid  database.",
                Reason = "Your  database file is likely corrupted, which means that Timelapse cannot use it.",
                Solution = $"If you could open this database file previously, a working backup may be available.[br 2]" +
                           $"[li] Check your [b]{File.BackupFolder}[/b] folder to see if there is a backup that works. {backupsLinkAndDirections}" +
                           $"[li] If a useful backup is not available, you may have to delete your database file and then recreate it.",
                Hint = $"If you are stuck, {emailSaulForHelp}. He will check those files to see if they can be repaired."
            };
            dialog.BuildAndShowDialog();
        }

        // DDb file exists
        public static bool? MergeWarningCreateEmptyDdbFileExists(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = "Do you really want to create an empty database in this folder?";
            // notify the user the database appears corrupt
            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                Icon = DialogIconType.Question,
                DialogTitle = title,
                // Height = 395,
                Problem = $"A database [i]{File.FileDatabaseFileExtension}[/i] file already exists in that folder.",
                Reason = $"While you can have multiple databases in a folder, it can lead to confusion as to which one to use and which one has the most up to date data.",
                Solution = $"You can continue to create the empty database. However, you may want to [br 2]" +
                           $"[li] reconsider, revisit and/or clean up that folder before doing so, or" +
                           $"[li] create a folder above this one, and use that as the root folder instead.",
                Hint = $"[li] This is just a warning. Having multiple databases in a folder works, but goes against best practices." +
                       $"[li] {mergingFilesInstructions}."
            };
            return dialog.BuildAndShowDialog();
        }

        // DDb file exists
        public static bool? MergeWarningCheckOutDdbFileExists(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = "Do you really want to check out a database into this folder?";
            // notify the user the database appears corrupt
            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                Icon = DialogIconType.Question,
                DialogTitle = title,
                // Height = 375,
                Problem = $"A database [i]{File.FileDatabaseFileExtension}[/i] file already exists in that folder.",
                Reason = $"While you can have multiple databases in a folder, it can lead to confusion as to which one to use and which one has the most up to date data.",
                Solution = $"You can continue to check out a database. However, you may want to [br 2]" +
                           $"[li] reconsider, revisit and/or clean up that folder before doing so.",
                Hint = $"[li] This is just a warning, as having multiple databases in a folder goes against best practices." +
                       $"[li] {mergingFilesInstructions}."
            };
            return dialog.BuildAndShowDialog();
        }

        // Old .ddb version
        public static void MergeErrorDatabaseFileNeedsToBeUpdatedDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Warning("MergeErrorDatabaseFileNeedsToBeUpdatedDialog: Database file needs to be updated before it can be merged.");
            string title = $"Your selected database {File.FileDatabaseFileExtension} needs to be updated.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                // Height = 405,
                Problem = $"Your database [i]{File.FileDatabaseFileExtension}[/i] needs to be updated.",
                Reason = $"Your  database file was created with an old version of Timelapse and cannot be opened with the current Timelapse version",
                Solution = $"Upgrade this (and other) files as follows.[br 2]" +
                           $"[ni] Select [b]File|Upgrade Timelapse files to the latest version[/b] from the Timelapse menu." +
                           $"[ni] Follow the instructions in that dialog to select and upgrade one or more files.",
                Hint = $"Opening an upgraded file with an old version of Timelapse can cause Timelapseto crash, " +
                       $"which may corrupt your database [i]{File.FileDatabaseFileExtension}[/i] file.[br 18]" +
                       $"If that happens, try upgrading it again in the latest version of Timelapse."
            };
            dialog.BuildAndShowDialog();
        }

        // File in a non-permitted place
        public static void TemplateInDisallowedFolder(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Your selected file is in a problematic location";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 415,
                Problem = $"Your file cannot be located in:[br 2]" +
                          $"[li] system folders" +
                          $"[li] hidden folders" +
                          $"[li] top-level root drives (e.g., C:, D:, etc)",
                Reason = $"Timelapse expects your file to be in a normal folder for various reasons.[br 2]" +
                         $"[li] System and hidden folders should not contain user files." +
                         $"[li] If in a root drive, Timelapse search facilities would search everything would could take ages.",
                Solution = $"[li] Move your files to a new or different folder." +
                           $"[li] If that folder should be a normal folder, change its attributes via the Windows File Explorer by selecting [i]Properties[/i] from that folder's context menu, and reviewing the [i]Attributes[/i] settings on the [i]General[/i] tab"
            };
            dialog.BuildAndShowDialog();
        }

        // File path is too long
        public static void MergeErrorFilePathTooLongDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Your file's path name is too long";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 385,
                Problem = "Your file's path name is too long.",
                Reason = $"Windows cannot perform file operations if the folder path combined with the file name is more than {File.MaxPathLength} characters.",
                Solution = $"[li] Shorten the path name by moving your image folder higher up the folder hierarchy, or" +
                           $"[li] Use shorter folder or file names.[br 6]" +
                           $"If you do move or rename them and Timelapse cannot find those folders or files, use the [b]Edit|Try to find...[/b] functions to locate them.",
                Hint = $"Files created in your [b]{File.BackupFolder}[/b] folder must also be less than {File.MaxPathLength} characters."
            };
            dialog.BuildAndShowDialog();
        }

        // Incompatible Template
        public static void MergeErrorTemplateFilesNotCompatableDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error("MergeErrorTemplateFilesNotCompatableDialog: Templates are incompatible, merge aborted.");
            const string title = "Incompatible templates ";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 475,
                // Width = 640,
                Problem = $"Timelapse could not merge this database back into the parent database because their templates differ.",
                Reason = "The data field definitions used to enter image-level data differ.",
                Solution = $"Try the following steps.[br 2]" +
                           $"[ni] Update the selected database's template [i]{File.TemplateDatabaseFileExtension}[/i] file to match the destination database's template." +
                           $"[ni] If you are using folder levels, the child template should not include the extraneous folder levels. " +
                           $"If it does, this can be difficult to repair." +
                           $"[ni] Reopen the selected database in Timelapse to complete the update." +
                           $"[ni] Try to merge the file again.",
                Hint = $"[li] The best way to create compatable child template [i]{File.TemplateDatabaseFileExtension}[/i] and data [i]{File.FileDatabaseFileExtension}[/i] " +
                       $"files is by checking out the child via the [b]File|Merge[/b] option." +
                       $"[li] Then use that template to either load the checked out data file, or to create a new data file." +
                       $"[li] {mergingFilesInstructions}"
            };
            dialog.BuildAndShowDialog();
        }

        public static void MergeErrorTemplateFilesLevelsNotCompatableDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Incompatible templates ";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                Problem = $"Timelapse could not merge this database back into the parent database because their templates differ.",
                Reason = "The folder level definitions differ.",
                Solution = $"Compare the folder levels between the templates used by the parent and child. " +
                           $"Their folder levels should be the same, and each level should include the same controls.",
                Hint = $"[li] The best way to create compatable child template [i]{File.TemplateDatabaseFileExtension}[/i] and data [i]{File.FileDatabaseFileExtension}[/i] " +
                       $"files is by checking out the child via the [b]File|Merge[/b] option." +
                       $"[li] Then use that template to either load the checked out data file, or to create a new data file." +
                       $"[li] {mergingFilesInstructions}"
            };
            dialog.BuildAndShowDialog();
        }

        // File does not exist
        public static void MergeErrorFileDoesNotExist(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Cannot merge the databases";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 320,
                Problem = "The selected file no longer exists so it can't be merged",
                Reason = $"Timelapse could not determine why the selected file no longer exists. " +
                         $"Was it was deleted, moved or renamed before completing the merge operation?",
                Solution = $"[li] Try relocating the file and moving it into the correct folder, or" +
                           $"[li] Run the merge operation again to see what files are available for merging." +
                           $"[li] {mergingFilesInstructions}"
            };
            dialog.BuildAndShowDialog();
        }

        // Recognizer categories differ
        public static void MergeErrorRecognitionCategoriesIncompatible(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "The recognition categories between your files are incompatible";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 380,
                Problem = $"The detection and/or classification categories used for image recognition are incompatible " +
                          $"between the selected files and the destination file.",
                Reason = "As Timelapse was unable to combine the categories, it stopped the merge as otherwise recognitions would be inconsistent in the merged files.",
                Solution = $"Possible solutions include:[br 2]" +
                           $"[li] Revisit how the imported recognition [i].json[/i] file was created." +
                           $"[li] Redo image recognition for those files, being careful to use the same recognizer and (optional) classification model."
            };
            dialog.BuildAndShowDialog();
        }

        // Recognizer categories differ
        public static void MergeSkippedDueToMalformedSQLiteQuery(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error("MergeSkippedDueToMalformedSQLiteQuery: Merge skipped due to malformed SQLite query.");
            const string title = "Merge skipped...";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 380,
                Problem = $"An error occured while trying to merge, so merging was skipped.",
                Reason = "Timelapse merges databases by composing SQLite database queries. However, something went wrong internally.[br]The likely cause is a malformed SQLite query.",
                Solution = emailSaulForHelp
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region Moving and Creating folder errors (used by the RelativePathEditor)

        public static void RenameRelativePathError(Window owner, MoveFolderResultEnum result, string sourceFolderPath, string destinationFolderPath, bool isMove = false)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"RenameRelativePathError (rename): result={result}, source='{sourceFolderPath}', destination='{destinationFolderPath}'.");
            string verb = isMove ? "move" : "rename";
            string title = $"Could not {verb} the folder {sourceFolderPath}";

            string reason;
            switch (result)
            {
                case MoveFolderResultEnum.Success:
                    // This should not have been passed in
                    return;
                case MoveFolderResultEnum.FailAsSourceFolderDoesNotExist:
                    reason = $"The source folder [i]{sourceFolderPath}[/i] does not exist. Because of that, Timelapse could not {verb} the actual folder.";
                    break;
                case MoveFolderResultEnum.FailAsDestinationFolderExists:
                    reason = $"The destination folder [i]{destinationFolderPath}[/i] already exists as a Windows subfolder. " +
                             $"Windows does not allow a folder to be {verb}d if a folder with the desired name already exists.";
                    break;
                case MoveFolderResultEnum.FailAsDatabaseCouldNotBeUpdated:
                    reason = isMove
                        ? "Timelapse couldn't update its data file to match the new location, so the folder was put back where it was."
                        : "Timelapse couldn't update its data file to match the new name, so the folder was left with its original name.";
                    break;
                case MoveFolderResultEnum.FailDueToSystemMoveException:
                default:
                    reason = $"Windows tried to {verb} your folder, but for some reason couldn't do it. " +
                             "A file in it may be open in another program (e.g., an image viewer or File Explorer).";
                    break;
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 275,
                What = $"Timelapse could not {verb} [i]{sourceFolderPath}[/i] to [i]{destinationFolderPath}[/i]",
                Reason = reason
            };
            dialog.BuildAndShowDialog();
        }

        public static void RenameRelativePathError(Window owner, CreateSubfolderResultEnum result, string sourceFolderPath, string destinationName)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error($"RenameRelativePathError (create subfolder): result={result}, source='{sourceFolderPath}', destination='{destinationName}'.");
            string title = $"Could not create the folder {destinationName}";

            string reason;
            switch (result)
            {
                case CreateSubfolderResultEnum.Success:
                    // This should not have been passed in
                    return;
                case CreateSubfolderResultEnum.FailAsSourceFolderDoesNotExist:
                    reason = $"The folder [i]{sourceFolderPath}[/i]' does not exist as a Windows folder. " +
                             $"Because of that, Timelapse could not create the subfolder [i]{destinationName}[/i] within it.";
                    break;
                case CreateSubfolderResultEnum.FailAsDestinationFolderExists:
                    reason = $"The destination subfolder [i]{destinationName}[/i] already exists as a Windows subfolder in [i]{sourceFolderPath}[/i]. " +
                             $"Because of that, Timelapse did not have to create the subfolder.";
                    break;
                case CreateSubfolderResultEnum.FailDueToSystemCreateException:
                default:
                    reason = $"Windows tried to create the subfolder [i]{destinationName}[/i] in [i]{sourceFolderPath}[/i], but for some reason couldn't do it.";
                    break;
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 275,
                What = $"Timelapse could not create the folder [i]{destinationName}[/i] in [i]{sourceFolderPath}[/i]",
                Reason = reason
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region Invalid data field input
        public static void InvalidDataFieldInput(Window owner, string dataFieldType, string invalidContent)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string expectedInput = string.Empty;
            string example = string.Empty;
            string expectedType = string.Empty;
            string title = "Your entered data is not ";
            switch (dataFieldType)
            {
                case Control.AlphaNumeric:
                    expectedInput = "alphanumeric text";
                    example = $"[li] allowed characters: (A-Z, a-z, 0-9, _, -)" +
                              $"[li]  e.g., Station_1";
                    expectedType = "alphanumeric";
                    title += "alphanumeric text";
                    break;
                case Control.AlphaNumeric + "Glob":
                    expectedInput = "alphanumeric text plus glob characters";
                    example = $"[li] allowed characters: (A-Z, a-z, 0-9, _, -,?, *)" +
                              $"[li] e.g., Station* to find text with the prefix Station";
                    expectedType = "alphanumeric with glob characters";
                    title += "alphanumeric text plus glob chacters";
                    break;
                case Control.IntegerAny:
                    expectedInput = "an integer";
                    expectedType = "integer";
                    example = $"[li] e.g., -5";
                    title += "a valid integer";
                    break;
                case Control.Counter:
                    expectedInput = "a positive integer";
                    expectedType = "counter";
                    example = $"[li] e.g., 5";
                    title += "a valid positive integer";
                    break;
                case Control.IntegerPositive:
                    expectedInput = "a positive integer";
                    expectedType = "positive integer";
                    example = $"[li] e.g., 5";
                    title += "a valid positive integer";
                    break;
                case Control.FixedChoice:
                    expectedInput = "an item in this control's fixed choice menu, or blank";
                    expectedType = "an item in this control's fixed choice menu, or blank";
                    example = $"[li] e.g., c if your menu list contained a,b,c ";
                    title += "a valid choice menu item";
                    break;
                case Control.MultiChoice:
                    expectedInput = "a comma-separated list of items, each in your list menu";
                    expectedType = "comma-separated list";
                    example = $"[li] e.g., a,c if your multichoice list contained a,b,c ";
                    title += "a valid list of choice menu items";
                    break;
                case Control.DecimalAny:
                    expectedInput = "a decimal number";
                    example = $"[li]  e.g., -3.45";
                    expectedType = "decimal";
                    title += "a valid decimal number";
                    break;
                case Control.DecimalPositive:
                    expectedInput = "a positive decimal number";
                    example = $"[li] e.g., 3.45";
                    expectedType = "positive decimal";
                    title += "a valid positive decimal number";
                    break;
                case Control.DateTime_:
                    expectedInput = "in date/time format";
                    example = $"[li] format is yyyy-mm-dd hh:mm:ss" +
                              $"[li] e.g., 2024-12-24 13:05:00 for Dec. 24, 2024, 1:05 pm";
                    expectedType = "date/time";
                    title += "in date/time format";
                    break;
                case Control.Date_:
                    expectedInput = "in date format";
                    example = $"[li] format is yyyy-mm-dd" +
                              $"[li] e.g., 2024-12-24 ";
                    expectedType = "date";
                    title += "in date format";
                    break;
                case Control.Time_:
                    expectedInput = "in time format ";
                    example = $"[li] format is hh:mm:ss" +
                              $"[li] e.g., 13:05:00 for 1:05 pm";
                    expectedType = "time";
                    title += "in time format";
                    break;
                case Control.Flag:
                    expectedInput = "a true or false value";
                    title += "a valid true or false value";
                    break;
            }

            string what = invalidContent.Length < 30

                ? $"Your entered data is: [e]{invalidContent}[/e].[br 18]" +
                  $"This does not match what a [b]{expectedType}[/b] data field expects."
                : "Your entered data does not match what this data field expects.";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 395,
                What = what,
                Reason = $"The contents of this data field must be [b]{expectedInput}[/b][br 2]{example}",
                Result = "Your data field's contents may be reset.",
                Hint = "Check your data field's contents, then enter text that matches what the data field expects."
            };
            dialog.BuildAndShowDialog();
        }

        #endregion

        #region FormattedDialog FolderEditor: moving folders and folder levels

        // A coloured warning sign put before anything in a message that could cause problems, e.g., deleting data.
        // Goldenrod is a dark yellow: plain yellow is hard to see on the dialog's white background.
        public const string AlertSign = "#Goldenrod[⚠] ";

        // The folder editor's confirmation dialogs are wider than the usual 600 (max 640), so folder paths and bullets wrap less
        private static void SetFolderEditorDialogWidth(FormattedDialog dialog)
        {
            dialog.MaxWidth = 760;
            dialog.Width = 760;
        }

        // Folder editor | confirm a change, and maybe ask whether to keep or discard some folder data: dragging a folder onto another one, or deleting
        // a folder that has folder data.
        // What asks about the move (and any question); Problem lists what could cause problems; Reason says why it won't fit the folder levels;
        // Solution explains each button; Details (with a Hint pointing to it) lists folders when there are too many to name.
        // Without a question (keepLabel null), the buttons are OK and Cancel.
        // With one, they are keepLabel, deleteLabel and Cancel, with keeping the data (which loses nothing) as the default.
        // Returns false if cancelled; keepChosen says which of the two was chosen.
        // problem: the alert list, shown in the Problem section so it comes before the Reason and Solution
        // (FormattedDialog's sections are in the order What, Problem, Reason, Solution, Result, Hint)
        public static bool FolderEditorConfirmDialog(Window owner, string title, string what, string problem, string reason, string solution, string details, string keepLabel, string deleteLabel, out bool keepChosen)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            keepChosen = false;
            bool hasDetails = false == string.IsNullOrWhiteSpace(details);
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                What = what ?? string.Empty,
                Problem = problem ?? string.Empty,
                Reason = reason ?? string.Empty,
                Solution = solution ?? string.Empty,
                Hint = hasDetails ? "Expand the Details section below to see all the folders." : string.Empty,
                Details = hasDetails ? details : string.Empty,
                DetailsHeading = "Click to show which folders",
            };
            SetFolderEditorDialogWidth(dialog);
            bool keepClicked = false;
            if (keepLabel != null)
            {
                dialog.OkButton.Content = deleteLabel;
                dialog.OkButton.Width = double.NaN;
                dialog.OkButton.Padding = new Thickness(10, 0, 10, 0);
                dialog.OkButton.IsDefault = false;
                dialog.ExtraButton.Content = keepLabel;
                dialog.ExtraButton.Width = double.NaN;
                dialog.ExtraButton.Padding = new Thickness(10, 0, 10, 0);
                dialog.ExtraButton.Margin = new Thickness(5, 0, 5, 0);
                dialog.ExtraButton.Visibility = Visibility.Visible;
                dialog.ExtraButton.IsDefault = true;
                dialog.ExtraButton.Click += (_, _) =>
                {
                    keepClicked = true;
                    dialog.DialogResult = true;
                };
            }
            if (true != dialog.BuildAndShowDialog())
            {
                return false;
            }
            keepChosen = keepClicked;
            return true;
        }

        // Folder editor: information with an OK button (e.g., what Repair did), with the folders in Details when there are too many to name
        public static void FolderEditorInformation(Window owner, string title, string what, string details)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            bool hasDetails = false == string.IsNullOrWhiteSpace(details);
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Information,
                What = what ?? string.Empty,
                Hint = hasDetails ? "Expand the Details section below to see all the folders." : string.Empty,
                Details = hasDetails ? details : string.Empty,
                DetailsHeading = "Click to show which folders",
            };
            SetFolderEditorDialogWidth(dialog);
            dialog.BuildAndShowDialog();
        }

        // Folder editor | Undo: confirm undoing the latest change. description: e.g., "move Deployment3a into Station1"; note: an extra line, or null
        public static bool FolderEditorUndoDialog(Window owner, string description, string note)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Undo",
                Icon = DialogIconType.Question,
                What = $"Undo your last change: [b]{description}[/b]?" + (string.IsNullOrEmpty(note) ? string.Empty : $"[li]{note}"),
                Solution = "[b]OK[/b] undoes it; [b]Cancel[/b] keeps it.",
            };
            SetFolderEditorDialogWidth(dialog);
            return true == dialog.BuildAndShowDialog();
        }

        // Folder editor | New folder (from the context menu), when the new folder would be below the lowest folder level.
        // parentFolderName: the folder's name (not its path), or "the root folder"; levelNames: e.g., "Project › Station › Deployment"
        public static bool? FolderEditorNewEmptyFolderBeyondLevelsWarning(Window owner, string parentFolderName, string lowestLevelName, string levelNames)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = $"Creating a new folder in {parentFolderName}",
                Icon = DialogIconType.Warning,
                What = $"Create a new folder in [i]{parentFolderName}[/i]?",
                Problem = $"{AlertSign}If you continue:" +
                          $"[li]It won't fit your folder levels: the new folder would be below the {lowestLevelName} level." +
                          "[li]It can't have folder data of its own.",
                Reason = $"It won't fit because your folder levels are {levelNames}, and files belong only in {lowestLevelName} folders.",
                Solution = "[b]OK[/b] creates the folder anyway; [b]Cancel[/b] doesn't create it.",
            };
            SetFolderEditorDialogWidth(dialog);
            return dialog.BuildAndShowDialog();
        }

        // Folder editor | Create a new folder and move this folder's image/video files into it, when the new folder would be below the lowest level.
        // sourceFolderName: the folder's name (not its path), or "the root folder"; levelNames: e.g., "Project › Station › Deployment"
        public static bool? FolderEditorNewFolderBeyondLevelsWarning(Window owner, string sourceFolderName, int fileCount, string lowestLevelName, string levelNames)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string files = fileCount == 1 ? "1 image or video file" : $"{fileCount} image and video files";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = $"Moving {sourceFolderName}'s files into a new folder",
                Icon = DialogIconType.Warning,
                What = $"Create a new folder in [i]{sourceFolderName}[/i], and move its {files} into it?",
                Problem = $"{AlertSign}If you continue:" +
                          $"[li]It won't fit your folder levels: the new folder, with the files, would be below the {lowestLevelName} level." +
                          "[li]The files keep showing the folder data they show now. The new folder can't have folder data of its own.",
                Reason = $"It won't fit because your folder levels are {levelNames}, and files belong only in {lowestLevelName} folders.",
                Solution = "[b]OK[/b] creates the folder and moves the files anyway; [b]Cancel[/b] leaves things as they are.",
            };
            SetFolderEditorDialogWidth(dialog);
            return dialog.BuildAndShowDialog();
        }

        #endregion

        #region MessageBox: MenuRecognition - ImportRecognizer File Feeldback
        public static void MenuFileRecognizersDataCouldNotBeReadDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            AppLog.Error("MenuFileRecognizersDataCouldNotBeReadDialog: Recognition data could not be read.");
            const string title = "Recognition data not imported.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Problem = $"No recognition information was imported. There were problems reading the recognition data.",
                Reason = $"Possible causes are:[br 2]" +
                $"[li] the file could not be opened, or" +
                $"[li] the recognition data in the file is somehow corrupted",
                Solution = "You may have to re-create the recognition [i].json[/i] file.",
                Result = "Recognition information was not imported, and nothing was changed.",
                Icon = DialogIconType.Error
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// No matching folders in the DB and the recognizer file
        /// </summary>
        public static void MenuFileRecognitionDataNotImportedDialog(Window owner, string details)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Recognition data not imported.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                // Height = 530,
                // Width = 640,
                Problem = $"No recognition information was imported.[br 18]" +
                          $"The image file paths in the recognition file and the Timelapse database are all completely different. " +
                          $"Thus no recognition information could be assigned to your images.",
                Reason = $"When the recognizer originally processed a folder (and its subfolders) containing your images, " +
                         $"it recorded each image's location relative to that folder. " +
                         $"If the subfolder structure differs from that found in the Timelapse root folder, then the paths won't match.[br 18]" +
                         $"For example, if the recognizer was run on [i]AllFolders/Camera1/[/i] but your template and database is in [i]Camera1/[/i]," +
                         $"the folder paths won't match, since [i]AllFolders/Camera1/[/i] \u2260 [i]Camera1/[/i].",
                Solution = $"[ni] Easiest: Rerun the recognizer on the proper folder. " +
                           $"See the [link:{Constant.ExternalLinks.TimelapseGuideImageRecognition}|Timelapse Recognition Guide] to better understand what happens." +
                           $"[ni] You may be able to repair the paths in the recognition file using this program: [link:https://lila.science/cameratraps-detectormismatch|MegaDetector Output Manager App] available from Lila Science.",
                Result = "Recognition information was not imported, and nothing was changed.",
                Details = details
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        ///  Some folders missing - show which folder paths in the DB are not in the recognizer file
        /// </summary>
        public static void MenuFileRecognitionDataImportedOnlyForSomeFoldersDialog(Window owner, string jsonFilePath, string details)
        {
            // Some folders missing - show which folder paths in the DB are not in the detector
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = "Recognition data imported";
            bool isRootFolder = string.IsNullOrWhiteSpace(jsonFilePath);
            string what = isRootFolder
                ? "Recognition data imported for images located in your image set."
                : $"Recognition data imported for images located in a particular sub-folder:[br 2]" +
                  $"[li] [i]{jsonFilePath}[/i]";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                What = what,
                // Height = 395,
                Hint = $"[ni] When you run the recognizer on a folder or sub-folder, recognitions are constrained " +
                       $"to images located within the selected folder and its sub-folders." +
                       $"[ni] If you choose [b]Select|Custom Selection[/b], you can:" +
                       $"[li 2] select images matching particular recognitions," +
                       $"[li 2] click [i]Show all files with no recognition data[/i] to list images missing recognition data.",
                Details = $"This list indicates which sub-folders had recognitions.[br 2]{details}"
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Recognitions: successfully imported message
        /// </summary>
        public static void MenuFileRecognitionsSuccessfulyImportedDialog(Window owner, string details, string summaryReport)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Recognitions imported.";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                Result = "Recognition data imported for your image set.",
                Hint = $"If you choose [b]Select|Custom Selection[/b], you can now:[br 2]" +
                           $"[li] select images matching particular detections and classifications at various confidence levels," +
                            "[li] find images that have not been processed by the recognizer by clicking [b]show all files with no recognition data[/b].",
                Details = details
            };
            // The Extra button is normally hidden. We reveal it and use it to invoke a dialog box to show the summary report (extracted from the recognizer file), if present
            if (false == string.IsNullOrWhiteSpace(summaryReport))
            {
                dialog.ExtraButton.Visibility = Visibility.Visible;
                dialog.ExtraButton.Content = "Show the recognizer's summary report";
                dialog.ExtraButton.Tag = summaryReport;
                dialog.ExtraButton.Click += ExtraButton_Click;
            }
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }
        /// <summary>
        /// Recognitions: warning that the recognition file may have duplicate category labels
        /// </summary>
        public static bool? MenuFileRecognitionsContainDuplicateCategoriesDialog(Window owner, List<(string Value, int Count)> detectionCategoryDuplicates, List<(string Value, int Count)> classificationCategoryDuplicates)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            bool detectionDuplicates = detectionCategoryDuplicates is { Count: > 0 };
            bool classificationDuplicates = classificationCategoryDuplicates is { Count: > 0 };
            string duplicateType = (detectionDuplicates, classificationDuplicates) switch
            {
                (true, true)   => "detection and classification categories",
                (true, false)  => "detection categories",
                (false, true)  => "classification categories",
                _ => string.Empty
             };

            string details = string.Empty;
            if (detectionDuplicates)
            {
                details += "[li]Detecton category duplicates:";
                foreach (var (Value, Count) in detectionCategoryDuplicates)
                {
                    details += $"[li 2]{Value} appears {Count} times";
                }
            }
            if (classificationDuplicates)
            {
                details += "[li]Classification category duplicates:";
                foreach (var (Value, Count) in classificationCategoryDuplicates)
                {
                    details += $"[li 2]{Value} appears {Count} times";
                }
            }

            string title = $"Collapse duplicate {duplicateType}?";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                Problem = $"This recognition file contains duplicate {duplicateType}, which should be collapsed.",

                Reason = $"Your recognizer generates {duplicateType}, which it uses to identify paricular recognitions. " +
                         $"However, some of these {duplicateType} have the same (duplicated) name." +
                         $"[br 6]This is problematic, as Timelapse expects all {duplicateType} to have unique names, as otherwise it cannot distinguish between them." +
                         $"[br 6]You can view the duplicate {duplicateType} by expanding the Details section)",
                Solution = "Select:" +
                           $"[li] [b]Okay[/b] to fix this, where the {duplicateType} are collapsed and merged into a single category." +
                           $"[li] [b]Cancel[/b] to cancel importing the recognition file. You (or your recognition person) can then re-examine how your recognizer is labelling its categories.",
                Hint = $"Consider this made up example. Your recognizer classifies both [i]grizzly bears[/i] and [i]black bears[/i], and treats them as distinct classifications. " +
                       $"However, the recognizer was told to just label them both as [i]bear[/i]. This is not handled by Timelapse, as it would cause two seemingly identical [i]bear[/i] categories to appear in its dialogs, when they are both actually different. " +
                       $"Collapsing them would correct this, as it would merge both [i]grizzly[/i] and [i]black bear[/i] classifications into a single distinct [i]bear[/i] category.",
                Details = details,
            };
            return dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Recognitions: warning that the recognition file may have been created by running AddaxAI externally
        /// </summary>
        public static bool? MenuFileRecognitionsLikelyFromExternallyRunAddaxAIDialog(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Was this recognition file created by invoking [i]AddaxAI[/i] within Timelapse?";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                Problem = $"This recognition file is only partially compatible with Timelapse",
                Reason = $"Depending on how it is invoked, [i]AddaxAI[/i] creates different versions of its recognition file. " +
                         $"[br 6][ni][b]Compatible file[/b]: [i]AddaxAI[/i] is invoked within Timelapse via the " +
                         $"[li 2][e]Recognitions|Addax Image Recognizer|Run AddaxAI Image Recognizer[/e] menu. " +
                         $"[br 6][ni][b]Problematic file[/b]: [i]AddaxAI[/i] was invoked directly outside of Timelapse. " +
                         $"[li 2]While Timelapse can import that, there are differences that can mess up your recognitions. ",
                Solution = $"Select:" +
                           $"[li] [b]Ok[/b] to import the recognition file anyways (see Hint for possible issues)," +
                           $"[li] [b]Cancel[/b] to abort. You can then re-run [i]AddaxAI[/i] via the Timelapse menu:" +
                           $"[li 2] [e]Recognitions|Addax Image Recognizer|Run AddaxAI Image Recognizer[/e].",
                Hint = $"Some or all of these issues may arise if you import a problematic file:" +
                       $"[li] Classification categories are likely duplicated on the detection categories." +
                       $"[li] Folder paths in the recognition file may not match your image set's folder structure." +
                       $"[li] Recognition categories may differ from those previously used in your image set."
            };
            return dialog.BuildAndShowDialog();
        }
        // Event handler: invoke a dialog box to show the summary report (held as a string in the tag), if present
        private static void ExtraButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button extraButton == false) return;
            if (extraButton.Tag is String contentString == false) return;
            if (string.IsNullOrWhiteSpace(contentString)) return;
            Window window = new()
            {
                Title = "Recognizer's summary report",
                ShowInTaskbar = false,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner,
                // Width = 400,
                // Height = 500,
                FontFamily = new("Segoe UI"),
                Owner = extraButton.FindParentOfType<Window>()
            };

            Dialogs.TryPositionAndFitDialogIntoWindow(window);
            Grid grid = new();
            grid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new() { Height = new(60) });

            Button button = new()
            {
                Content = "Okay",
                Margin = new(10)
            };
            button.Click += (_, _) =>
            {
                window.Close();
            };
            Grid.SetRow(button, 1);

            WebBrowser wb = new()
            {
                Width = Double.NaN,
                Height = Double.NaN,
            };

            wb.NavigateToString(contentString);
            Grid.SetRow(wb, 0);
            window.Content = grid;
            grid.Children.Add(wb);
            grid.Children.Add(button);

            window.ShowDialog();
        }

        /// <summary>
        /// Recognitions: failed import message
        /// </summary>
        public static void MenuFileRecognitionsFailedImportedDialog(Window owner, RecognizerImportResultEnum importError)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Could not import the recognition data";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 255,
                Reason = (RecognizerImportResultEnum.JsonFileCouldNotBeRead == importError)
                    ? "The Json recognition file could not be read."
                    : "There were problems trying to import the recognition data. We are not sure why this happened.",
                Result = "Recognition data was not imported"
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Warn the user that there no existing files match the recognition data
        /// </summary>
        /// <returns>The selected path, otherwise null </returns>
        public static bool RecognizerNoMatchToExistingFiles(Window owner, string samplePath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Your recognition image file paths don't match your actual files";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Question,
                DialogTitle = title,
                // Height = 465,
                // Width = 640,
                What = $"Do you know that your recognition image file paths don't match your existing files? This could be a problem unless its intentional.",
                Reason = $"There are two likely reasons for this mismatch.[br 2]" +
                         $"[ni] This is an unintentional error, possibly due to the location of your recognizer file. You should correct this." +
                         $"[ni] This is not an error, as you intentionally located your images elsewhere and will resolve this later.",
                Solution = $"Depending on the reason, you may want to:[br 2]" +
                           $"[li] [b]Cancel[/b] to stop importing so you can check to see what is going on (see hint below)." +
                           $"[li] [b]Okay[/b] to import the recognitions anyways (if you know how to resolve this)",
                Hint = string.IsNullOrWhiteSpace(samplePath)
                    ? $"The problem is that the recognition file contains no files! You probably want to Cancel."
                    : $"An example file path found in the recognition file is:[br 2]" +
                      $"[li] #DarkSlateGray[[e]{samplePath}[/e]] " +
                      $"[li] Examine that path to see if this file path matches an actual image file's location."
            };
            return true == dialog.BuildAndShowDialog();
        }

        #endregion

        #region MessageBox: Shortcut management
        // Using shortcut
        // The recognitions in the database were repaired, as they came from a file that numbers its detection categories from 0
        public static void DetectionCategoriesRepairedDialog(Window owner, string report)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = "Your recognition detection categories were corrected",
                What = report.Replace(Environment.NewLine, "[li] "),
                Result = "[li] Detections that were hidden among the empty images can now be found again in their detection category."
                         + "[li] A copy of your data file from before the correction was saved in your [i]Backup[/i] folder.",
                Reason = "Timelapse reserves detection category 0 for Empty (no detections). "
                         + "Some recognizers number their detection categories from 0 (e.g., 0 = animal), which Timelapse used to misread.",
            };
            dialog.BuildAndShowDialog();
            Mouse.OverrideCursor = cursor;
        }

        public static void ShortcutDetectedDialog(Window owner, string path)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            string title = "A shortcut to a folder containing your images was detected.";
            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 445,
                // Width = 640,
                What = $"Timelapse detected and will use a shortcut in your root folder. That shortcut indicates that your images are located there: [br 2]" +
                           $"[li] #DarkSlateGray[[e]{path}[/e]]",
                Result = $"[li] Timelapse will search for images in the shortcut's destination folder."
                         + "[li] Your Timelapse [i].tdb[/i], [i].ddb[/i] and [i]Backup[/i] files will still be stored in the root folder you selected.",
                Reason = $"By including this shortcut in your root folder, you can locate your images outside of the root folder instead of within it, e.g.,[br 2]"
                             + $"[li] elsewhere on the local disk,"
                             + $"[li] on a network drive, or"
                             + $"[li in the cloud.",

                Hint = "If you actually wanted Timelapse to use images located in your root folder, remove the shortcut. [br 18]"
                + $"{dontShowMessageAgainInstructions}",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                },
            };
            dialog.BuildAndShowDialog();
            if (dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressShortcutDetectedPrompt = dialog.DontShowAgain.IsChecked.Value;
            }
            Mouse.OverrideCursor = cursor;
        }

        public static void ShortcutMultipleShortcutsDetectedDialog(Window owner, List<string> paths)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));

            Cursor cursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;

            string title = "Multiple shortcuts to folders where detected.";
            string pathList = string.Empty;

            foreach (string path in paths)
            {
                pathList += $" • {path}";
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                // Height = 525,
                // Width = 650,
                Problem = $"Timelapse detected multiple shortcuts in your root folder (see [b]Details[/b] below), " +
                          $"each pointing to a folder that could contain your images.[br 18]" +
                          $"As each shortcut points to a folder that could contain your images, Timelapse does not know which one to use.",
                Result = "Timelapse will abort this operation.",
                Reason = $"A shortcut allows you to locate your images outside of the root folder instead of within it, e.g., [br 2]" +
                         $"[li] elsewhere on the local disk," +
                         $"[li] on a network drive, or" +
                         $"[li] in the cloud." +
                         $"As several shortcuts were found, Timelapse does not know which shortcut's folder it should use.",
                Solution = $" If you want Timelapse to use:[br 2]" +
                           $"[li] a particular shortcut, then remove the other shortcuts from the root folder" +
                           $"[li] images located in your root folder, then remove all shortcuts.",
                Details = $"Shortcuts found include:[br 2]{pathList}"
            };
            dialog.BuildAndShowDialog();
            Mouse.OverrideCursor = cursor;
        }
        #endregion

        #region FormattedDialog AddaxAI-related 
        public static void AddaxAICouldNotBeStarted(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "AddaxAI could not be started";
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 300,
                What = $"[i]AddaxAI[/i] could not be started, but we don't know why.",
                Hint = $"[li] Try to re-download and install [i]AddaxAI[/i] again, or" +
                       "[li] Check the access and execution permissions for [i]AddaxAI[/i] (perhaps your computer setup has restrictions?).",
            };
            dialog.BuildAndShowDialog();
        }

        public static bool? AddaxAIAlreadyDownloaded(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "A version of AddaxAI is already installed ";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 360,
                What = $"A version of [i]AddaxAI[/i] is already installed.[br]" +
                       $"As installation takes about 10-15 minutes, you may want to avoid reinstalling [i]AddaxAI[/i] unless:[br 2]" +
                       $"[li] you know that a new version is available, or" +
                       $"[li] you are having issues with [i]AddaxAI[/i], and want to reinstall it," +
                       "[li] you are unsure if this is the latest and greatest [i]AddaxAI[/i] version.",
                Hint = $"Select:[br 2]" +
                       $"[li] [b]Okay[/b] to continue with the [i]AddaxAI[/i] installation, or" +
                       "[li] [b]Cancel[/b] to abort [i]AddaxAI[/i] installation."
            };
            return dialog.BuildAndShowDialog();
        }

        public static bool? AddaxAINotInstalled(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "AddaxAI doesn't appear to be installed.";

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 200,
                // Width = 500,
                What = $"The [i]AddaxAI[/i] image recognizer does not appear to be installed. ",
                Hint = $"Select:[br 2]" +
                       $"[li] [b]Okay[/b] if you want to try to run the uninstaller anyways," +
                       "[li] [b]Cancel[/b] to abort the [i]AddaxAI[/i] uninstall."
            };
            return dialog.BuildAndShowDialog();
        }

        // Warn the user that the selected folder contains a DeletedFiles sub-folder with images/videos in it,
        // which AddaxAI would also try to recognize if run on the selected folder as-is.
        public static bool? AddaxAIDeletedFilesFolderContainsMedia(Window owner, string deletedFilesFolderPath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "The DeletedFiles folder contains images or videos";

            var dialog = new FormattedDialog
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                What = $"The selected folder contains a [i]{File.DeletedFilesFolder}[/i] sub-folder with images or videos in it:[br]" +
                       $"#DarkSlateGray[{deletedFilesFolderPath}]",
                Problem = $"If you run [i]AddaxAI[/i] on the selected folder, it will also try to recognize the images/videos in that " +
                          $"[i]{File.DeletedFilesFolder}[/i] sub-folder, which is almost certainly not what you want as Timelapse ignores that folder.",
                Solution = $"[li] Run the recognizer on a more specific sub-folder that excludes the [i]{File.DeletedFilesFolder}[/i] folder, or" +
                           $"[li] Delete the files in the [i]{File.DeletedFilesFolder}[/i] folder first, or" +
                           "[li] Continue anyways if you don't mind those files being included, even though Timelapse won't use those file's recognition data.",
                Hint = "Select:[br 2]" +
                       "[li] [b]Run the Recognizer Anyways[/b] to proceed as is, or" +
                       "[li] [b]Cancel[/b] to stop and choose a different folder.",
                OkButton =
                {
                    Content = "Run the Recognizer Anyways",
                    Width = double.NaN,
                    Padding = new Thickness(10, 0, 10, 0)
                }
            };
            return dialog.BuildAndShowDialog();
        }

        public static bool? AddaxAIInstallationInformaton(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "Install AddaxAI (from web site) - Overview";

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 460,
                What = $"When you install [i]AddaxAI[/i]:[br 2]" +
                       $"[ni] The [i]AddaxAI[/i] [b]Windows Installation web page[/b] will appear." +
                       $"[ni] Follow the instructions on that page (it should be easy)." +
                       $"[ni] If a [e]Windows protected your PC[/e] dialog appears, select [b]More Info[/b] and [b]Run anyway[/b].",
                Result = $"Installation can take ~5-15 minutes. " +
                       "Feedback should be displayed as installation progresses.",
                Hint = $"Be patient! Try to avoid interrupting the installation, as cleaning up an aborted installation can be messy."
            };
            return dialog.BuildAndShowDialog();
        }

        public static void AddaxAIApplicationInstructions(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "AddaxAI is starting up (about 5 - 20 seconds)...";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = title,
                // Height = 460,
                What = $"The [i]AddaxAI[/i] application should start up shortly. When it does:[br 2]" +
                       $"[ni] Select the model you want to use." +
                       $"[li 2] [b]None[/b] shows detections, and only classifies entities as an animal, person, or vehicle," +
                       $"[li 2] [b]Geographic models[/b] classify particular species found in a geographic region," +
                       $"[li 2] [b]Global | SpeciesNet (by Google)[/b]  is a more general species classifier[br 2]" +
                       $"[ni] Click [b]Start processing[/b] to recognize your images.",
                Result = "An #DarkSlateGray[[e]addaxai-recognitions.json[/e]] file will be created in your chosen folder. Use the [b]Recognition[/b] menu to load it into Timelapse.",
                Hint = $"Be patient. Image recognition takes time![br]" +
                          $"[li] You may want to run this overnight if you have (say) tens or hundreds of thousands of images." +
                          "[li] You can continue with your other work (including Timelapse work) while AddaxAI is running."
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region FormattedDialog CamtrapDP Dialogs
        public static bool? CamtrapDPDataPackageOrDeploymentNotFilledIn(Window owner, bool missingDataPackage, bool missingAllDeployments, List<string> missingDeploymentsList)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            int missingDeploymentCount = missingDeploymentsList?.Count ?? 0;
            bool missingDeployments = missingDeploymentCount > 0;
            bool missingBoth = missingDataPackage && missingDeployments;
            string title = string.Empty;

            string details = string.Empty;
            string reason = "Exporting CamtrapDP requires the following:";
            string datapackageReason = missingDataPackage
                ? $"[li] [e]data package[/e] containing metadata about this project, exported as a [i]datapackage.json[/i] file"
                : string.Empty;
            string deploymentReason = missingDeploymentCount > 0
                ? $"[li] [e]deployment[/e] entries describing each camera trap placement, exported as rows in a [i]deployments.csv[/i] file (see [b]Details[/b] for a list)"
                : string.Empty;
            reason += datapackageReason;
            reason += deploymentReason;

            string solution = "Select [li] [b]Cancel[/b] to go back and fill in the missing information [i](recommended)[/i]." +
                              "[li] [b]Ok[/b] to export your files, even though they would be incomplete.";

            string hintInformation = string.Empty;

            string deploymentDetails = missingAllDeployments
                ? "all deployments"
                : $"{missingDeploymentCount} of your deployments";
            if (missingBoth)
            {
                title += $"CamtrapDP: Your data package and {deploymentDetails} need to be filled in.";
                reason += $"[br] However, neither your data package nor ";
                reason += missingAllDeployments
                    ? "any deployments"
                    : $"{deploymentDetails}";
                reason += " have been created and filled in.";
                hintInformation += "[e]data package[/e] and [e]deployment[/e]";

            }
            else if (missingDataPackage)
            {
                title += "CamtrapDP: Your data package needs to be filled in.";
                reason += $"[br] However, your data package has not yet been created and filled in. ";
                hintInformation += "[e]data package[/e]";
            }
            else if (missingDeployments)
            {
                title += $"CamtrapDP: {deploymentDetails} need to be filled in.";
                reason += $"[br] However, ";
                reason += missingAllDeployments
                    ? "none of your deployments"
                    : $"{deploymentDetails} ";
                reason += " have been created and filled in.";
                hintInformation += "[e]deployment[/e]";
            }

            if (missingDeployments && missingDeploymentsList != null)
            {

                details += "These deployments are missing:[br 2]";
                foreach (string str in missingDeploymentsList)
                {
                    details += $"[li] {str}";
                }
            }

            string hint = $"You can create, display and fill in CamtrapDP {hintInformation} information via the [e]Folder data[/e] tab. ";

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                Problem = title,
                Reason = reason,
                Result = "If you select [b]Ok[/b], the exported files will be incomplete. Further warnings will likely be generated.",
                Solution = solution,
                Hint = hint,
                Details = details,
            };
            return dialog.BuildAndShowDialog();
        }


        public static bool? CamtrapDPDataPackageMissingRequiredFields(Window owner, List<string> missingMessages)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "CamtrapDP: Required fields are missing";
            string missingMessage = $"These fields are missing:[br 2]";
            foreach (string str in missingMessages)
            {
                missingMessage += $"{str}";
            }

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                // Height = 370,
                What = "CamtrapDP specifies various required fields, which don't appear to be filled in. See [b]Details[/b] below for a list.",
                Result = "Other CamtrapDP systems that expect these required fields may complain or fail.",
                Hint = $"This is just a warning, as your data was still exported. " +
                       "You may want to go back and fill in those missing fields.",
                Details = missingMessage,
            };
            return dialog.BuildAndShowDialog();
        }

        public static bool? CamtrapDPSpatialCoverageInstructions(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            const string title = "How to use spatial coverage";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = title,
                // Height = 420,
                What = $"Spatial coverage, specified as GeoJson data, can be defined in a few ways.[br 6]" +
                       $"[ni] From lat/long: " +
                       $"[li 2] click to calculate a bounding box surrounding your deployments' latitude/longitude coordinates.[br 6]" +
                       $"[ni] Via Geojson.io." +
                       $"[li 2] click to view and/or edit your current spatial coverage in a browser-based map," +
                       $"[li 2] then copy/paste the generated geojson text into the Timelapse spatial field.[br 6]" +
                       $"[ni] From some other source (e.g., GIS package)." +
                       $"[li 2] paste geojson into the spatial coverage field",
                Hint = $"The easiest approach is to:[br 2]" +
                       $"[li] click [b]From lat/long[/b]" +
                       $"[li] click [b]Via GeoJson.IO[/b] to view the results",
                Icon = DialogIconType.Information
            };
            return dialog.BuildAndShowDialog();
        }

        //public static bool? CamtrapDPPopulateFields(Window owner)
        //{
        //    ThrowIf.IsNullArgument(owner, nameof(owner));
        //    const string title = "Populate CamtrapDP fields";

        //    var dialog = new FormattedDialog(MessageBoxButtonType.OK)
        //    {
        //        Owner = owner,
        //        DialogTitle = title,
        //        What = $"Populate the following CamtrapDP fields[br 6]" +
        //               $"[ni] [b]eventStart[/b]",
        //        Icon = DialogIconType.Question,
        //    };
        //    return dialog.BuildAndShowDialog();
        //}
        #endregion

        #region TreeViewWithRelativePaths: No files in selected folder
        public static void NoImageDataAssociatedWithFiles(Window owner, string title, string path)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Warning,
                DialogTitle = title,
                Reason = $"While the folder {path} exists, no image data is associated with any files in it.",
                Hint = "Perhaps you removed these files and its data during this session?"
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region Generic message
        public static void DisplayError(Window owner, string title, string reason)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = title,
                Reason = reason,
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region SelectNewNameForRenamedFields
        public static void SelectNewNameForRenamedFields(Window owner, List<string> problemDataLabels)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                Icon = DialogIconType.Error,
                DialogTitle = "Select the new name for your 'Renamed' fields ",
                Problem = "You indicated that the following fields should be renamed, but did not provide the new name[br]" +
                           string.Join<string>(", ", problemDataLabels),
                Solution = "For each [e]Rename[/e] action, either" +
                           "[li]use the drop down menu to provide the new name, or" +
                           "[li]set the [e]Update Action[/e] back to [e]Delete[/e]."
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region ShowKeyboardShortcutsForTimelapse
        public static void ShowKeyboardShortcutsForTimelapse(Window owner)
        {
            string keyboardShortcutsContent =
                "[b][f 5]Timelapse Keyboard Shortcuts[/f][/b]" +
                "[br][b]If a data field has the focus[/b] ([b]#Purple[thick purple border][/b]):" +
                "[li] the [b]〔Ctl〕 key[/b] must also be pressed. If not, the key is interpretted by the data field." +
                "[br][b]Icons:[/b]" +
                "[ni]≡ shortcut same as selecting the indicated menu item." +
                "[ni]🖯 shortcut same as selecting the indicated button." +

                "[br 12][b][f 5]Tab and Enter[/f][/b]" +
                "[li]〔Tab〕/ 〔Shift〕〔Tab〕 " +
                "[li 2][e] If a data field has the input focus[/e]: go to the next / previous data field." +
                "[li 2][e] If main image area has the focus[/e]: go to the last used data field." +
                "[li]〔Enter〕" +
                "[li 2][e] If an image data field is focused[/e]: go to image area." +
                "[li 2][e] If a folder Data field is focused[/e]: go to next/previous control." +
                "[li 2][e] Main image area is focused[/e]: return to the last used data field." +

                "[br 12][b][f 5]Edit menu: [/f][/b]" +
                "[li]〔Ctl〕[b]F[/b] ≡[e]Find file[/e]" +
                "[li][b]Q[/b] ≡[e]Show Quickpaste window[/e]" +
                "[li][b]C[/b] ≡🖯[e]Copy previous values[/e] menu and button" +
                "[br][i]Duplicate records:[/i]" +
                "[li]〔Ctl〕[b]D[/b] ≡[e]Duplicate this record (use current values)[/e]" +
                "[li]〔Ctl〕〔Shift〕[b]D[/b] ≡[e]Duplicate this record (use default values)[/e]" +

                "[br 12][b][f 5]Options menu: [/f][/b]" +
                "[br][i]Magnification (ignored when a data field has the focus)[/i]" +
                "[li][b]M[/b] ≡[e]Magnifier|Display magnifying glass [/e]." +
                "[li][b]U[/b] ≡[e]Magnifier|Increase magnification [/e]." +
                "[li][b]D[/b] ≡[e]Magnifier|Decrease magnification[/e]." +

                "[br 8][b][f 5]View menu: [/f][/b]" +

                "[br][i]File navigation[/i]" +
                "[li][b]⬅[/b] or [b]Page Up[/b] ≡[e]View previous file[/e]" +
                "[li][b]⮕[/b] or [b]Page Down[/b] ≡[e]View next file[/e]" +

                "[br][i]Episode navigation[/i]" +
                "[li][b]E[/b] ≡[e]Show episode information[/e]." +
                "[li]〔Shift〕[b]⬅[/b] or (Shift〕[b]Page Up[/b] ≡[e]View previous episode[/e]" +
                "[li]〔Shift〕[b]⮕[/b] or (Shift〕[b]Page Down[/b] ≡[e]View next episode[/e]" +

                "[br][i]Thumbnail navigation in overview[/i]" +
                "[li][b]⬆[/b] ≡[e]Previous row[/e] (of thumbnails in overview)" +
                "[li][b]⬇[/b] ≡[e]Next row[/e] (of thumbnails in overview)" +
                "[li]〔Shift〕[b]⬆[/b] ≡[e]Previous page[/e] (of thumbnails in overview)" +
                "[li]〔Shift〕[b]⬆[/b] ≡[e]Next page[/e] (of thumbnails in overview)" +
                "[li][b]🖯Scrollwheel[/b] [e]operates Scroll bar [/e] which scrolls rows" +

                "[br][i]Zooming[/i]" +
                "[li][b](Ctl)-🖯Scrollwheel[/b] ≡[e]Zoom in/out[/e] (images\u21C4overview and between all zoom levels)" +
                "[li][b]<[/b] ≡[e]Zoom in[/e] (ignored when data field has the focus)" +
                "[li][b]>[/b] ≡[e]Zoom out[/e] (ignored when data field has the focus)" +
                "[li][b]-[/b] ≡[e]Zoom out all the way[/e]" +
                "[li][b]🖯-click on image[/b] ≡[e]Zoom out all the way[/e] to the clicked on image" +
                "[li][b]+[/b] ≡[e]Zoom to bookmarked region[/e]" +
                "[li][b]B[/b] ≡[e]Bookmark current zoom region[/e]" +

                "[br][i]Dogear navigation[/i]" +
                "[li]〔Shift〕[b]K[/b] ≡[e]Dog-ear the current image.[/e]" +
                "[li][b]K[/b] ≡[e]Switch between the dog-eared and last seen image.[/e]" +

                "[br][i]Image differencing[/i]" +
                "[li][b]⬆[/b] ≡[e]Cycle through image differences[/e] (Single image view only)" +
                "[li][b]⬇[/b] ≡[e]View combined image differences[/e] (Single image view only)" +

                "[br 8] [b][f 5]Select menu:[/f][/b]" +
                "[li]〔Ctl〕[b]S[/b] ≡[e]Custom Select[/e]" +
                "[li][b] F5[/b] ≡[e]Refresh the current selection[/e]" +

                "[br 8] [b][f 5]Quickpaste window (if opened):[/f][/b] " +
                "[li]〔Ctl〕[b] 1,2...[/b] 🖯 invokes associated [e]Quickpaste[/e] button" +
                "[li]〔Ctl〕〔Shift〕[b]1,2...[/b] 🖯 invokes associated [e]Quickpaste[/e] button" +

                "[br 8] [f 5][b]View Images tab:[/b][/f]" +
                "[li][b] H[/b] Temporarily hide detection bounding boxes, if any" +
                "[li][b] P[/b] Temporarily show a popup displaying surrounding images in this episode, even those not in the current selection" +

                "[br 8][f 5][b]Video Player:[/b][/f]" +
                "[li 2]〔[b]Space[/b]〕🖯 toggles the Play / Pause toggle button" +
                "[li 2] 〔Ctl〕〔[b]Space[/b]〕🖯 within a data field also toggles the Play / Pause toggle button" +
                "[li 2][b]R[/b] 🖯 [e]Best Recognition button[/e]]";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                FontSize = 12,
                Owner = owner,
                Icon = DialogIconType.Information,
                DialogTitle = "Keyboard shortcuts for Timelapse",
                What = keyboardShortcutsContent,
                NoHeadings = true,
                ExtraButton =
                {
                    // Configure ExtraButton for Print functionality
                    Content = "Print...",
                    Margin = new Thickness(10, 0, 5, 0),
                    Visibility = Visibility.Visible
                }
            };

            dialog.ExtraButton.Click += (_, _) =>
            {
                PrintKeyboardShortcuts(owner, keyboardShortcutsContent, false);
            };

            // Add Print Preview button using the NoButton
            dialog.NoButton.Content = "Print Preview...";
            dialog.NoButton.Padding = new Thickness(10, 0, 10, 0);
            dialog.NoButton.Width = Double.NaN;
            dialog.NoButton.Visibility = Visibility.Visible;
            dialog.NoButton.Click += (_, _) =>
            {
                PrintKeyboardShortcuts(owner, keyboardShortcutsContent, true);
            };

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowNonModalDialog();
        }

        // Prints or shows print preview for keyboard shortcuts
        // <param name="showPreview">If true, shows preview window; if false, shows print dialog directly</param>
        private static void PrintKeyboardShortcuts(Window owner, string formattedContent, bool showPreview)
        {
            try
            {
                // Create FlowDocument from the formatted content using the general-purpose utility
                FlowDocument document = PrintFlowDocument.CreateDocumentFromFormattedText(
                    formattedContent,
                    title: "");

                if (showPreview)
                {
                    // Show print preview using the PrintFlowDocument utility
                    PrintFlowDocument.PrintWithPreview(document, "", owner);
                }
                else
                {
                    // Show standard print dialog
                    PrintFlowDocument.Print(document, "", owner);
                }
            }
            catch (Exception ex)
            {
                string operation = showPreview ? "show print preview" : "print";
                System.Windows.MessageBox.Show(
                    $"Failed to {operation}:{Environment.NewLine}{ex.Message}",
                    showPreview ? "Print Preview Error" : "Print Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        #endregion

        #region Undo Dialogs
        /// <summary>
        /// Undoing a deletion of files: some of the deleted files are no longer in the DeletedFiles folder (e.g., it was emptied), so they can't
        /// be put back. Returns true to undo anyway (their data is restored, and they show as missing files), false to leave everything as it is.
        /// </summary>
        public static bool UndoDeletedFilesMissingDialog(Window owner, string stepName, IReadOnlyList<string> missingFiles, int deletedCount)
        {
            string files = missingFiles.Count == 1
                ? $"[e]{missingFiles[0]}[/e] is"
                : $"{missingFiles.Count:N0} of the {deletedCount:N0} deleted files are";
            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                DialogTitle = "Some deleted files can't be put back",
                Icon = DialogIconType.Question,
                Problem = $"You are undoing [i]{stepName}[/i], which moves the deleted files back from the [e]{Constant.File.DeletedFilesFolder}[/e] folder.[br]" +
                          $"However, {files} no longer in that folder, so they can't be put back.",
                Reason = $"The [e]{Constant.File.DeletedFilesFolder}[/e] folder, or files in it, may have been deleted or moved.",
                Solution = $"[li] [b]Yes[/b] to undo anyway. The data will be restored, and the files that are no longer there will show as missing." +
                           $"[li] [b]No[/b] to leave everything as it is. If you can, put the files back in the [e]{Constant.File.DeletedFilesFolder}[/e] folder, then undo again.",
            };
            if (missingFiles.Count > 1)
            {
                dialog.Details = string.Join("[br]", System.Linq.Enumerable.Take(missingFiles, 20)) + (missingFiles.Count > 20 ? "[br]..." : string.Empty);
                dialog.DetailsHeading = "Files no longer there";
            }
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog() == true;
        }

        /// <summary>
        /// Before undoing or redoing a check-in, which replaces the whole database and reopens the image set (which can take a while),
        /// say what will happen. Returns true to go ahead.
        /// </summary>
        public static bool UndoCheckInConfirmDialog(Window owner, string stepName, bool isUndo)
        {
            string doing = isUndo ? "Undo" : "Redo";
            // ReSharper disable once RedundantArgumentDefaultValue
            var dialog = new FormattedDialog(MessageBoxButtonType.OKCancel)
            {
                Owner = owner,
                DialogTitle = $"{doing} the check-in?",
                Icon = DialogIconType.Question,
                What = $"{doing} [i]{stepName}[/i].",
                Result = isUndo
                    ? "[li] Your database is put back as it was just before the check-in, using a copy made then. Everything the check-in added or replaced is removed." +
                      "[li] The image set is then reopened, which may take as long as opening it normally does." +
                      "[li] The selection and the file shown return to what they were just before the check-in." +
                      "[li] You can redo the check-in afterwards, and undo the edits you made before it."
                    : "[li] Your database is put back as it was just after the check-in, using the copy set aside when you undid it." +
                      "[li] The image set is then reopened, which may take as long as opening it normally does." +
                      "[li] The selection and the file shown return to what they were just after the check-in.",
                Hint = "The databases that were checked in are not changed.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog() == true;
        }

        // The copy of the database needed to undo or redo a check-in is no longer there, so nothing is changed
        public static void UndoCheckInCopyMissingDialog(Window owner, string stepName, string copyPath)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "The check-in can't be undone or redone",
                Icon = DialogIconType.Warning,
                Problem = $"[i]{stepName}[/i] is undone and redone by putting back a copy of your database, but that copy is no longer there:[br][e]{copyPath}[/e]",
                Reason = $"The copy, or the [e]{Constant.File.BackupFolder}[/e] folder holding it, may have been deleted or moved.",
                Result = "Nothing was changed.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // Undoing or redoing a check-in set the database aside, but could neither put the copy in its place nor move the database back,
        // so the image set is left closed rather than reopened (opening a missing database would create a new, empty one)
        public static void UndoCheckInDatabaseMissingDialog(Window owner, string stepName, string databasePath, string setAsidePath)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Your database needs to be put back",
                Icon = DialogIconType.Error,
                Problem = $"While undoing or redoing [i]{stepName}[/i], your database was moved aside, but could not be moved back to where it belongs:[br][e]{databasePath}[/e]",
                Reason = "Another program (e.g., File Explorer, a backup program or antivirus) may have been using the files.",
                Solution = $"Your data is safe, in:[br][e]{setAsidePath}[/e][br 2]"
                           + "[ni] Close Timelapse."
                           + $"[ni] Copy that file to [e]{databasePath}[/e]."
                           + "[ni] Open the image set again.",
                Result = "The image set was closed, and wasn't reopened, so that Timelapse doesn't create a new, empty database in its place.",
                Hint = "Don't open this image set before copying the file back.",
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region Template Editor Dialogs: File issues
        public static void EditorTemplateFileNoLongerExistsDialog(Window owner, string templateFileName)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "The template file no longer exist",
                Problem = $"The template file #DarkSlateGray[[e]{templateFileName}[/e]] no longer exists.",
                Icon = DialogIconType.Warning
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region Template Editor Dialogs: Standards issues
        /// <summary>
        /// Could not create a template based on the style
        /// </summary>
        public static void EditorTemplateCouldNotCreateStandardDialog(Window owner)
        {
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Could not create a template based on the standard",
                Problem = "A template based on the standard could not be created.",
                Reason = "We are not sure what happened or what to do next.",
                Hint = emailSaulForHelp,
                Icon = DialogIconType.Error
            };
            dialog.BuildAndShowDialog();
        }
        #endregion 

        #region Template Editor Dialogs: Taxon list
        public static bool? EditorTaxonListUnsavedChangesDialog(Window owner)
        {
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "You haven't saved your changes!",
                What = "You haven't saved the changes to your taxon list.",
                Solution = "[li] Select [e]Exit without saving changes[/e] to exit anyway, which loses those changes.[br 2]" +
                           "[li] Select [e]Cancel[/e] to go back, where you can use [e]Save to file[/e].",
                Icon = DialogIconType.Warning,
                OkButton =
                {
                    Content = "Exit without saving changes",
                    Width = double.NaN,
                    Padding = new Thickness(10, 0, 10, 0)
                }
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog();
        }

        public static void EditorNotATaxonListDialog(Window owner, string filePath)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Not a taxon list",
                Problem = $"This file isn't in the taxon list format, so nothing was changed.[br 2]" +
                          $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Reason = "A taxon list is a json file containing a list of taxonomic definitions, each with a scientific or common name.",
                Solution = "Select a taxon list created by [e]Save to file[/e] in [e]File > Open taxon editor[/e].",
                Icon = DialogIconType.Information
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static bool? EditorClearChoiceListFirstDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                DialogTitle = "Clear the choice menu first?",
                What = "The choice menu already has items.",
                Solution = "[li] Select [e]Yes[/e] to clear those items, so it only has the taxon list's names.[br 2]" +
                           "[li] Select [e]No[/e] to keep those items, and add the taxon list's names after them.",
                Icon = DialogIconType.Question
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog();
        }

        public static void EditorTaxonListCouldNotSaveDialog(Window owner, string filePath, string reason)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Could not save the taxon list",
                Problem = $"The taxon list could not be saved to this file.[br 2]" +
                          $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Reason = reason,
                Solution = "Check that the file isn't open in another program, or save to a different file.",
                Icon = DialogIconType.Error
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region CamtrapDP Dialogs: Taxon list
        public static void CamtrapDPTaxonListProblemDialog(Window owner, string filePath, string problem)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Could not use this taxon list file",
                Problem = $"{problem}[br 2]" +
                          $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Result = "Nothing was changed.",
                Solution = "Select a taxon list file created by [e]Save to file[/e] in the Template Editor's [e]File > Open taxon editor[/e].",
                Icon = DialogIconType.Warning,
                OkButton =
                {
                    Content = "Okay"
                }
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // Older CamtrapDP templates made the scientific name a Note rather than a Choice
        public static bool? CamtrapDPUpdateScientificNameToChoiceDialog(Window owner, bool hasDataFile, int enteredNamesCount)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            // With no names to put in the menu, the hint says how to fill it in
            bool menuWillBeFilled = hasDataFile && enteredNamesCount > 0;
            string result = "[li]The Scientific Name data field will be updated to a Choice field.";
            if (menuWillBeFilled)
            {
                result += $"[li]Timelapse will also populate its Choice menu with the {enteredNamesCount} scientific name(s) you have already entered, in alphabetical order."
                          + "[li]We highly recommend that you check the Choice list entries afterwards to ensure that they are all correct scientific names. "
                          + "For example, misspellings or the use of common names typically occur in entered data.";
            }
            var dialog = new FormattedDialog(MessageBoxButtonType.YesNo)
            {
                Owner = owner,
                DialogTitle = "Update your template?",
                Icon = DialogIconType.Question,
                What = "The Scientific Name data field has been changed from a Note field to a Choice field, but your template still uses the old Note format.",
                Reason = "Choice menus make selecting a species name much easier than typing one in.",
                Result = result,
                Hint = "[li]If you select [b]No[/b], Timelapse will keep the Note field as is. You will be asked again the next time this template is opened."
                       + (menuWillBeFilled ? string.Empty : "[li]If you select [b]Yes[/b], use the Template Editor to add the scientific names you expect to see in its Choice menu list, as that list is currently empty.")
                       + (hasDataFile ? "[li]Backups of your template and data file are made before they are updated." : "[li]A backup of your template is made before it is updated.")
            };
            return dialog.BuildAndShowDialog();
        }

        public static bool? CamtrapDPScientificNamesNotMatchedDialog(Window owner, List<string> names)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Some names may not be scientific names",
                Icon = DialogIconType.Warning,
                Problem = $"GBIF has no taxon with {(names.Count == 1 ? "this name" : $"these {names.Count} names")}, so they may be misspelled or common names:"
                          + string.Concat(names.ConvertAll(name => $"[li]{name}")),
                Result = "[li]Select [b]Okay[/b] to update anyway. You can then correct these names in the Template Editor's Choice menu list."
                         + "[li]Select [b]Cancel[/b] to cancel the update, leaving your template and data file unchanged.",
                Hint = "Correcting a name in the menu doesn't change the data you have already entered with that name. "
                       + "However, data entries that don't match one of the menu's items will not be displayed, although they are still there."
            };
            return dialog.BuildAndShowDialog();
        }

        public static bool? CamtrapDPScientificNamesNotCheckedDialog(Window owner, string reason)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "The scientific names couldn't be checked",
                Icon = DialogIconType.Warning,
                Problem = "Timelapse couldn't reach GBIF to check that the names for the menu are scientific names.",
                Reason = reason,
                Result = "[li]Select [b]Okay[/b] to update anyway. You can check the names later in the Template Editor's Choice menu list."
                         + "[li]Select [b]Cancel[/b] to cancel the update, leaving your template and data file unchanged."
            };
            return dialog.BuildAndShowDialog();
        }

        public static void CamtrapDPGbifImportResultDialog(Window owner, int addedCount, int alreadyThereCount, List<string> notFound)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Taxonomic definitions from the Scientific Name menu",
                Icon = DialogIconType.Information,
                Result = $"[li]{addedCount} definition(s) from GBIF were added to the list."
                         + (alreadyThereCount > 0 ? $"[li]{alreadyThereCount} name(s) were already in the list." : string.Empty)
                         + (notFound.Count > 0 ? $"[li]Not added, as there was no match or none was chosen: {string.Join(", ", notFound)}." : string.Empty),
                Hint = "The list is saved when you click [b]Done[/b]."
            };
            dialog.BuildAndShowDialog();
        }

        public static void CamtrapDPTaxonomicListUnreadableDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "The data package's taxonomic information can't be read",
                Icon = DialogIconType.Error,
                Problem = "The taxonomic information already in the data package isn't in a form Timelapse can read, so new definitions can't be added to it.",
                Hint = "Open the DataPackage tab in the folder metadata and use its Taxonomic button to check the definitions."
            };
            dialog.BuildAndShowDialog();
        }

        public static void CamtrapDPTaxonListNotesDialog(Window owner, int addedCount, List<string> notes)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Some of the taxon list couldn't be used",
                What = $"{addedCount} definition(s) were added from the taxon list file.",
                Problem = string.Join("[br 2]", notes.ConvertAll(note => $"[li] {note}")),
                Icon = DialogIconType.Information,
                OkButton =
                {
                    Content = "Okay"
                }
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region Template Editor Dialogs: Taxon list GBIF lookup
        public static void EditorTaxonListGbifIncompleteDialog(Window owner, string reason)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Some definitions are incomplete",
                Problem = "Timelapse could not get an answer from GBIF, so the taxon id, rank, kingdom and phylum may be missing from some of the imported definitions.",
                Reason = reason,
                Solution = "Check your internet connection and import the file again, or use a definition's [e]Look up in GBIF[/e] buttons.",
                Icon = DialogIconType.Warning
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static void EditorTaxonListNoTaxonomicInformationDialog(Window owner, string filePath)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "No taxonomic information found",
                Problem = $"No taxonomic information was found in this file, so your list is unchanged.[br 2]" +
                          $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Reason = "The file doesn't contain classification_categories, classification_category_descriptions, or a list of taxonomic definitions. If it should have them, the file may be incomplete.",
                Solution = "Select a recognition file that includes classifications, or a taxon list created by [e]Save to file[/e].",
                Icon = DialogIconType.Information
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static void EditorTaxonListCouldNotReadRecognitionFileDialog(Window owner, string filePath, string reason)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Could not read the file",
                Problem = $"This file could not be read, so your list is unchanged.[br 2]" +
                          $"[li] #DarkSlateGray[[e]{filePath}[/e]]",
                Reason = $"The file may be damaged, incomplete, or not a valid json or Timelapse database file.[br 2]{reason}",
                Solution = "Select a different file, or check the file at the location mentioned above.",
                Icon = DialogIconType.Error
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // An unexpected problem while importing definitions into the taxon list (the expected ones have their own dialogs)
        public static void EditorTaxonListImportFailedDialog(Window owner, string reason)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Could not import the definitions",
                Problem = "Something went wrong while importing the definitions, so your list is unchanged.",
                Reason = reason,
                Solution = "Try again, or select a different source. If it keeps happening, please let us know, including the reason above.",
                Icon = DialogIconType.Error
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static void EditorTaxonListGbifNotAvailableDialog(Window owner, string reason)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Could not look up the species in GBIF",
                Problem = "Timelapse could not get an answer from GBIF, so nothing was changed.",
                Reason = reason,
                Solution = "Check your internet connection and try again, or enter the information yourself.",
                Icon = DialogIconType.Error
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        public static void EditorTaxonListGbifNoMatchDialog(Window owner, string scientificName)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "No match found in GBIF",
                Problem = $"GBIF has no match for [e]{scientificName}[/e], so nothing was changed.",
                Solution = "Check the spelling and try again, or enter the information yourself.",
                Icon = DialogIconType.Information
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            dialog.BuildAndShowDialog();
        }

        // A lookup fills in all of a definition's fields, so ask before replacing information in fields other than the one looked up.
        // restoredValue is what the looked-up field goes back to in this definition if a new one is created: null if it is unchanged, or empty if it was empty.
        public static GbifMatchDestinationEnum EditorTaxonListGbifReplaceOrNewDefinitionDialog(Window owner, string fieldLabel, string name, string restoredValue)
        {
            string thisDefinition = restoredValue == null
                ? "leaving this one unchanged"
                : restoredValue.Length == 0
                    ? $"and clear this one's {fieldLabel}, as it was empty before you typed in it"
                    : $"and put this one's {fieldLabel} back to [e]{restoredValue}[/e], as it was before you typed in it";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Replace this definition, or create a new one?",
                What = $"This definition already has information in fields other than its [e]{fieldLabel}[/e].",
                Result = $"Looking up [e]{name}[/e] in GBIF fills in all of a definition's fields, so that information would be replaced.",
                Solution = $"[li] Select [e]Create new definition[/e] to put GBIF's match in a new definition, {thisDefinition}.[br 2]" +
                           "[li] Select [e]Replace existing definition[/e] to replace this definition's fields with GBIF's match.[br 2]" +
                           "[li] Select [e]Cancel[/e] to leave everything unchanged.",
                Icon = DialogIconType.Warning,
                OkButton =
                {
                    Content = "Replace existing definition",
                    Width = double.NaN,
                    Padding = new Thickness(10, 0, 10, 0)
                }
            };

            // Creating a new definition doesn't lose anything, so it is the default
            bool createNewClicked = false;
            dialog.ExtraButton.Content = "Create new definition";
            dialog.ExtraButton.Width = double.NaN;
            dialog.ExtraButton.Padding = new Thickness(10, 0, 10, 0);
            dialog.ExtraButton.Visibility = Visibility.Visible;
            dialog.ExtraButton.IsDefault = true;
            dialog.OkButton.IsDefault = false;
            dialog.ExtraButton.Click += (_, _) =>
            {
                createNewClicked = true;
                dialog.DialogResult = true;
            };

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            if (true != dialog.BuildAndShowDialog())
            {
                return GbifMatchDestinationEnum.Cancel;
            }
            return createNewClicked ? GbifMatchDestinationEnum.NewDefinition : GbifMatchDestinationEnum.ExistingDefinition;
        }

        public static bool? EditorTaxonListGbifUseClosestMatchDialog(Window owner, string scientificName, string matchName, string matchRank, bool isSynonym)
        {
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Use GBIF's match?",
                What = isSynonym
                    ? $"GBIF lists [e]{scientificName}[/e] as a synonym. Its accepted name is [e]{matchName}[/e] ({matchRank})."
                    : $"GBIF has no exact match for [e]{scientificName}[/e]. Its closest match is [e]{matchName}[/e] ({matchRank}).",
                Solution = $"[li] Select [e]Ok[/e] to replace this definition's fields with those of [e]{matchName}[/e].[br 2]" +
                           "[li] Select [e]Cancel[/e] to leave them unchanged.",
                Icon = DialogIconType.Question
            };
            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            return dialog.BuildAndShowDialog();
        }
        #endregion

        #region Template Editor Dialogs: Data types, labels, resevered words etc issues
        public static bool? TypeChangeInformationDialog(Window owner, string from, string to)
        {

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Changing a data field's type",
                Icon = DialogIconType.Warning,
                What = $"You are changing the data field's type from [b]{from}[/b] to [b]{to}[/b].[br 6]" +
                       $"This may have consequences when loading a Timelapse Data [i](.ddb)[/i] file that was previously opened with the old data type.[br 6]" +
                       $"[ni] [e]Two equivalent types.[/e] This is safe. You can convert back and forth between them, e.g., " +
                       $"[li 2] [b]Note\u27F7MultiLine[/b], as both contain plain text.[br 6]" +
                       $"[ni] [e]From a specialized type to a more general type.[/e] This is a one-way  operation. Reversing it falls under 3 below, e.g.," +
                       $"[li 2] [b]PositiveDecimal→Decimal[/b] (decimals can contain positive decimals)." +
                       $"[li 2] [b]Decimal→Note[/b] (notes can contain decimals as text).[br 6]" +
                       $"[ni] [e]Unsafe From a general type to a specialized type[/e]: Timelapse will not allow the update as its data" +
                       $" will likely not match what the specialized type expects, e.g., " +
                       $"[li 2] [b]Note→Decimal[/b] (Note data may contain non-numeric characters)." +
                       $"[li 2] [b]Decimal→Date[/b] (Decimal data if very different from Date data)." +
                       $"[li 2] [b]Decimal→PositiveDecimal[/b] (Decimal data may be negative).[br 6]" +
                       "The drop-down menu only lists the first two Safe type changes.",

                Result = $"[li] The data field's control will reflect the new type.{Environment.NewLine}" +
                         $"[li] The data field's default value may be adjusted if it doesn't match the new type." +
                         "[li] When you load an existing data (.ddb) file with this revised template, Timelapse will check to see if the change is allowed.",

                Hint = $"Hold the [e]<Shift>[/e] key while opening the menu to select from all types, including unsafe ones.{Environment.NewLine}" +
                       $"If you plan to open an existing data file, consider the consequences (if any) on previously entered data, e.g., " +
                       $"[li] [b]Note→MultiLine[/b] is ok: the control will now let you enter longer text." +
                       $"[li] [b]FixedChoice→MultiChoice[/b] is ok: the control will now let you do multi-selections." +
                       $"[li] [b]PositiveDecimal→Decimal[/b] is ok: the control will now let you enter negative numbers." +
                       $"[li] [b]Date→Text[/b] field is allowed with consequences, as previously entered [b]Date[/b] data will become plain text." +
                       $"[li] [b]Note→Decimal[/b] is disallowed by Timelapse: previously entered [b]Note[/b] data may be non-numeric." +
                       "[li] [b]Date→Decimal[/b] is disallowed by Timelapse: previously entered [b]Date[/b] data will never be a decimal.",
            };
            return dialog.BuildAndShowDialog();
        }

        // ReSharper disable once UnusedMember.Global
        public static void UnknownErrorDialog(Window owner)
        {
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Unknown error",
                Icon = DialogIconType.Warning,
                What = $"We aren't sure what went wrong, but just try redoing what you did before.",
                Solution = "[ni] Try again - things often work the second time around." +
                           $"[ni] If not, {emailSaulForHelp} and tell him what you were trying to do.",
            };
            dialog.BuildAndShowDialog();
        }

        public static void EditorDataLabelIsAReservedWordDialog(Window owner, string data_label)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "'" + data_label + "' is not a valid data label.",
                Icon = DialogIconType.Warning,
                Problem = "Data labels cannot match the reserved words.",
                Result = "We will add an [b]_[/b] suffix to this data label to make it differ from the reserved word",
                Hint = $"[li] Avoid the reserved words listed in the [b]Details[/b] section below." +
                $"[li] Start your label with a letter. Then use any combination of letters, numbers, and [b]_[/b].",
                Details = "[b]Reserved words:[/b] [br 4]"
            };

            foreach (string keyword in EditorConstant.ReservedSqlKeywords)
            {
                dialog.Details += keyword + " ";
            }
            dialog.BuildAndShowDialog();

        }

        public static void EditorDateAndTimeLabelAreReservedWordsDialog(Window owner, string data_label, bool isDate)
        {
            string offendingType = isDate ? "Date" : "Time";

            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "'" + data_label + "' is not a valid data label.",
                Icon = DialogIconType.Warning,
                Problem = $"[b]{offendingType}[/b] cannot be used as a data label.",
                Reason = $"[b]{offendingType}[/b] is already used internally by Timelapse to handle the image's date / time tag.",
                Result = $"We will add an [b]_[/b] suffix to {offendingType} to make it differ",
                Hint = $"Avoid using [b]{offendingType}[/b]. Data labels should start with a letter. Then use any combination of letters, numbers, and [b]_[/b]."
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Data Labels cannot be empty
        /// </summary>
        public static void EditorDataLabelsCannotBeEmptyDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Data Labels cannot be empty",
                Icon = DialogIconType.Warning,
                Problem = "Data labels cannot be empty. They must begin with a letter, followed only by letters, numbers, and [b]_[/b].",
                Result = "We will automatically create a uniquely named data label for you.",
                Hint = "You can create your own name for this data label. Start your label with a letter. Then use any combination of letters, numbers, and [b]_[/b]."
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Data label is not a valid data label
        /// </summary>
        public static void EditorDataLabelIsInvalidDialog(Window owner, string old_data_label, string new_data_label)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = $"'{old_data_label}' is not a valid data label.",
                Icon = DialogIconType.Warning,
                Problem = "Data labels must begin with a letter, followed only by letters, numbers, and _.",
                Result = $"We replaced all dissallowed characters with an [b]X[/b]: [i]{new_data_label}[/i]",
                Hint = "Start your data label with a letter. Then use any combination of letters, numbers, and _."
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Data Labels must be unique
        /// </summary>
        public static void EditorDataLabelsMustBeUniqueDialog(Window owner, string data_label)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Data Labels must be unique.",
                Icon = DialogIconType.Warning,
                Problem = $"[e]{data_label}[/e] is not a valid data label, as you have already used it in another row.",
                Result = "We will automatically create a unique data label for you by adding a number to its end.",
                Hint = "You can create your own unique name for this data label. Start your label with a letter. Then use any combination of letters, numbers, and _."

            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Data label requirements: Data Labels can only contain letters, numbers and '_'
        /// </summary>
        public static void EditorDataLabelRequirementsDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Data labels can only contain letters, numbers and _.",
                Icon = DialogIconType.Warning,
                Problem = "Data labels must begin with a letter, followed only by letters, numbers, and _.",
                Result = "We will automatically ignore other characters, including spaces",
                Hint = "Start your label with a letter. Then use any combination of letters, numbers, and _."

            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Labels must be unique
        /// </summary>
        public static void EditorLabelsMustBeUniqueDialog(Window owner, string label)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Labels must be unique.",
                Icon = DialogIconType.Warning,
                Problem = $"[b]{label}[/b] is not a recommended label, as you have already used it in another row.",
                Result = "We will automatically create a unique label for you by adding a number to its end.",
                Hint = "You can overwrite this label with your own choice of a unique label name."
            };
            dialog.BuildAndShowDialog();
        }

        /// <summary>
        /// Data Labels cannot be empty
        /// </summary>
        public static void EditorLabelsCannotBeEmptyDialog(Window owner)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Labels cannot be empty.",
                Icon = DialogIconType.Warning,
                Problem = "Labels cannot be empty. They identify what each data field represents to the Timelapse user.",
                Result = "We will automatically create a uniquely named label for you.",
                Hint = "Rename this to something meaningful. It only has to be different from the other labels."
            };
            dialog.BuildAndShowDialog();
        }
        // <summary>
        // DefaultChoiceValuesMustMatchChoiceLists
        // TODO Delete as no longer needed since user cannot enter invalid choice
        // </summary>
        //public static void EditorDefaultChoiceValuesMustMatchChoiceListsDialog(Window owner, string invalidDefaultValue)
        //{
        //    var dialog = new FormattedDialog(MessageBoxButtonType.OK)
        //    {
        //        Owner = owner,
        //        DialogTitle = "Choice default values must match an item in the Choice menu",
        //        Icon = DialogIconType.Warning,
        //        Problem =
        //            $"[b]{invalidDefaultValue}[/b] is not allowed as a default value, as it is not one of your [b]Define List[/b] items.[br 4]" +
        //            $"[li] Choice default values must be either empty or must match one of those items.",
        //        Result = "The default value will be cleared.",
        //        Hint = "Copy an item from your [b]Define List[/b] and paste it into your default value field as needed."
        //    };
        //    dialog.BuildAndShowDialog();
        //}

        /// <summary>
        /// EditorDefaultChoiceValuesMustMatchNonEmptyChoiceLists
        /// </summary>
        public static void EditorDefaultChoiceValuesMustMatchNonEmptyChoiceListsDialog(Window owner, string invalidDefaultValue)
        {
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Choice default values must match an item in the Choice menu",
                Icon = DialogIconType.Warning,
                Problem = string.IsNullOrEmpty(invalidDefaultValue)
                    ? $"An empty value is not allowed as a default value, as you have [b]Include an empty item[/b] unselected in your [b]Define List[/b] dialog.[br 4]" +
                      $"[li] Choice default values must match one of your allowed items."
                    : $"[b]{invalidDefaultValue}[/b] is not allowed as a default value, as it is not one of your [b]Define List[/b] items.[br 4]" +
                      $" [li]Choice default values must match one of those items." +
                      $"[li] An empty value is not allowed as a default value, as you have [b]Include an empty item[/b] unselected in your [b]Define List[/b] dialog.",
                Result = "The default value was set to the first item on your [b]Define List[/b] items.",
                Hint = "Change the default value if desired by copying an item from your [b]Define List[/b] and pasting it into your default value field as needed."
            };
            dialog.BuildAndShowDialog();
        }
        #endregion

        #region Switching between Template Editor and Data Editor Dialogs
        public static bool? MenuFileSwitchBetweenTimelapseAndEditorWarningDialog(Window owner, bool toTemplateEditor)
        {
            string whatToClose = toTemplateEditor ? "image set" : "template";
            string whatToOpen = toTemplateEditor ? "the Template Editor" : "Timelapse";
            string toTemplateTitle = $"Your {whatToClose} will be closed before switching";
            string toTimelapseTitle = $"Your {whatToClose} will be closed before switching";
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = toTemplateEditor
                    ? toTemplateTitle
                    : toTimelapseTitle,
                Icon = DialogIconType.Question,
                What = toTemplateEditor
                    ? $"{toTemplateTitle} to the {whatToOpen}."
                    : $"{toTimelapseTitle} to {whatToOpen}.",
                Reason = toTemplateEditor
                    ? $"An image set is currently loaded into Timelapse. To switch to {whatToOpen}, Timelapse needs to close it first."
                    : $"A template is currently loaded into in the Template Editor. To switch to {whatToOpen}, the editor needs to close it first.",
                Solution = "Select:[br 4]"
                         + $"[li] [b]Okay[/b] to close your {whatToClose} and switch to {whatToOpen}."
                         + "[li]  [b]Cancel[/b] to abort.",
                Result = $"The {whatToClose} will be closed and then {whatToOpen} will appear.",
                Hint = $"Switching is safe. You can always switch back later and reopen the {whatToClose}.[br 2]{dontShowMessageAgainInstructions}",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                }
            };
            bool? result = dialog.BuildAndShowDialog();
            if (dialog.DontShowAgain.IsChecked.HasValue)
            {
                GlobalReferences.TimelapseState.SuppressSwitchBetweenTimelapseAndEditorWarning = dialog.DontShowAgain.IsChecked.Value;
            }
            return result;
        }
        #endregion

        #region Template Editor Dialogs: Changing controls can violate the current standard

        // Confirm closing this template and creating a new one
        private static bool dontShowChangesToStandardWarningDialog;
        public static void CamtrapDPScientificNameMenuInformation(Window owner)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = "Make sure you fill in this menu with Scientific names",
                Icon = DialogIconType.Information,
                What = "The CamtrapDP standard specifies that this field should have valid scientific names, rather than common names.",
                Hint = "The best way to do that is to create a taxon list using the Template Editor's [i]File | Open taxon editor[/i] menu, save it as a file, "
                       + "and then add that file to the menu using the [b]Populate using a taxon list[/b] button."
            };
            dialog.BuildAndShowDialog();
        }

        public static bool? ChangesToStandardWarning(Window owner, string changeType, string standardType)
        {
            if (dontShowChangesToStandardWarningDialog)
            {
                return true;
            }

            string title = $"{changeType} may compromise the {standardType} standard.";
            string formattedTitle = $"[b]{changeType}[/b] may compromise the [i]{standardType}[/i] standard";

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = title,
                Icon = DialogIconType.Warning,
                What = $"{formattedTitle}.[br 4]"
                       + $"This may cause problems if other software you use expects a strict [i]{standardType}[/i] standard.",
                Result = $"Select:[br 4]"
                         + $"[li] [b]Okay[/b] to keep [b]{changeType.ToLower()}[/b] anyways,"
                         + "[li]  [b]Cancel[/b] to abort.",
                Reason = $"The [i]{standardType}[/i] defines what levels, fields and values are needed and how they are named. " +
                         "Changes to levels, fields and values can (perhaps) affect how other software uses your data.",
                Hint = "This is just a warning, as it really depends upon what you plan to do with your data. "
                       + "Ignore this if you know what you are doing.",
                DontShowAgain =
                {
                    Visibility = Visibility.Visible
                }
            };

            bool? result = dialog.BuildAndShowDialog();
            if (dialog.DontShowAgain.IsChecked.HasValue)
            {
                dontShowChangesToStandardWarningDialog = dialog.DontShowAgain.IsChecked.Value;
            }

            return result;
        }

        #endregion

        #region Template Editor Dialogs: DeleteFolderLevelWarning
        public static bool? EditorDeleteFolderLevelWarning(Window owner, string levelName)
        {
            // warn the user about consequences of deleting a level
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = $"Delete '{levelName}' folder level definition?",
                Icon = DialogIconType.Warning,
                What = $"You are about to delete the [b]{levelName}[/b] folder definition and all the controls within it (if any). [br 6]"
                    + "Just checking to make sure you really want to do this.",
                Solution = "Select:"
                    + "[li] [b]Ok[/b] to delete this level,"
                    + "[li] [b]Cancel[/b] to abort deletion.",
            };
            return dialog.BuildAndShowDialog();
        }
        #endregion

        #region SQLiteExceptionDialog
        // ReSharper disable once UnusedMember.Global
        public static bool? SqlError(Window owner, SqlOperationResult sqlOperationResult)
        {
            // warn the user about consequences of deleting a level
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = $"An SQLite error occurred",
                Icon = DialogIconType.Error,
                What = $"Timelapse had a problem interacting with the database:"
                       + $"[li] [b]message: [/b]{sqlOperationResult.Exception.Message}",

                 Reason = $"[b]Error message: [/b]{sqlOperationResult.ErrorMessage}"
                    //+ $"[li] [b]Error FailingStatement: [/b]{sqlOperationResult.FailingStatement}"
                   + $"[br 18] [b]Exception: [/b]{sqlOperationResult.Exception}",
                Solution = "Mail to saul",
            };
            return dialog.BuildAndShowDialog();
        }

        public static void TimelapseNeedsToShutDownAsSQLErrorDialog(Window owner, bool? isDDBfile=null, string message="", string filePath="", SqlOperationResult sqlResult=null, SqlFailureKindEnum failureKind = SqlFailureKindEnum.Write)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            // During an atomic database update, the failure instead rolls back the whole update, which then reports it.
            // This check must come before marshalling to the UI thread, as the atomic scope belongs to the calling code.
            if (SQLiteWrapper.IsInAtomicScope)
            {
                AppLog.Warning($"TimelapseNeedsToShutDownAsSQLErrorDialog: not shown, as the failure rolls back the atomic update in progress. Context: {message}");
                SQLiteWrapper.RecordFailureInAtomicScope(sqlResult ?? SqlOperationResult.Fail(message));
                return;
            }
            if (!owner.Dispatcher.CheckAccess())
            {
                owner.Dispatcher.Invoke(() => TimelapseNeedsToShutDownAsSQLErrorDialog(owner, isDDBfile, message, filePath, sqlResult, failureKind));
                return;
            }
            if (Interlocked.CompareExchange(ref _shutdownDialogShown, 1, 0) != 0) return;

            bool isRead = failureKind == SqlFailureKindEnum.Read;
            // Running out of memory (e.g., selecting a very large image set on a PC with little memory) is reported by the database code
            // as a failed read or write, but has nothing to do with the database, so it gets its own explanation below
            bool isOutOfMemory = false;
            for (Exception e = sqlResult?.Exception; e != null; e = e.InnerException)
            {
                // This includes InsufficientMemoryException, which derives from OutOfMemoryException
                isOutOfMemory |= e is OutOfMemoryException;
            }
            string typeOfFile = isDDBfile.HasValue ? (isDDBfile.Value ? "data (.ddb) file" : "template (.tdb) file") : "database file";
            string logMessage = isOutOfMemory
                ? "TimelapseNeedsToShutDownAsSQLErrorDialog: Timelapse is shutting down as it ran out of memory."
                : $"TimelapseNeedsToShutDownAsSQLErrorDialog: Timelapse is shutting down due to a {(isRead ? "read" : "write")} error on the {typeOfFile}.";
            if (!string.IsNullOrEmpty(filePath)) logMessage += $" File: '{filePath}'.";
            if (!string.IsNullOrEmpty(message)) logMessage += $" Context: {message}.";
            if (!string.IsNullOrEmpty(sqlResult?.ErrorMessage)) logMessage += $" DB error: {sqlResult.ErrorMessage}.";
            if (!string.IsNullOrEmpty(sqlResult?.FailingStatement)) logMessage += $" SQL: {sqlResult.FailingStatement}.";
            if (sqlResult?.Exception != null) AppLog.Error(logMessage, sqlResult.Exception);
            else AppLog.Error(logMessage);
            var dialog = new FormattedDialog(MessageBoxButtonType.OK)
            {
                Owner = owner,
                DialogTitle = isRead
                    ? "Timelapse needs to shut down - Issue reading data."
                    : "Timelapse needs to shut down - Issue writing data.",
                Icon = DialogIconType.Error,
                Problem = isRead
                    ? "Timelapse tried to read data from your database, but an error occurred." +
                      (string.IsNullOrWhiteSpace(message) ? string.Empty : $"[br][b]Operation:[/b] {message}")
                    : $"Timelapse tried to write data to the Timelapse {typeOfFile}, but couldn't. Shutting down is a precaution against data loss.",
                Reason = "This can happen if:" +
                         "[li] a fileserver, network or OneDrive glitch temporarily blocked access to the file," +
                         "[li] the database file was temporarily locked by another process," +
                         "[li] the file is no longer available(e.g., deleted, a disconnected removable drive, etc).",
                Result = isRead
                    ? "The operation that just completed may have returned incomplete or inaccurate data." +
                      "[br]No data was modified, but Timelapse is shutting down as a precaution rather than continuing to display possibly-incomplete information."
                    : "Timelapse will pre-emptively shut down." +
                      "[br]You should not suffer any data loss except, perhaps, the very last operation.",
                Solution = "[ni] [e]Restart Timelapse[/e]. This may be a temporary issue, where you can pick up where you left off. " +
                          $"[ni] [e]If the problem persists,[/e] see Hint and {emailSaulForHelp}. ",
                Hint = $"If this happens frequently, workarounds and detailed explanation can be found at  [link:{Constant.ExternalLinks.TimelapseProblemsWritingDataFAQPage}|Timelapse Problems Writing Data FAQ page]."

            };
            if (isOutOfMemory)
            {
                dialog.DialogTitle = "Timelapse needs to shut down - Not enough memory.";
                dialog.Problem = "Timelapse ran out of memory while working with your image set." +
                                 (string.IsNullOrWhiteSpace(message) ? string.Empty : $"[br][b]Operation:[/b] {message}");
                dialog.Reason = "Timelapse keeps the data of all the files in the current selection in memory. " +
                                "With a very large image set, the computer may not have enough memory free, especially while files are being reselected, " +
                                "which briefly needs extra memory.";
                dialog.Result = "Timelapse will shut down, as the operation could not be completed." +
                                "[br]Your data is not affected: running out of memory doesn't change your database.";
                dialog.Solution = "[ni] [e]Close other programs[/e] to free memory, then restart Timelapse." +
                                  "[ni] [e]Work with a smaller selection,[/e] e.g., one folder at a time ([e]Select > All files in a folder and its subfolders[/e]), rather than all files." +
                                  "[ni] [e]Consider a computer with more memory[/e] for very large image sets." +
                                  $"[ni] [e]If the problem persists,[/e] {emailSaulForHelp}.";
                dialog.Hint = string.Empty;
            }
            else if (false == string.IsNullOrWhiteSpace(message))
            {
                dialog.Solution += $" Include this information in the email: [e]{message}[/e]";
            }
            if (sqlResult?.Exception != null)
            {
                dialog.Details = $"[b]Error message:[/b] {sqlResult.ErrorMessage}" +
                                 $"[br][b]Exception:[/b] {sqlResult.Exception.Message}";
            }
            // "Restart Timelapse" via ExtraButton — closes the dialog without setting DialogResult (returns null)
            dialog.ExtraButton.Content = "Restart Timelapse";
            dialog.ExtraButton.Width = double.NaN;
            dialog.ExtraButton.Padding = new Thickness(10, 0, 10, 0);
            dialog.ExtraButton.Visibility = Visibility.Visible;
            dialog.ExtraButton.Click += (_, _) => dialog.Close();

            // Rename OK to "Shutdown without Restarting" — remains the default (Enter key) action
            dialog.OkButton.Content = "Shutdown without Restarting";
            dialog.OkButton.Width = double.NaN;
            dialog.OkButton.Padding = new Thickness(10, 0, 10, 0);

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            bool? result = dialog.BuildAndShowDialog();

            if (result != true)
            {
                // User chose Restart (or closed the dialog without an explicit choice) — launch a
                // new instance before shutting down, passing the current file path so Timelapse
                // reopens where it left off.
                LaunchNewTimelapseInstance(filePath);
            }
            Application.Current.Shutdown();
        }

        // Launches a new Timelapse process, passing filePath (if provided) as an argument so it
        // can reopen where the user left off. Does not itself shut down the current instance —
        // callers that intend to replace this process must call Application.Current.Shutdown()
        // themselves afterward.
        private static void LaunchNewTimelapseInstance(string filePath)
        {
            string processPath = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrEmpty(processPath))
            {
                return;
            }
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = processPath, UseShellExecute = true };
            if (!string.IsNullOrEmpty(filePath))
            {
                psi.ArgumentList.Add(filePath);
            }
            System.Diagnostics.Process.Start(psi);
        }
        #endregion

        #region TimelapseOperationRetryDialog
        // Shown when a write/repair operation fails after its own automatic short retry budget
        // (~2.5s, inside Database.Update/ExecuteNonQueryWithRollback) has already been exhausted.
        // Offers a manual retry, a restart (mirroring TimelapseNeedsToShutDownAsSQLErrorDialog's
        // own Restart option), or an explicit shut-down, before the caller falls back to the fatal
        // dialog.
        //
        // Return value contract:
        //   true  - user clicked Retry. Caller should retry the operation once.
        //   false - user explicitly clicked "Shut Down Timelapse". Caller should proceed to the
        //           fatal dialog exactly as if the manual retry had also failed.
        //   null  - user clicked "Restart Timelapse", OR closed the dialog without an explicit
        //           choice (mirrors TimelapseNeedsToShutDownAsSQLErrorDialog's own convention,
        //           where any non-explicit outcome restarts rather than silently giving up). A new
        //           Timelapse instance has already been launched and this one is already shutting
        //           down - the caller must NOT show the fatal dialog or do anything further, and
        //           should return immediately.
        public static bool? TimelapseOperationRetryDialog(Window owner, string operationDescription, SqlOperationResult result, string filePath)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            // During an atomic database update, the failure instead rolls back the whole update, which then reports it.
            // Returning null tells the caller to stop at once.
            if (SQLiteWrapper.IsInAtomicScope)
            {
                AppLog.Warning($"TimelapseOperationRetryDialog: not shown, as the failure rolls back the atomic update in progress. Operation: {operationDescription}");
                SQLiteWrapper.RecordFailureInAtomicScope(result ?? SqlOperationResult.Fail(operationDescription));
                return null;
            }
            // Some callers of this dialog run on a background thread (e.g. bulk file updates
            // wrapped in Task.Run) rather than the UI thread. Self-marshal via the owner's
            // Dispatcher so it's always safe to call from any thread, mirroring the same guard
            // already used by TimelapseNeedsToShutDownAsSQLErrorDialog.
            if (!owner.Dispatcher.CheckAccess())
            {
                return owner.Dispatcher.Invoke(() => TimelapseOperationRetryDialog(owner, operationDescription, result, filePath));
            }

            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Warning: Issue Writing Data",
                Icon = DialogIconType.Warning,
                Problem = $"Timelapse tried to {operationDescription}, but an error occurred.",
                Reason = "This can happen if:" +
                         "[li] a fileserver, network or OneDrive glitch temporarily blocked access to the file," +
                         "[li] the database file was temporarily locked by another process," +
                         "[li] the file is  no longer available (e.g., deleted, a disconnected removable drive, etc).",
                Result = "Timelapse retried writing your last operation a few times without success." +
                         "[li]You should not suffer any data loss except, perhaps, the very last operation.",
                Solution = "[ni] [e]Retry[/e] to try the operation again (worth doing at least once as this may be a temporary glitch)." +
                           "[ni] [e]Restart Timelapse[/e], where you can pick up where you left off." +
                           "[ni] [e]Shut Down Timelapse[/e] if you'd rather not continue." +
                          $"[ni] [e]If the problem persists,[/e] see Hint and {emailSaulForHelp}. Include the text in the Details section.",
                Hint = $"If this happens frequently, workarounds and detailed explanation can be found at [link:{Constant.ExternalLinks.TimelapseProblemsWritingDataFAQPage}|Timelapse Problems Writing Data FAQ page]."
            };
            if (result?.Exception != null)
            {
                dialog.Details = $"[b]Error message:[/b] {result.ErrorMessage}" +
                                 $"[br][b]Exception:[/b] {result.Exception.Message}";
            }
            dialog.OkButton.Content = "Retry";
            dialog.CancelButton.Content = "Shut Down Timelapse";
            dialog.CancelButton.Width = double.NaN;
            dialog.CancelButton.Padding = new Thickness(10, 0, 10, 0);

            // "Restart Timelapse" via ExtraButton. Note: despite what
            // TimelapseNeedsToShutDownAsSQLErrorDialog's own comment claims, calling Close()
            // without setting DialogResult does NOT make ShowDialog() return null in this WPF
            // runtime - it returns false, indistinguishable from an explicit Cancel/"Shut Down"
            // click. (That dialog gets away with the wrong assumption only because its own logic,
            // "if (result != true)", treats false and null identically either way.) Since this
            // dialog needs a real three-way distinction, track the Restart choice with an explicit
            // out-of-band flag instead of trusting the dialog's raw return value.
            bool restartChosen = false;
            dialog.ExtraButton.Content = "Restart Timelapse";
            dialog.ExtraButton.Width = double.NaN;
            dialog.ExtraButton.Padding = new Thickness(10, 0, 10, 0);
            dialog.ExtraButton.Visibility = Visibility.Visible;
            dialog.ExtraButton.Click += (_, _) =>
            {
                restartChosen = true;
                dialog.Close();
            };

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            bool? dialogResult = dialog.BuildAndShowDialog();

            if (restartChosen)
            {
                // Launch a new instance now and shut this one down, exactly as the fatal dialog
                // would. Always return null here, regardless of what the underlying ShowDialog()
                // call produced, so callers can rely on the documented true/false/null contract.
                LaunchNewTimelapseInstance(filePath);
                Application.Current.Shutdown();
                return null;
            }

            return dialogResult;
        }
        #endregion

        #region TemplateUpdateFailedDialog
        // Shown when updating a .ddb to match a changed template failed, where the update was rolled back
        // so the file is exactly as it was. Returns the user's choice; closing the dialog counts as Cancel.
        public static TemplateUpdateFailedChoiceEnum TemplateUpdateFailedDialog(Window owner, string filePath, SqlOperationResult result)
        {
            ThrowIf.IsNullArgument(owner, nameof(owner));
            if (!owner.Dispatcher.CheckAccess())
            {
                return owner.Dispatcher.Invoke(() => TemplateUpdateFailedDialog(owner, filePath, result));
            }

            Mouse.OverrideCursor = null;
            var dialog = new FormattedDialog()
            {
                Owner = owner,
                DialogTitle = "Your data file could not be updated to match the changed template",
                Icon = DialogIconType.Warning,
                Problem = $"Timelapse tried to update your data file to match the changed template, but an error occurred.[br][b]Nothing was changed:[/b] your data file is exactly as it was before.",
                Reason = "This can happen if:" +
                         "[li] a fileserver, network or OneDrive glitch temporarily blocked access to the file," +
                         "[li] another program (or another Timelapse user) is using the data file," +
                         "[li] the file is no longer available (e.g., deleted, a disconnected removable drive, etc).",
                Solution = "[ni] [e]Try again[/e] to repeat the update with the same choices you just made (worth doing at least once, as this may be a temporary glitch)." +
                           "[ni] [e]Use original template[/e] to open your data file without updating it, using the template stored in it." +
                           "[ni] [e]Cancel[/e] to stop opening this data file." +
                           $"[ni] [e]If the problem persists,[/e] see Hint and {emailSaulForHelp}. Include the text in the Details section.",
                Hint = "Until Timelapse has reopened your data file, don't move, copy or delete it, or any file next to it whose name ends with '-journal'." +
                       $"[br]If this happens frequently, workarounds and detailed explanation can be found at [link:{Constant.ExternalLinks.TimelapseProblemsWritingDataFAQPage}|Timelapse Problems Writing Data FAQ page]."
            };
            if (result != null)
            {
                dialog.Details = $"[b]File:[/b] {filePath}" +
                                 $"[br][b]Error message:[/b] {result.ErrorMessage}" +
                                 (result.Exception != null ? $"[br][b]Exception:[/b] {result.Exception.Message}" : string.Empty);
            }
            dialog.OkButton.Content = "Try again";
            dialog.OkButton.Width = double.NaN;
            dialog.OkButton.Padding = new Thickness(10, 0, 10, 0);
            dialog.CancelButton.Content = "Cancel";

            // As noted in TimelapseOperationRetryDialog, closing the dialog via the ExtraButton returns false
            // (the same as Cancel), so that choice is tracked with a flag.
            bool useOriginalTemplateChosen = false;
            dialog.ExtraButton.Content = "Use original template";
            dialog.ExtraButton.Width = double.NaN;
            dialog.ExtraButton.Padding = new Thickness(10, 0, 10, 0);
            dialog.ExtraButton.Visibility = Visibility.Visible;
            dialog.ExtraButton.Click += (_, _) =>
            {
                useOriginalTemplateChosen = true;
                dialog.Close();
            };

            FormattedDialogHelper.SetupStaticReferenceResolver(dialog);
            bool? dialogResult = dialog.BuildAndShowDialog();
            if (useOriginalTemplateChosen)
            {
                return TemplateUpdateFailedChoiceEnum.UseOriginalTemplate;
            }
            return dialogResult == true ? TemplateUpdateFailedChoiceEnum.TryAgain : TemplateUpdateFailedChoiceEnum.Cancel;
        }
        #endregion
    }

}

