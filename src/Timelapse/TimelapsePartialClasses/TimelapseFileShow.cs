using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Controls;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.ControlsDataEntry;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Enums;
using Timelapse.Images;
using Control = Timelapse.Constant.Control;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Showing Files
    public partial class TimelapseWindow
    {
        #region FileShow - invoking versions
        // FileShow is invoked here from a 1-based slider, so we need to correct it to the 0-base index
        // By default, don't force the update
        private void FileShow(Slider fileNavigatorSlider)
        {
            FileShow((int)fileNavigatorSlider.Value - 1, false);
        }

        // FileShow is invoked from elsewhere than from the slider. 
        // By default, don't force the update
        public void FileShow(int fileIndex)
        {
            FileShow(fileIndex, false);
        }

        // FileShow is invoked from elsewhere than from the slider. 
        // The argument specifies whether we should force the update
        public void FileShow(int fileIndex, bool forceUpdate)
        {
            // Save any typing first, so the fields show the saved values (it is saved to the file it was typed for)
            DataHandler?.CommitPendingTypedEdit();
            if (false == FileShowHelperPart1(fileIndex, forceUpdate, out bool newFileToDisplay, out ImageRow imageCacheCurrent))
            {
                GlobalReferences.TimelapseState.IsNewSelection = false;
                return;
            }
            FileShowSealUndoStepIfNewFile(newFileToDisplay);
            BoundingBoxes bboxes = GetBoundingBoxesForCurrentFile(imageCacheCurrent.ID);
            FileShowHelperPart2(imageCacheCurrent, newFileToDisplay, bboxes, fileIndex);
        }

        private async Task FileShowAsync(int fileIndex, bool forceUpdate)
        {
            // Save any typing first, as in FileShow
            if (DataHandler != null)
            {
                await DataHandler.CommitPendingTypedEditAsync();
            }
            if (false == FileShowHelperPart1(fileIndex, forceUpdate, out bool newFileToDisplay, out ImageRow imageCacheCurrent))
            {
                GlobalReferences.TimelapseState.IsNewSelection = false;
                return;
            }
            FileShowSealUndoStepIfNewFile(newFileToDisplay);
            BoundingBoxes bboxes = await GetBoundingBoxesForCurrentFileAsync(imageCacheCurrent.ID);
            FileShowHelperPart2(imageCacheCurrent, newFileToDisplay, bboxes, fileIndex);
        }

        // Moving to another file ends the current undo step, so edits made after coming back to a file start a new step
        private void FileShowSealUndoStepIfNewFile(bool newFileToDisplay)
        {
            if (newFileToDisplay)
            {
                DataHandler?.FileDatabase?.UndoHistory.Seal();
            }
        }
        #endregion

        #region FileShowHelper parts
        // These parts essentially allow the same code to be invoked from both FileShow and FileShowAsync
        private bool FileShowHelperPart1(int fileIndex, bool forceUpdate, out bool newFileToDisplay, out ImageRow imageCacheCurrent)
        {
            imageCacheCurrent = null;
            newFileToDisplay = false;
            // If there is no image set open, or if there is no image to show, then show an image indicating the empty image set.
            bool isFileDatabaseAvailable = IsFileDatabaseAvailable();
            if (isFileDatabaseAvailable == false || DataHandler.FileDatabase.CountAllCurrentlySelectedFiles < 1)
            {
                MarkableCanvas.SetNewImage(
                    isFileDatabaseAvailable ? ImageValues.NoFilesAvailable.Value : ImageValues.LoadAnImageSet.Value,
                    null);
                markersOnCurrentFile = null;
                MarkableCanvas_UpdateMarkers();
                MarkableCanvas.SwitchToImageView();

                // We could invalidate the cache here, but it will be reset anyways when images are loaded. 
                DataHandler?.IsProgrammaticControlUpdate = false;

                // We also need to do a bit of cleanup of UI elements that make no sense when there are no images to show.
                QuickPasteWindowHide();
                return false;
            }

            // If we are already showing the desired file, and if we are not forcing an update,
            // then abort as there is no need to redisplay the image.
            // In the Overview, scrolling moves the home (top-left) file without moving the image cache, so a move to the cache's current
            // file still has to move the view there if it's not the home file (e.g., scrolling up a row, then moving down a row)
            bool isOverview = MarkableCanvas.IsThumbnailGridVirtualizedVisible;
            bool isCacheCurrentNotHome = DataHandler.ImageCache.CurrentRow == fileIndex && MarkableCanvas.ThumbnailGridVirtualized.FileTableStartIndex != fileIndex;
            if (DataHandler.ImageCache.CurrentRow == fileIndex && forceUpdate == false && false == (isOverview && isCacheCurrentNotHome))
            {
                return false;
            }

            // A forced update of the cache's current file is a refresh (e.g., after changing an option), not a move. In the Overview after
            // scrolling, that file is no longer the home file, so the view and the home file stay where the user scrolled to.
            bool isOverviewRefreshOfNonHomeFile = isOverview && forceUpdate && isCacheCurrentNotHome;

            // Add autocompletions of the current file (not the new file) if needed to all autocomplete controls.
            // Skipped during arrow-key auto-repeat; deferred to KeyUp to avoid UI overhead on every repeat.
            if (!_keyNavSkipSideEffects)
            {
                DataEntryControls.AutocompletionUpdateWithCurrentRowValues();
            }
            // for the bitmap caching logic below to work this should be the only place where code in TimelapseWindow moves the image enumerator
            if (DataHandler.ImageCache.TryMoveToFile(fileIndex, forceUpdate, out bool newFileToDisplayTemp) == false)
            {
                DataHandler?.IsProgrammaticControlUpdate = false;
                // We used to throw a new exception, but lets see what happens if we just return instead.
                // i.e., lets just abort.
                // throw new Exception(String.Format("in FileShow: possible problem with fileIndex value is {0}, where its not a valid row index in the image table.", fileIndex));
                Debug.Print($"in FileShow: possible problem with fileIndex (value is {fileIndex}, where its not a valid row index in the image table.");
                return false;
            }

            newFileToDisplay = newFileToDisplayTemp;

            // Get the current image in the image cache. If we can't, abort.
            imageCacheCurrent = DataHandler.ImageCache.Current;

            if (imageCacheCurrent == null)
            {
                // This should not happen.
                TracePrint.NullException(nameof(imageCacheCurrent));
                return false;
            }

            // Keep the virtualized grid in sync with the current file table so that
            // RefreshDuplicateInfo and AssignPoolControls always see consistent data.
            MarkableCanvas.ThumbnailGridVirtualized.RootPathToImages = RootPathToImages;
            MarkableCanvas.ThumbnailGridVirtualized.FileTable = DataHandler.FileDatabase.FileTable;
            bool isHomeChanged = MarkableCanvas.ThumbnailGridVirtualized.FileTableStartIndex != fileIndex && false == isOverviewRefreshOfNonHomeFile;
            if (false == isOverviewRefreshOfNonHomeFile)
            {
                MarkableCanvas.ThumbnailGridVirtualized.FileTableStartIndex = fileIndex;
            }
            // If the virtual grid is live, scroll so the new file is at the top left: it's the home file, which the fields show
            // if no thumbnail is checked; checked thumbnails stay checked (see ThumbnailGridVirtualized.FileTableStartIndex)
            if (isOverview && false == isOverviewRefreshOfNonHomeFile)
            {
                MarkableCanvas.ThumbnailGridVirtualized.NavigateTo(fileIndex);
                if (isHomeChanged)
                {
                    MarkableCanvas.ThumbnailGridVirtualized.HomeChangedByNavigation();
                }
            }

            // Update each control with the data for the now current image (in the Overview, for the selected images)
            // This is always done as it's assumed either the image changed or that a control refresh is required due to database changes
            // the call to TryMoveToImage() above refreshes the data stored under this.dataHandler.ImageCache.Current.
            // During rapid navigation only the fields whose value changes are updated (see RapidNavigationFieldsShow)
            RapidNavigationFieldsShow(imageCacheCurrent);

            // update the status bar to show which image we are on out of the total displayed under the current selection
            // the total is always refreshed as it's not known if FileShow() is being called due to a change in the selection
            StatusBar.SetCurrentFile(fileIndex + 1); // Add one because indexes are 0-based
            StatusBar.SetCount(DataHandler.FileDatabase.CountAllCurrentlySelectedFiles);
            StatusBar.ClearMessage();

            FileNavigatorSlider.Value = fileIndex + 1;
            return true;
        }

        // Show the data entry fields' values for this file. If onlyChangedFields, a field already showing the value is left alone
        // (see RapidNavigationFieldsShow): updating it would change nothing visible, but still raise UI Automation events.
        private void DataEntryFieldsShowValues(ImageRow file, bool onlyChangedFields)
        {
            DataHandler.IsProgrammaticControlUpdate = true;
            foreach (KeyValuePair<string, DataEntryControl> control in DataEntryControls.ControlsByDataLabelThatAreVisible)
            {
                // update value
                string value = file.GetValueDisplayString(control.Value.DataLabel);
                if (onlyChangedFields && control.Value.Content == value)
                {
                    continue;
                }
                string controlType = DataHandler.FileDatabase.FileTableColumnsByDataLabel[control.Key].ControlType;
                control.Value.SetContentAndTooltip(value);

                // for note controls, update the autocomplete list if an edit occurred
                if (controlType == Control.Note)
                {
                    DataEntryNote noteControl = (DataEntryNote)control.Value;
                    if (noteControl.ContentChanged)
                    {
                        noteControl.ContentChanged = false;
                    }
                }
                else if (controlType == Control.AlphaNumeric)
                {
                    DataEntryAlphaNumeric alphaNumericControl = (DataEntryAlphaNumeric)control.Value;
                    if (alphaNumericControl.ContentChanged)
                    {
                        alphaNumericControl.ContentChanged = false;
                    }
                }
            }

            // The Folder data tabs show this file's folders (see FolderDataFollowImageData). Taken from the file itself rather than from the
            // Relative Path field, which a template can hide; nothing changes unless the folder does.
            MetadataUI.ShowFoldersOfFiles([file.GetValueDisplayString(DatabaseColumn.RelativePath)], FolderDataSaveTypingBeforeFoldersChange);
            DataHandler.IsProgrammaticControlUpdate = false;
        }

        private void FileShowHelperPart2(ImageRow imageCacheCurrent, bool newFileToDisplay, BoundingBoxes bboxes, int fileIndex)
        {
            markersOnCurrentFile = DataHandler.FileDatabase.MarkersGetMarkersForCurrentFile(imageCacheCurrent.ID);
            List<Marker> displayMarkers = GetDisplayMarkers();

            // Display new file if the file changed
            // This avoids unnecessary image reloads and refreshes in cases where FileShow() is just being called to refresh controls
            if (newFileToDisplay)
            {
                if (imageCacheCurrent.IsVideo)
                {
                    if (false == MarkableCanvas.SetNewVideo(imageCacheCurrent.GetFileInfo(DataHandler.FileDatabase.RootPathToImages), displayMarkers, fileIndex))
                    {
                        // the video image is missing. We need to regenerate the bounding boxes for the 'best' detection so it appears over the missing file.
                        bboxes = GetBoundingBoxesForCurrentFile(imageCacheCurrent.ID, true);
                        MarkableCanvas.BoundingBoxes = bboxes;
                    }
                    EnableImageManipulationMenus(false);
                }
                else
                {
                    MarkableCanvas.SetNewImage(DataHandler.ImageCache.GetCurrentImage, displayMarkers);
                    // Draw markers for this file
                    MarkableCanvas_UpdateMarkers();
                    MarkableCanvas.BoundingBoxes = bboxes;
                    EnableImageManipulationMenus(true);
                }
                // Limit image resolution: size the magnifier's copy of the image, and read it at full size later if needed
                FullResolutionOnFileShown();
            }
            else if (IsDisplayingSingleImage())
            {
                if (imageCacheCurrent.IsVideo)
                {
                    MarkableCanvas.SwitchToVideoView();
                }
                else
                {
                    MarkableCanvas.SwitchToImageView();
                    MarkableCanvas_UpdateMarkers();
                }
            }

            DataGridSelectionsTimer_Reset();

            // Set the file player status
            FilePlayer.BackwardsControlsEnabled(DataHandler.ImageCache.CurrentRow != 0);

            FilePlayer.ForwardsControlsEnabled(DataHandler.ImageCache.CurrentRow != DataHandler.FileDatabase.CountAllCurrentlySelectedFiles - 1);

            // Refresh the Magnifier if needed
            if (IsDisplayingSingleImage())
            {
                if (imageCacheCurrent.IsVideo)
                {
                    MarkableCanvas.SetMagnifiersAccordingToCurrentState(false, true);
                }
                else
                {
                    MarkableCanvas.SetMagnifiersAccordingToCurrentState(true, false);
                }
            }

            // Refresh the CopyPreviousButton and its Previews as needed.
            // Skipped during arrow-key auto-repeat; deferred to KeyUp to avoid per-repeat glow/effect churn.
            if (!_keyNavSkipSideEffects)
            {
                CopyPreviousValuesSetEnableStatePreviewsAndGlowsAsNeeded();
            }

            // Refresh the QuickPasteEntry previews if needed
            if (IsDisplayingSingleImage() && quickPasteWindow != null)
            {
                quickPasteWindow.RefreshQuickPasteWindowPreviewAsNeeded();
            }

            // Display the episode and duplicate text as needed
            DisplayEpisodeTextInImageIfWarranted(fileIndex);
            DuplicateDisplayIndicatorInImageIfWarranted();
            GlobalReferences.TimelapseState.IsNewSelection = false;
        }
        #endregion

        #region TryFileShow Without Slider Callback - various forms
        // ReSharper disable once UnusedMethodReturnValue.Local
        private bool TryFileShowWithoutSliderCallback(DirectionEnum direction)
        {
            // Check to see if there are any images to show, 
            if (DataHandler.FileDatabase.CountAllCurrentlySelectedFiles <= 0)
            {
                return false;
            }
            // determine how far to move and in which direction
            int increment = 1;
            return TryFileShowWithoutSliderCallback(direction, increment);
        }

        private bool TryFileShowWithoutSliderCallback(DirectionEnum direction, int increment)
        {
            int desiredRow = 0;
            // Check to see if there are any images to show,
            if (DataHandler.FileDatabase.CountAllCurrentlySelectedFiles <= 0)
            {
                return false;
            }

            // When the virtual grid is active, navigate from the top-left file currently visible
            // in the viewport. This keeps navigation anchored to where the user is looking,
            // even when they have scrolled away from the last clicked thumbnail.
            int baseRow = MarkableCanvas.IsThumbnailGridVirtualizedVisible
                ? MarkableCanvas.ThumbnailGridVirtualized.FirstVisibleFileIndex
                : DataHandler.ImageCache.CurrentRow;

            // Explicit boundary no-ops for the virtual grid, checked against the actual scroll
            // position rather than firstVisibleFileIndex — WPF can clamp VerticalOffset when the
            // canvas is shorter than viewport+targetRow, which corrupts currentFirstRow and would
            // make the baseRow check unreliable.
            if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                var vg = MarkableCanvas.ThumbnailGridVirtualized;
                if (direction == DirectionEnum.Next && vg.IsAtScrollEnd) return true;
                if (direction == DirectionEnum.Previous && vg.IsAtScrollStart) return true;
            }

            switch (direction)
            {
                case DirectionEnum.Next:
                    desiredRow = baseRow + increment;
                    break;
                case DirectionEnum.Previous:
                    desiredRow = baseRow - increment;
                    break;
                case DirectionEnum.None:
                    desiredRow = baseRow;
                    break;
            }

            // Set the desiredRow to either the maximum or minimum row if it exceeds the bounds,
            if (desiredRow >= DataHandler.FileDatabase.CountAllCurrentlySelectedFiles)
            {
                desiredRow = DataHandler.FileDatabase.CountAllCurrentlySelectedFiles - 1;
            }
            else if (desiredRow < 0)
            {
                desiredRow = 0;
            }

            // If the desired row is the same as the base, we're already at the boundary — nothing to do.
            if (desiredRow != baseRow || direction == DirectionEnum.None)
            {
                // In the Overview, say once if navigation leaves the selection where it is
                if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
                {
                    OverviewSelectionKeptNotice();
                }
                // Move to the desired row, forcing an update if there is no change in direction
                FileNavigatorSlider_EnableOrDisableValueChangedCallback(false);
                FileShow(desiredRow, direction == DirectionEnum.None);
                FileNavigatorSlider_EnableOrDisableValueChangedCallback(true);
            }
            return true;
        }
        #endregion
    }
}
