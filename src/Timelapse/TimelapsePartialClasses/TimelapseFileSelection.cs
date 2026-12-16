using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.SearchingAndSorting;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // File Selection which includes showing the current file
    public partial class TimelapseWindow
    {
        #region Partial Methods - FilesSelectAndShow, various invokingforms
        private async Task FilesSelectAndShowAsync()
        {
            if (DataHandler == null || DataHandler.FileDatabase == null)
            {
                TracePrint.PrintMessage("FilesSelectAndShow: Expected a file database to be available.");
                return;
            }
            await FilesSelectAndShowAsync(DataHandler.FileDatabase.FileSelectionEnum).ConfigureAwait(true);
        }

        private async Task FilesSelectAndShowAsync(FileSelectionEnum selection)
        {
            long fileID = DatabaseValues.DefaultFileID;
            if (DataHandler is { ImageCache.Current: not null })
            {
                fileID = DataHandler.ImageCache.Current.ID;
            }
            await FilesSelectAndShowAsync(fileID, selection).ConfigureAwait(true);
        }

        #endregion

        #region FilesSelectAndShow: Full version
        private async Task<bool> FilesSelectAndShowAsync(long imageID, FileSelectionEnum selection)
        {
            // One selection at a time: input is ignored while files are selected (see IgnoreInputWhileSelectingFiles),
            // but just in case another selection is asked for meanwhile (e.g., from a menu opened with the keyboard, or by code
            // after it changed the data), the latest such request is run once this one is done, rather than dropped, which could
            // leave the files shown out of date
            if (IsSelectingFiles)
            {
                if (false == isRunningPendingSelection)
                {
                    pendingSelection = (imageID, selection);
                }
                return false;
            }
            IsSelectingFiles = true;
            selectingFileID = imageID;
            bool result;
            try
            {
                result = await FilesSelectAndShowCoreAsync(imageID, selection).ConfigureAwait(true);
            }
            catch
            {
                // Don't leave Timelapse looking busy, and ignoring the mouse, if the selection failed
                pendingSelection = null;
                BusyCancelIndicator.Reset(false);
                Mouse.OverrideCursor = null;
                throw;
            }
            finally
            {
                IsSelectingFiles = false;
            }

            // Run a selection asked for meanwhile. Only once: a request made while it runs is dropped, so selections can never repeat endlessly
            if (pendingSelection is { } pending && false == isRunningPendingSelection)
            {
                pendingSelection = null;
                isRunningPendingSelection = true;
                try
                {
                    result = await FilesSelectAndShowAsync(pending.ImageID, pending.Selection).ConfigureAwait(true);
                }
                finally
                {
                    isRunningPendingSelection = false;
                    pendingSelection = null;
                }
            }
            return result;
        }

        // A selection asked for while another was being made, run once that one is done (see FilesSelectAndShowAsync)
        private (long ImageID, FileSelectionEnum Selection)? pendingSelection;
        private bool isRunningPendingSelection;

        private async Task<bool> FilesSelectAndShowCoreAsync(long imageID, FileSelectionEnum selection)
        {
            // change selection
            // if the data grid is bound the file database automatically updates its contents on SelectFiles()
            if (DataHandler?.FileDatabase == null)
            {
                TracePrint.PrintMessage("FilesSelectAndShow() should not be reachable with a null data handler.  Is a menu item wrongly enabled?");
                return false;
            }

            // The selection reads the database, so save any typing first, and wait for any edits still being written
            // (otherwise they could be made to the current selection after it is released, and be missing from the new one).
            // Input is already ignored, so show that Timelapse is busy.
            Mouse.OverrideCursor = Cursors.Wait;
            await DataHandler.UndoWaitForPendingEditsAsync();

            // Set a string to indicate the current selection
            var status = selection switch
            {
                FileSelectionEnum.All => "All files",
                FileSelectionEnum.Custom => "Custom selection",
                FileSelectionEnum.MarkedForDeletion => "Files marked for deletion",
                FileSelectionEnum.Folders => "Files in a specific folder",
                FileSelectionEnum.Missing => "Missing files",
                _ => throw new NotSupportedException($"Unhandled file selection {selection}."),
            };

            // Allow random sampling after a new selection
            this.MenuItemSelectRandomSample.IsEnabled = true;
            this.MenuItemSelectRandomSample.IsChecked = false;

            // Select the files according to the given selection, where Missing files is treated as a special case.
            Mouse.OverrideCursor = Cursors.Wait;
            BusyCancelIndicator.Reset(true);
            BusyCancelIndicator.EnableForSelection(true);
            BusyCancelIndicator.Message = $"Selecting '{status}' from the database. Please wait...";
            if (selection == FileSelectionEnum.Missing)
            {
                //BusyCancelIndicator.Reset(true);
                //BusyCancelIndicator.Message = $"Selecting {selection} from the database. Please wait...";
                bool result = await FilesSelectAndShowMissingAsync();

                // BusyCancelIndicator.Reset(false);
                if (false == result)
                {
                    // Either cancelled or no missing files were found. Dialog message for no missing file is handled in the above method
                    BusyCancelIndicator.Reset(false);
                    Mouse.OverrideCursor = null;
                    return false;
                }
                // As missing files were found, we just fall through as the remaining code will update the UI
            }
            else
            {
                // A  selection other than Missing files.
                // Select Files is a slow operation as it runs a query over all files and returns everything it finds as datatables stored in memory.
                // As we don't know how long it will take, we display an indeterminate progress bar
                //BusyCancelIndicator.EnableForSelection(true);
                //BusyCancelIndicator.Message = "Selecting files from the database. Please wait...";
                FilesSelectReleaseCurrentSelection();
                await DataHandler.FileDatabase.SelectFilesAsync(selection).ConfigureAwait(true);
                //BusyCancelIndicator.EnableForSelection(false);
                DataHandler.FileDatabase.BindToDataGrid();
                if (SqlErrorState.HasError)
                {
                    SQLiteWrapper.ResetAllReadErrorState();
                }
            }
            //Mouse.OverrideCursor = null;

            if ((DataHandler.FileDatabase.CountAllCurrentlySelectedFiles < 1) && (selection != FileSelectionEnum.All))
            {
                // A final check that there is actually some files returned in the above selection process.
                // If not, the reset the selection to all files.
                // Tell the user that we are resetting the selection to all files
                Dialogs.FileSelectionResettngSelectionToAllFilesDialog(this, selection);

                StatusBar.SetMessage("Resetting selection to All files.");
                selection = FileSelectionEnum.All;

                // PEFORMANCE: The standard select files operation in FilesSelectAndShow
                //BusyCancelIndicator.EnableForSelection(true);
                BusyCancelIndicator.Message = "Resetting to select All files from the database. Please wait...";
                await DataHandler.FileDatabase.SelectFilesAsync(selection).ConfigureAwait(true);
                //BusyCancelIndicator.EnableForSelection(false);
                DataHandler.FileDatabase.BindToDataGrid();
                if (SqlErrorState.HasError)
                {
                    SQLiteWrapper.ResetAllReadErrorState();
                }
            }

            // Show feedback of the status description in both the status bar and the data entry control panel title
            StatusBar.SetView(status);
            DataEntryControlPanel.Title = $"Image data ({status} selected)";

            // Reset the Episodes, as it may change based on the current selection
            Episodes.Episodes.Reset();

            // Display the specified file or, if it's no longer selected, the next closest one
            // FileShow() handles empty image sets, so those don't need to be checked for here.
            // After a selection changes, set the slider to represent the index and the count of the current selection
            FileNavigatorSlider_EnableOrDisableValueChangedCallback(false);
            FileNavigatorSlider.Maximum = DataHandler.FileDatabase.CountAllCurrentlySelectedFiles;  // Reset the slider to the size of images in this set
            if (FileNavigatorSlider.Maximum <= 50)
            {
                FileNavigatorSlider.IsSnapToTickEnabled = true;
                FileNavigatorSlider.TickFrequency = 1.0;
            }
            else
            {
                FileNavigatorSlider.IsSnapToTickEnabled = false;
                FileNavigatorSlider.TickFrequency = 0.02 * FileNavigatorSlider.Maximum;
            }

            await DataEntryControls.AutocompletionPopulateAllNotesWithFileTableValuesAsync(DataHandler.FileDatabase);

            // Always force an update after a selection
            //BusyCancelIndicator.EnableForSelection(true);
            BusyCancelIndicator.Message = "Setting up the file to display. Please wait...";
            await FileShowAsync(DataHandler.FileDatabase.GetFileOrNextFileIndex(imageID), true);

            // After a selection/sort change, reset the virtualized grid to start from file 0:
            // file 0 becomes the home image, anchor, and only selected thumbnail.
            if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                MarkableCanvas.ThumbnailGridVirtualized.FileTableStartIndex = 0;
                MarkableCanvas.ThumbnailGridVirtualized.NavigateTo(0);      // sets zoomAnchorFileIndex = 0
                MarkableCanvas.RefreshThumbnailGridVirtualized(null);       // rebuilds pool at current zoom
                MarkableCanvas.ThumbnailGridVirtualized.SelectInitialCellOnly();
            }
            // BusyCancelIndicator.EnableForSelection(false);

            // Update the status bar accordingly
            StatusBar.SetCurrentFile(DataHandler.ImageCache.CurrentRow + 1);  // We add 1 because its a 0-based list
            StatusBar.SetCount(DataHandler.FileDatabase.CountAllCurrentlySelectedFiles);
            FileNavigatorSlider_EnableOrDisableValueChangedCallback(true);
            if (selection == FileSelectionEnum.All)
            {
                // "All files" means no folder filter is in effect - clear the RelativePath search
                // term's own use-flag too (regardless of which caller is switching to All: the
                // top-level Select | All files menu item, either tree's own "All" node, or the
                // fallback-to-All above when a selection came up empty), so it doesn't keep
                // showing/implying a specific folder is still active - e.g. Custom Selection's
                // RelativePath row otherwise stays checked against a stale remembered folder even
                // though the tree itself now correctly highlights "All".
                SearchTerm relativePathSearchTerm = DataHandler.FileDatabase.CustomSelection.SearchTerms.FirstOrDefault(term => term.DataLabel == DatabaseColumn.RelativePath);
                if (relativePathSearchTerm != null)
                {
                    relativePathSearchTerm.UseForSearching = false;
                }
            }
            DataHandler.FileDatabase.FileSelectionEnum = selection;    // Remember the current selection
            this.MetadataUI.ResetNavigationButtonsForMetadataTabs();   // Reset the navigation buttons for the MetadataUI (if any) as changed selection may affect what relative paths are present
            BusyCancelIndicator.Reset(false);
            Mouse.OverrideCursor = null;
            return true;
        }
        #endregion

        #region Ignoring input while files are selected
        // True while files are selected and shown, during which the current selection is released and the new one loaded
        public bool IsSelectingFiles { get; private set; }

        // The file to show once the files are selected; until then there is no current file (see FilesSelectReleaseCurrentSelection)
        private long selectingFileID;

        private static bool isIgnoringInputRegistered;

        // Input is ignored while files are selected, as it would act on files that are being released.
        // The busy indicator only covers the main window, so this also covers keyboard shortcuts and the floating windows
        // (e.g., QuickPaste, or an undocked data entry panel or data table).
        private static void FilesSelectRegisterIgnoringInput()
        {
            if (isIgnoringInputRegistered)
            {
                return;
            }
            isIgnoringInputRegistered = true;
            EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.PreviewKeyDownEvent, new KeyEventHandler(IgnoreInputWhileSelectingFiles));
            EventManager.RegisterClassHandler(typeof(UIElement), TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler(IgnoreInputWhileSelectingFiles));
            EventManager.RegisterClassHandler(typeof(UIElement), Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(IgnoreInputWhileSelectingFiles));
            EventManager.RegisterClassHandler(typeof(UIElement), Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(IgnoreInputWhileSelectingFiles));
        }

        private static void IgnoreInputWhileSelectingFiles(object sender, RoutedEventArgs e)
        {
            TimelapseWindow window = GlobalReferences.MainWindow;
            // A dialog shown meanwhile (e.g., a message or an error) still works, as does the busy indicator (e.g., Cancel when selecting missing files)
            if (window is not { IsSelectingFiles: true }
                || ComponentDispatcher.IsThreadModal
                || (e.OriginalSource is Visual source && window.BusyCancelIndicator.IsAncestorOf(source)))
            {
                return;
            }
            e.Handled = true;
        }
        #endregion

        #region Releasing files before they are renamed
        /// <summary>
        /// Lets go of the files the main window may hold open - the image or video shown, the thumbnails, and cached
        /// images - so that renaming them (Folder editor | Rename files...) isn't blocked by Windows. The display is blank
        /// until the files are next selected and shown, which the Folder editor's caller does when it closes.
        /// </summary>
        public void ReleaseFilesForRenaming(IEnumerable<long> fileIDs)
        {
            FilePlayer_Stop();
            timerFileNavigator.Stop();
            MarkableCanvas.ReleaseDisplayedFiles();
            if (DataHandler?.ImageCache != null)
            {
                foreach (long id in fileIDs)
                {
                    DataHandler.ImageCache.TryInvalidate(id);
                }
                DataHandler.ImageCache.Reset();
            }

            // Let WPF finish with what it was showing (e.g., closing the video), then free any bitmaps that still keep a file
            // open (images loaded for quick display read their file as needed, so they hold it until they're collected)
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        #endregion

        #region Private Helpers
        // Let go of the current selection before the new one is loaded, so that both aren't held in memory at once,
        // which can run out of memory with very large selections. The file database lets go of its own file table as it loads the new one.
        // Only references are dropped: the rows are left intact, so anything still holding one can keep using it.
        private void FilesSelectReleaseCurrentSelection()
        {
            // Stop anything that would show another file meanwhile
            FilePlayer_Stop();
            timerFileNavigator.Stop();

            DataHandler.FileDatabase.UnbindDataGrid();
            MarkableCanvas.ThumbnailGridVirtualized.ReleaseFileTable();
            // The file to show after the selection was already noted, and is always reloaded (see FileShowAsync's forceUpdate)
            DataHandler.ImageCache.Reset();
        }

        // Special case selection for missing files
        private async Task<bool> FilesSelectAndShowMissingAsync()
        {
            // Note that the missing files check is slow if there are many files, as it checks every single file in the current database selection to see if it exists
            // To mitigate this, we use a cancellable progress handler that will update the progress bar during this check
            Progress<ProgressBarArguments> progressHandler = new(value =>
            {
                // Update the progress bar
                FileDatabase.UpdateProgressBar(GlobalReferences.BusyCancelIndicator, value.PercentDone, value.Message, value.IsCancelEnabled, value.IsIndeterminate);
            });
            //IProgress<ProgressBarArguments> progress = progressHandler;
            SelectMissingFilesResultEnum resultEnum = await DataHandler.FileDatabase.SelectMissingFilesFromCurrentlySelectedFiles(progressHandler, GlobalReferences.CancelTokenSource);

            if (SelectMissingFilesResultEnum.NoMissingFiles == resultEnum)
            {
                // No files were missing. Inform the user, and don't change anything.
                Mouse.OverrideCursor = null;
                Dialogs.FileSelectionNoFilesAreMissingDialog(this);
                return false;
            }
            if (SelectMissingFilesResultEnum.Cancelled == resultEnum)
            {
                Mouse.OverrideCursor = null;
                return false;
            }
            // must be SelectMissingFilesResultEnum.MissingFilesFound 
            return true;
        }

        #endregion
    }
}
