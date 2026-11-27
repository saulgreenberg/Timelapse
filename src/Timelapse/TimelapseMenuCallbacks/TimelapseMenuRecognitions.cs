using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.ControlsDataEntry;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.Recognition;
using Timelapse.Util;
using Path = System.IO.Path;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    public partial class TimelapseWindow
    {
        #region Recognitions Submenu Opening 
        private void MenuItemRecognitions_SubmenuOpening(object sender, RoutedEventArgs e)
        {
            FilePlayer_Stop(); // In case the FilePlayer is going
            bool detectionsExist = false;
            if (DataHandler?.FileDatabase != null)
            {
                detectionsExist = DataHandler.FileDatabase.DetectionsExists();
            }
            // Enable / disable various menu items depending on whether we are looking at the single image view or overview
            MenuItemPopulateWithRecognitions.IsEnabled = detectionsExist;
            MenuItemPopulateWithDetectionCounts.IsEnabled = detectionsExist;
            MenuItemPopulateWithDetectionCategory.IsEnabled = detectionsExist;
            // Only available when the recognition data has classification categories
            MenuItemPopulateWithClassificationCategory.IsEnabled = detectionsExist && DataHandler.FileDatabase.ClassificationCategoriesExist();
            MenuItemPopulateWithBoundingBoxCoordinates.IsEnabled = detectionsExist;
            MenuItemPopulateWithRecognitinoData.IsEnabled = detectionsExist;
            MenuBoundingBoxSetOptions.IsEnabled = detectionsExist;
        }
        #endregion

        #region Populate a data field with detection counts
        private void MenuItemPopulateDataFieldWithDetectionCounts_Click(object sender, RoutedEventArgs e)
        {
            if (DataHandler?.FileDatabase?.Database != null && DataHandler.FileDatabase.DetectionsExists())
            {
                // Warn the user that they are currently in a selection displaying only a subset of files, and make sure they want to continue.
                if (Dialogs.MaybePromptToApplyOperationOnSelectionDialog(this, DataHandler.FileDatabase, State.SuppressSelectedPopulateFieldFromMetadataPrompt,
                        "Populate a data field with Detection counts...",
                        optOut => { State.SuppressSelectedPopulateFieldFromMetadataPrompt = optOut; }))
                {

                    PopulateFieldWithDetectionCounts dialog = new(this, DataHandler.FileDatabase);
                    if (true == dialog.ShowDialog())
                    {
                        FileShow(DataHandler.ImageCache.CurrentRow, true);
                    }
                }
            }
        }
        #endregion

        #region Populate a data field with the detection category
        private void MenuItemPopulateDataFieldWithDetectionCategory_Click(object sender, RoutedEventArgs e)
        {
            if (DataHandler?.FileDatabase?.Database != null && DataHandler.FileDatabase.DetectionsExists())
            {
                // Warn the user that they are currently in a selection displaying only a subset of files, and make sure they want to continue.
                if (Dialogs.MaybePromptToApplyOperationOnSelectionDialog(this, DataHandler.FileDatabase, State.SuppressSelectedPopulateFieldFromMetadataPrompt,
                        "Populate a data field with the Detection category...",
                        optOut => { State.SuppressSelectedPopulateFieldFromMetadataPrompt = optOut; }))
                {
                    PopulateFieldWithDetectionCategory dialog = new(this, DataHandler.FileDatabase);
                    if (true == dialog.ShowDialog())
                    {
                        FileShow(DataHandler.ImageCache.CurrentRow, true);
                    }
                }
            }
        }
        #endregion

        #region Populate a data field with the classification category
        private void MenuItemPopulateDataFieldWithClassificationCategory_Click(object sender, RoutedEventArgs e)
        {
            if (DataHandler?.FileDatabase?.Database != null && DataHandler.FileDatabase.ClassificationCategoriesExist())
            {
                // Warn the user that they are currently in a selection displaying only a subset of files, and make sure they want to continue.
                if (Dialogs.MaybePromptToApplyOperationOnSelectionDialog(this, DataHandler.FileDatabase, State.SuppressSelectedPopulateFieldFromMetadataPrompt,
                        "Populate a data field with the Classification category...",
                        optOut => { State.SuppressSelectedPopulateFieldFromMetadataPrompt = optOut; }))
                {
                    PopulateFieldWithClassificationCategory dialog = new(this, DataHandler.FileDatabase);
                    if (true == dialog.ShowDialog())
                    {
                        FileShow(DataHandler.ImageCache.CurrentRow, true);
                    }
                }
            }
        }
        #endregion

        #region Populate a data field with the bounding box coordinates
        private void MenuItemPopulateDataFieldWithBoundingBoxCoordinates_Click(object sender, RoutedEventArgs e)
        {
            if (DataHandler?.FileDatabase?.Database != null && DataHandler.FileDatabase.DetectionsExists())
            {
                // Warn the user that they are currently in a selection displaying only a subset of files, and make sure they want to continue.
                if (Dialogs.MaybePromptToApplyOperationOnSelectionDialog(this, DataHandler.FileDatabase, State.SuppressSelectedPopulateFieldFromMetadataPrompt,
                        "Populate a data field with the Bounding box coordinates...",
                        optOut => { State.SuppressSelectedPopulateFieldFromMetadataPrompt = optOut; }))
                {
                    PopulateFieldWithBoundingBoxCoordinates dialog = new(this, DataHandler.FileDatabase);
                    if (true == dialog.ShowDialog())
                    {
                        FileShow(DataHandler.ImageCache.CurrentRow, true);
                    }
                }
            }
        }
        #endregion

        #region Populate a data field with recognition data

        private void MenuItemPopulateDataFieldWithRecognitionData_Click(object sender, RoutedEventArgs e)
        {
            if (DataHandler?.FileDatabase?.Database != null && DataHandler.FileDatabase.DetectionsExists())
            {
                // Warn the user that they are currently in a selection displaying only a subset of files, and make sure they want to continue.
                if (Dialogs.MaybePromptToApplyOperationOnSelectionDialog(this, DataHandler.FileDatabase,
                        State.SuppressSelectedPopulateFieldFromMetadataPrompt,
                        "Populate a data field with Recognition data...",
                        optOut => { State.SuppressSelectedPopulateFieldFromMetadataPrompt = optOut; }))
                {

                    PopulateFieldWithRecognitionData dialog = new(this, DataHandler.FileDatabase);
                    if (true == dialog.ShowDialog())
                    {
                        FileShow(DataHandler.ImageCache.CurrentRow, true);
                    }
                }
            }
        }

        // Add the given items to a FixedChoice field's menu, in both the template (.tdb) and the data (.ddb) files' template tables,
        // and refresh that field's data entry menu so it shows them.
        // The two files' choice lists are each checked before anything is changed; returns false (changing nothing) if either can't be read.
        public bool TryAddChoicesToTemplate(string dataLabel, List<string> itemsToAdd)
        {
            ControlRow ddbControl = DataHandler?.FileDatabase?.GetControlFromControls(dataLabel);
            ControlRow tdbControl = templateDatabase?.GetControlFromControls(dataLabel);
            if (ddbControl?.Type != Constant.Control.FixedChoice || tdbControl?.Type != Constant.Control.FixedChoice)
            {
                return false;
            }

            // Check the structure of each List: it should be a json choice list, or empty.
            // A non-empty List that doesn't read as one (e.g., an old or corrupted format) is left alone.
            Choices ddbChoices = Choices.ChoicesFromJson(ddbControl.List);
            Choices tdbChoices = Choices.ChoicesFromJson(tdbControl.List);
            if ((false == string.IsNullOrWhiteSpace(ddbControl.List) && ddbChoices.ChoiceList.Count == 0) ||
                (false == string.IsNullOrWhiteSpace(tdbControl.List) && tdbChoices.ChoiceList.Count == 0))
            {
                return false;
            }

            // Update the template file's control, then the data file's control
            bool isTemplateChanged = false;
            if (tdbChoices.AddChoices(itemsToAdd) > 0)
            {
                tdbControl.List = tdbChoices.GetAsJson;
                templateDatabase.SyncControlToDatabase(tdbControl);
                isTemplateChanged = true;
            }
            if (ddbChoices.AddChoices(itemsToAdd) > 0)
            {
                ddbControl.List = ddbChoices.GetAsJson;
                DataHandler.FileDatabase.SyncControlToDatabase(ddbControl);
                isTemplateChanged = true;
            }
            if (isTemplateChanged)
            {
                // As for other template changes, earlier edits can no longer be undone: e.g., undoing a check-in would put back the data file's
                // template without these choices, while the template file keeps them. The populate that follows is still undoable.
                DataHandler.FileDatabase.UndoHistory.Clear("Choices were added to the template");
            }

            // Syncing reloads the data file's controls, so refresh using the reloaded control:
            // the file table column that knows the valid choices, the data entry menu, and the Custom Select menu
            ControlRow updatedControl = DataHandler.FileDatabase.GetControlFromControls(dataLabel) ?? ddbControl;
            DataHandler.FileDatabase.CustomSelection?.RefreshChoiceList(updatedControl);
            FileTableColumn column = FileTableColumn.CreateColumnMatchingControlRowsType(updatedControl);
            if (column != null)
            {
                DataHandler.FileDatabase.FileTableColumnsByDataLabel[dataLabel] = column;
            }
            if (DataEntryControls?.ControlsByDataLabelForExport.TryGetValue(dataLabel, out DataEntryControl dataEntryControl) == true &&
                dataEntryControl is DataEntryChoice dataEntryChoice)
            {
                dataEntryChoice.SetMenuItems(updatedControl);
            }
            return true;
        }
        #endregion

        #region Set BoundingBox options
        private void MenuBoundingBoxSetOptions_Click(object sender, RoutedEventArgs e)
        {
            if (DataHandler?.FileDatabase?.Database != null && DataHandler.FileDatabase.DetectionsExists())
            {
                RecognitionOptionsForBoundingBox dialog = new(this, State);
                if (true == dialog.ShowDialog())
                {
                    FileShow(DataHandler.ImageCache.CurrentRow, true);
                }
            }
        }
        #endregion

        #region Import recognition data
        private async void MenuItemImportRecognitionData_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await MenuItemImportRecognitionData_ClickAsync();
            }
            catch (Exception ex)
            {
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task MenuItemImportRecognitionData_ClickAsync()
        {
            //
            // 1. Get the Json file from the user
            //
            string jsonFileName = File.RecognitionJsonDataFileName;
            if (false == Dialogs.TryGetFileFromUserUsingOpenFileDialog(
                    "Select a .json file that contains the recognition data. It will be merged into the current image set",
                    Path.Combine(DataHandler.FileDatabase.RootPathToImages, jsonFileName),
                    String.Format("JSon files (*{0})|*{0}", File.JsonFileExtension),
                    File.JsonFileExtension,
                    out string jsonFilePath))
            {
                return;
            }

            bool userSaidImportFileAnyways = false;
            // Check if the file name is image_recognitions.json; if so, warn the user that this file was likely created outside of Timelapse
            if (Path.GetFileName(jsonFilePath) == "image_recognition_file.json")
            {
                if (false == Dialogs.MenuFileRecognitionsLikelyFromExternallyRunAddaxAIDialog(this))
                {
                    return;
                }

                userSaidImportFileAnyways = true;
            }

            //
            // 2. Read recognitions from the Json file.
            //    Note that this has its own progress handler
            // Reset (rather than just show) the busy indicator, as it also gives a cancellation source that hasn't been cancelled.
            // Otherwise a Cancel in an earlier dialog could leave it cancelled, stopping the import at its first read with no message.
            BusyCancelIndicator.Reset(true);
            using Recognizer jsonRecognitions = await DataHandler.FileDatabase.JsonDeserializeRecognizerFileAsync(jsonFilePath).ConfigureAwait(true);
            if (jsonRecognitions == null)
            {
                // Abort. The json file could not be read.
                Dialogs.MenuFileRecognizersDataCouldNotBeReadDialog(this);
                BusyCancelIndicator.Reset(false);
                return;
            }

            if (false == userSaidImportFileAnyways)
            {
                RecognitionJsonCompatability recognitionCompatability = jsonRecognitions.IsRecognitionTimelapseCompatible();
                if (recognitionCompatability == RecognitionJsonCompatability.AddaxAILikelyRanOutsideOfTimelapse)
                {
                    if (false == Dialogs.MenuFileRecognitionsLikelyFromExternallyRunAddaxAIDialog(this))
                    {
                        BusyCancelIndicator.Reset(false);
                        return;
                    }
                }
                else if (recognitionCompatability == RecognitionJsonCompatability.CategoriesContainDuplicates)
                {
                    // The recognition file may contain duplicate category names for either or both detection and classification categories (albeit rare).
                    // This can make Timelapse crash, as its expects categories to have distinct names. If duplicates do exists, the user
                    // will be given the option to resolve those duplicates by merging each duplicate set into a sngle distinct category.
                    // For example, if GrizzlyBear and BlackBear were two distinct categories with different classification IDs (e.g., 5,7) but labelled as 'bear',
                    // the 2nd would be removed (7), and all image classifications with the 7 ID would be changed to 5.
                    if (false == Dialogs.MenuFileRecognitionsContainDuplicateCategoriesDialog(this, jsonRecognitions.DetectionDuplicates, jsonRecognitions.ClassificationDuplicates))
                    {
                        BusyCancelIndicator.Reset(false);
                        return;
                    }
                    // The user said resolve the duplicate categories by merging each dupicate set into a single distinct category
                    jsonRecognitions.ResolveDuplicateCategories();
                }
            }
            if (jsonRecognitions.info == null)
            {
                // A null info signals that the operation was cancelled. 
                BusyCancelIndicator.Reset(false);
                return;
            }

            // The json file is now successfuly read into the jsonRecognitions structure

            //
            // Set up a progress handler that will update the progress bar for the remaining operations
            //
            Progress<ProgressBarArguments> progressHandlerArgs = new(value =>
            {
                // Update the progress bar
                FileDatabase.UpdateProgressBar(GlobalReferences.BusyCancelIndicator, value.PercentDone, value.Message, value.IsCancelEnabled, value.IsIndeterminate);
            });
            IProgress<ProgressBarArguments> progress = progressHandlerArgs;


            //
            // 3. See if we need to adjust the folder path.
            //    Conditions:
            //    - json recognizer file was found in a sub-folder somewhere under the root folder
            //    - json recognizer's image paths do not have the sub-folder prefix
            //    - at least one file is found that matches a path comprising and added sub-folder prefix
            string subFolderPrefix = RecognitionUtilities.GetRecognizersFileSubfolderPathIfAny(DataHandler.FileDatabase.RootPathToImages, jsonFilePath);
            if (false == string.IsNullOrEmpty(subFolderPrefix))
            {
                RecognizerPathTestResults resultRecognizerPathTest = await RecognitionUtilities.IsRecognizersFilePathsLikelyRelativeToTheSubfolder(jsonRecognitions, DataHandler.FileDatabase.RootPathToImages, subFolderPrefix, progress, GlobalReferences.CancelTokenSource);

                // If the operation was cancelled, abort.
                if (resultRecognizerPathTest == RecognizerPathTestResults.Cancelled)
                {
                    BusyCancelIndicator.Reset(false);
                    return;
                }

                if (resultRecognizerPathTest == RecognizerPathTestResults.PathsRelativeToSubFolder)
                {


                    // Automatically add the prefix, so do so.
                    if (CancelStatusEnum.Cancelled == await RecognitionUtilities.RecognitionsAddPrefixToFilePaths(jsonRecognitions, subFolderPrefix, progress, GlobalReferences.CancelTokenSource))
                    {
                        BusyCancelIndicator.Reset(false);
                        return;
                    }
                }
                else if (resultRecognizerPathTest == RecognizerPathTestResults.NoMatchToExistingFiles)
                {
                    string sampleFile = jsonRecognitions.images.Count == 0 ? string.Empty : jsonRecognitions.images[0].file;
                    if (false == Dialogs.RecognizerNoMatchToExistingFiles(this, sampleFile))
                    {
                        // The user decided to abort the operation 
                        BusyCancelIndicator.Reset(false);
                        return;
                    }
                }
            }
            else
            {
                // Likely outside the root folder. Check the paths again, and generate an error message if needed
                RecognizerPathTestResults resultRecognizerPathTest = await RecognitionUtilities.IsRecognizersFilePathsLikelyRelativeToTheSubfolder(jsonRecognitions, DataHandler.FileDatabase.RootPathToImages, subFolderPrefix, progress, GlobalReferences.CancelTokenSource);

                // If the operation was cancelled, abort.
                if (resultRecognizerPathTest == RecognizerPathTestResults.Cancelled)
                {
                    BusyCancelIndicator.Reset(false);
                    return;
                }

                if (resultRecognizerPathTest == RecognizerPathTestResults.NoMatchToExistingFiles)
                {
                    string sampleFile = jsonRecognitions.images.Count == 0 ? string.Empty : jsonRecognitions.images[0].file;
                    if (false == Dialogs.RecognizerNoMatchToExistingFiles(this, sampleFile))
                    {
                        // The user decided to abort the operation 
                        BusyCancelIndicator.Reset(false);
                        return;
                    }
                }
                // else resultRecognizerPathTest == RecognizerPathTestResults.NoMatchToExistingFiles
            }
            // The  recognition file is ready to go (and paths repaired if required)

            //
            // 4. Populate the database with the new recognition data found in the jsonRecognitions
            //
            List<string> foldersInDBListButNotInJSon = [];
            List<string> foldersInJsonButNotInDB = [];
            List<string> foldersInBoth = [];

            RecognizerImportResultEnum result = await DataHandler.FileDatabase.PopulateRecognitionTablesFromRecognizerAsync(jsonRecognitions, foldersInDBListButNotInJSon, foldersInJsonButNotInDB, foldersInBoth, true, progress, GlobalReferences.CancelTokenSource);
            if (result == RecognizerImportResultEnum.Cancelled)
            {
                BusyCancelIndicator.Reset(false);
                return;
            }
            if (SqlErrorState.HasError)
            {
                SQLiteWrapper.ResetAllReadErrorState();
            }

            //
            // 5. Reset various recognition settings as needed and refresh the display
            //
            if (result == RecognizerImportResultEnum.Success)
            {
                // Only reset these if we actually imported some detections, as otherwise nothing has changed.
                GlobalReferences.DetectionsExists = DataHandler.FileDatabase.DetectionsExists();
                if (DataHandler?.FileDatabase?.CustomSelection?.RecognitionSelections != null)
                {
                    DataHandler.FileDatabase.CustomSelection.RecognitionSelections.DetectionConfidenceLowerForUI = -1; // this forces it to use the default in the new JSON
                }
                // Reset the BoundingBox threshold to its new values.
                State.BoundingBoxDisplayThresholdResetToDefault();
                await FilesSelectAndShowAsync().ConfigureAwait(true);
            }

            // Hide the Busy indicator
            BusyCancelIndicator.Reset(false);

            //
            // 6. Check for incompatible detections (and delete old recognition data if needed) and/or Report the status.
            //
            if (result == RecognizerImportResultEnum.IncompatibleDetectionCategories
                || result == RecognizerImportResultEnum.IncompatibleClassificationCategories)
            {
                RecognitionsDeleteOldData messageBox = new(this, result);
                if (true == messageBox.ShowDialog())
                {
                    if (DataHandler?.FileDatabase == null)
                    {
                        //Shouldn't happen
                        TracePrint.NullException(nameof(DataHandler.FileDatabase));
                        return;
                    }
                    // Try again by deleting the old recognition data 
                    result = await DataHandler.FileDatabase.PopulateRecognitionTablesFromRecognizerAsync(jsonRecognitions, foldersInDBListButNotInJSon, foldersInJsonButNotInDB, foldersInBoth, false, progress, GlobalReferences.CancelTokenSource);
                    if (result == RecognizerImportResultEnum.Cancelled)
                    {
                        BusyCancelIndicator.Reset(false);
                    }
                }
                else
                {
                    // Cancelled
                    return;
                }
            }
            else if (result == RecognizerImportResultEnum.JsonFileCouldNotBeRead)
            {
                Dialogs.MenuFileRecognitionsFailedImportedDialog(this, result);
                return;
            }

            string details = ComposeFolderDetails(foldersInDBListButNotInJSon, foldersInJsonButNotInDB, foldersInBoth);
            if (result != RecognizerImportResultEnum.Success)
            {
                // No matching folders in the DB and the recognizer file
                Dialogs.MenuFileRecognitionDataNotImportedDialog(this, details);
            }
            else if (foldersInDBListButNotInJSon.Count > 0)
            {
                // Some folders missing - show which folder paths in the DB are not in the recognizer file
                // Trim the uneeded path from the jsonFilePath
                string trimmedJsonPath = null == DataHandler?.FileDatabase?.RootPathToImages
                    ? jsonFilePath
                    : Path.GetDirectoryName(jsonFilePath[(DataHandler.FileDatabase.RootPathToImages.Length + 1)..]);
                Dialogs.MenuFileRecognitionDataImportedOnlyForSomeFoldersDialog(this, trimmedJsonPath, details);
            }
            else
            {
                // Detections successfully imported message
                Dialogs.MenuFileRecognitionsSuccessfulyImportedDialog(this, details, jsonRecognitions.info.summary_report);
            }
        }


        // Return a string that will be included in the message box invoked above that details the match (or mismatch) between the image set folder and recognition data folders
        private static string ComposeFolderDetails(List<string> foldersInDBListButNotInJSon, List<string> foldersInJsonButNotInDB, List<string> foldersInBoth)
        {
            string folderDetails = string.Empty;
            if (foldersInDBListButNotInJSon.Count == 0 && foldersInJsonButNotInDB.Count == 0)
            {
                // All folders match, so don't show any details.
                return folderDetails;
            }

            folderDetails += "For the folders included in the Timelapse data (.ddb) file, this is what happened." + Environment.NewLine;

            // At this point, there is a mismatch, so we should show something.
            if (foldersInBoth.Count > 0)
            {
                folderDetails += "- Recognitions were updated for some/all images in these folders:";
                foreach (string folder in foldersInBoth)
                {
                    folderDetails += Environment.NewLine + "    \u2022 " + folder.TrimEnd('\\');
                }
                folderDetails += Environment.NewLine;
            }

            if (foldersInDBListButNotInJSon.Count > 0)
            {
                folderDetails += "- No recognitions were updated for images in these folders, as none are mentioned in the recognition file:";
                foreach (string folder in foldersInDBListButNotInJSon)
                {
                    folderDetails += Environment.NewLine + "    \u2022 " + folder.TrimEnd('\\');
                }
                folderDetails += Environment.NewLine;
            }

            if (foldersInJsonButNotInDB.Count > 0)
            {
                folderDetails += "- While the recognition file included images in these folders, they were skipped over " + Environment.NewLine;
                folderDetails += "   as their folder paths did not match any Relative Paths in the Timelapse database.";
                foreach (string folder in foldersInJsonButNotInDB)
                {
                    folderDetails += Environment.NewLine + "    \u2022 " + folder.TrimEnd('\\');
                }
            }
            return folderDetails;
        }
        #endregion

        #region AddaxAI menu items
        // Result of locating an AddaxAI/EcoAssist installation.
        private readonly struct AddaxAILocation(string executablePath, bool isRegistryExecutable)
        {
            public string ExecutablePath { get; } = executablePath;
            // True  => ExecutablePath is AddaxAI.exe itself (found via registry), safe to run directly.
            // False => ExecutablePath is the legacy open.bat launcher (found via hard-coded fallback paths).
            public bool IsRegistryExecutable { get; } = isRegistryExecutable;
        }

        // Locate AddaxAI (or legacy EcoAssist): registry first (HKCU, then HKLM), falling back to the
        // well-known hard-coded open.bat locations for older installs that don't register themselves.
        // NOTE: EcoAssist is now called AddaxAI. To smooth out the transition of names, we check both ecoassist paths and addax paths.
        private static AddaxAILocation? TryFindAddaxAIInstallation()
        {
            string registryPath =
                Registry.CurrentUser.OpenSubKey(AddaxAI.AddaxAIRegistryKey)?.GetValue(AddaxAI.AddaxAIRegistryValueExePath) as string
                ?? Registry.LocalMachine.OpenSubKey(AddaxAI.AddaxAIRegistryKey)?.GetValue(AddaxAI.AddaxAIRegistryValueExePath) as string;

            if (string.IsNullOrWhiteSpace(registryPath) == false && System.IO.File.Exists(registryPath))
            {
                return new AddaxAILocation(registryPath, true);
            }

            string homePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string[] fallbackCandidates =
            [
                Path.Combine(homePath, AddaxAI.AddaxAISubfolderExecutable),
                Path.Combine(programFiles, AddaxAI.AddaxAISubfolderExecutable),
                Path.Combine(homePath, EcoAssist.EcoAssistSubfolderExecutable),
                Path.Combine(programFiles, EcoAssist.EcoAssistSubfolderExecutable),
            ];
            foreach (string candidate in fallbackCandidates)
            {
                if (System.IO.File.Exists(candidate))
                {
                    return new AddaxAILocation(candidate, false);
                }
            }
            return null;
        }

        // Adjust menu based on whether AddaxAI is installed
        private void MenuItem_OnAddaxAISubmenuOpened(object sender, RoutedEventArgs e)
        {
            MenuItemAddaxAIRun.IsEnabled = TryFindAddaxAIInstallation() != null;
        }

        // Download and install AddaxAI.
        private void MenuItemAddaxAIDownload_Click(object sender, RoutedEventArgs e)
        {
            // If an installation already exists, check with the user to see if he/she wants to continue...
            if (TryFindAddaxAIInstallation() != null)
            {
                if (false == Dialogs.AddaxAIAlreadyDownloaded(this))
                {
                    return;
                }
            }

            // Give the user information about the installation...
            if (true == Dialogs.AddaxAIInstallationInformaton(this))
            {
                ProcessExecution.TryProcessStart(new Uri(AddaxAI.AddaxAIDownload));
            }
        }

        private void MenuItemAddaxAIUninstall_Click(object sender, RoutedEventArgs e)
        {
            // If no installation exists, check with the user to see if he/she wants to continue...
            if (TryFindAddaxAIInstallation() == null)
            {
                if (false == Dialogs.AddaxAINotInstalled(this))
                {
                    return;
                }
            }
            ProcessExecution.TryProcessStart(new Uri(AddaxAI.AddaxAIUninstallDownload));
        }

        private void MenuItemAddaxAIRun_Click(object sender, RoutedEventArgs e)
        {
            string myDocuments = State.RecentlyOpenedTemplateFiles.TryGetMostRecent(out string mostRecent)
                ? Path.GetDirectoryName(mostRecent)
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            string initialFolderPath = DataHandler?.FileDatabase?.RootPathToImages ?? myDocuments;
            // Since we don't have an image set, ask the user to select the folder.
            // Or maybe we should always do that, where we use the initial folder as the root folder if the image set is open.
            if (false == Dialogs.TryGetFolderFromUserUsingOpenFileDialog("Run AddaxAI on the selected folder", initialFolderPath, out string selectedFolderPath))
            {
                return;
            }

            // Warn if the selected folder has a DeletedFiles sub-folder containing images/videos (including in its
            // own sub-folders), as AddaxAI would otherwise also try to recognize those (almost certainly undesired) files.
            string deletedFilesFolderPath = Path.Combine(selectedFolderPath, File.DeletedFilesFolder);
            if (FilesFolders.CheckFolderAndSubfoldersForAtLeastOneImageOrVideoFile(deletedFilesFolderPath))
            {
                if (true != Dialogs.AddaxAIDeletedFilesFolderContainsMedia(this, deletedFilesFolderPath))
                {
                    // The user chose Cancel rather than Run the Recognizer Anyways.
                    return;
                }
            }

            AddaxAILocation? location = TryFindAddaxAIInstallation();
            bool started;
            if (location is { IsRegistryExecutable: true })
            {
                // Recent AddaxAI versions register their exe path in the registry - run it directly.
                started = ProcessExecution.TryProcessStart(new ProcessStartInfo
                {
                    FileName = location.Value.ExecutablePath,
                    Arguments = $"--timelapse \"{selectedFolderPath}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                // Fallback for older installs without a registry entry: unchanged open.bat cascade.
                string homepath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string cmd = @"/k ";
                cmd += $@"(cd /d {programFiles} && ""{Path.Combine(programFiles, AddaxAI.AddaxAISubfolderExecutable)}"" timelapse ""{selectedFolderPath}"" ) || ";
                cmd += $@"(cd /d {homepath} && ""{homepath}\{AddaxAI.AddaxAISubfolderExecutable}"" timelapse ""{selectedFolderPath}"" ) || ";
                cmd += $@"(cd /d {programFiles} && ""{Path.Combine(programFiles, EcoAssist.EcoAssistSubfolderExecutable)}"" timelapse ""{selectedFolderPath}"" ) || ";
                cmd += $@"(cd /d {homepath} && ""{homepath}\{EcoAssist.EcoAssistSubfolderExecutable}"" timelapse ""{selectedFolderPath}"" ) ";
                started = ProcessExecution.TryProcessRunCommand(cmd);
            }

            if (false == started)
            {
                Dialogs.AddaxAICouldNotBeStarted(this);
            }
            else
            {
                Dialogs.AddaxAIApplicationInstructions(this);
            }
        }
        #endregion

    }
}
