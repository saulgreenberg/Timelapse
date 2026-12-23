using System.Windows;
using System.Windows.Input;
using Timelapse.Constant;
using Timelapse.DataStructures;
using Timelapse.Enums;
using Timelapse.Extensions;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    /// <summary>
    /// Persists and (if needed) resets the UI and various states when the image set and/or Timelapse is closing or is shutting down
    /// </summary>
    public partial class TimelapseWindow
    {
        #region Private Methods - CloseImageSet
        /// <summary>
        /// Close the current image set. Resets the UI, states, datahandler,  filedatabase etc. and saves the state
        /// isReopeningForUndo: the image set is closed only to be reopened from a copy of its database (undoing or redoing a check-in),
        /// so the DeletedFiles folder and the copies the undo history needs are left alone.
        /// </summary>
        private void CloseImageSet(bool isReopeningForUndo = false)
        {
            // if we are actually viewing any files, reset the items below
            if (IsFileDatabaseAvailable())
            {
                // The .ddb's path, for its integrity record below: by then CloseTimelapseAndSaveState has released the database
                // (DataHandler.DisposeAsNeeded clears DataHandler.FileDatabase), so it can't be asked then
                string ddbPath = DataHandler.FileDatabase.FilePath;

                // Save any typing not yet saved, and wait for it to be written, as the database is disposed below
                DataHandler.CommitPendingTypedEditAndWait();

                // The undo history goes with the image set, so the database copies kept for undoing a check-in are no longer needed
                if (!isReopeningForUndo)
                {
                    global::Timelapse.Database.FileDatabase.UndoDeleteDatabaseCopies(DataHandler.FileDatabase.FilePath);
                }

                // persist image set and registry properties if an image set has been opened
                if (DataHandler.FileDatabase.CountAllCurrentlySelectedFiles > 0)
                {
                    CloseTimelapseAndSaveState(false, isReopeningForUndo);
                }

                // The very last save to the .ddb, so the next open can skip its integrity check if nothing changes the file in between.
                // Not when only reopening for undo/redo (the file is about to be replaced by a copy).
                if (!isReopeningForUndo)
                {
                    WriteDatabaseIntegrityRecordOnClose(ddbPath);
                }

                // Stop the virtual thumbnail grid's background worker and clear its pool before
                // disposing the data it references, to prevent stale bitmap loads after close.
                MarkableCanvas?.ThumbnailGridVirtualized?.Reset();

                // Dispose the image set, templateDatabase and DataHandler as they will be reset if another next image set is opened.
                DataHandler.ImageCache?.Dispose();
                DataHandler?.Dispose();
                DataHandler = null;
                templateDatabase = null;
                this.ImageDogear = null;

                // Reinitializing the MetadataUI  on an empty data handler will clear all existing metadata tabs, if any.
                MetadataUI.InitalizeFolderMetadataTabs();

            }

            // As we are starting afresh, no detections should now exists.
            // As well, we want to reset the current detection threshold to a value that indicates it is undefined.
            GlobalReferences.DetectionsExists = false;
            if (DataHandler?.FileDatabase?.CustomSelection?.RecognitionSelections != null)
            {
                DataHandler.FileDatabase.CustomSelection.RecognitionSelections.DetectionConfidenceLowerForUI = -1; // this forces it to use the default in the new JSON
            }

            // Clear the data grid
            DataGrid.ItemsSource = null;

            // Clear the arguments, in case we want to start a new session.
            Arguments = new(null);

            // Reset the rest of the user interface 
            State.Reset();
            DataEntryControlPanel.IsVisible = false;
            if (MarkableCanvas != null) MarkableCanvas.ZoomOutAllTheWay();
            FileNavigatorSliderReset();
            EnableOrDisableMenusAndControls();
            CopyPreviousValuesButton.Visibility = Visibility.Collapsed;
            DataEntryControlPanel.IsVisible = false;
            FilePlayer.Visibility = Visibility.Collapsed;
            InstructionPane.IsSelected = true;
            State.AlreadyWarnedAboutOpenWithOlderVersionOfTimelapse = false;

            DataGridSelectionsTimer.Stop();
            lastControlWithFocus = null;
            QuickPasteWindowTerminate();
            ImageAdjuster?.Hide();
            // Reset the cursor if needed
            Mouse.OverrideCursor = null;
        }
        #endregion

        #region Private Methods - Database integrity record
        // At a clean close (closing the image set, or exiting Timelapse), after every other save: record the .ddb's state so the next
        // open can skip its integrity check if the file is unchanged (see DatabaseIntegrityRecord). Also in view-only mode, as it's about
        // the file's integrity, not the user's data. Not while an image set is still opening or its files are still being loaded, as
        // more saves would follow. Never throws or shows anything; if no record is written, the next open does the full check.
        // ddbPath: the .ddb's path, noted by the caller before the close released the database (closing an image set clears
        // DataHandler.FileDatabase in CloseTimelapseAndSaveState). The record is written on a connection of its own, so the database
        // object isn't needed. Null or empty: nothing is written.
        private void WriteDatabaseIntegrityRecordOnClose(string ddbPath)
        {
            if (string.IsNullOrEmpty(ddbPath))
            {
                return;
            }
            if (isOpeningImageSet || isFolderLoadInProgress)
            {
                return;
            }
            global::Timelapse.Database.DatabaseIntegrityRecord.WriteOnCleanClose(ddbPath);
        }
        #endregion

        #region Private Methods - Close Timelapse and Save State
        /// <summary>
        /// When Timelapse closes, save its state. 
        /// Note that this may be invoked when an image set is closed but Timelapse is not shut down (as indicated by the isCompleteShutdonw flag). 
        /// If its not a complete shutdown, we leave a few things out as the UI is still up and running.
        /// </summary>
        private void CloseTimelapseAndSaveState(bool isCompleteShutdown, bool isReopeningForUndo = false)
        {
            // The undo history goes when Timelapse exits, so the database copies kept for undoing a check-in are no longer needed
            if (isCompleteShutdown)
            {
                global::Timelapse.Database.FileDatabase.UndoDeleteDatabaseCopies(DataHandler?.FileDatabase?.FilePath);
            }

            // Save any typing not yet saved, before the data entry controls are removed, and wait for it to be written,
            // as Timelapse may be exiting
            DataHandler?.CommitPendingTypedEditAndWait();

            FilePlayer_Stop();

            // Removes the controls from the DataEntryPanel
            DataEntryControls.Reset();

            // While files are selected (e.g., closing during a long selection) there are no files in memory yet, but the image set's state is still saved
            if (DataHandler is { FileDatabase.CountAllCurrentlySelectedFiles: > 0 } || (IsSelectingFiles && DataHandler?.FileDatabase != null))
            {
                // save image set properties to the database
                DataHandler.FileDatabase.FileSelectionEnum = FileSelectionEnum.All;

                // sync image set properties
                if (MarkableCanvas != null)
                {
                    State.MagnifyingGlassOffsetLensEnabled = MarkableCanvas.MagnifiersEnabled;
                }

                // Persist the current ID in the database image set, so we can go back to that image when restarting timelapse
                if (DataHandler.ImageCache is { Current: not null })
                {
                    DataHandler.FileDatabase.ImageSet.MostRecentFileID = DataHandler.ImageCache.Current.ID;
                }
                else if (IsSelectingFiles)
                {
                    DataHandler.FileDatabase.ImageSet.MostRecentFileID = selectingFileID;
                }

                // Saved in a form older versions of Timelapse can also restore (see ToJsonForSaving)
                DataHandler.FileDatabase.ImageSet.SearchTermsAsJSON = DataHandler.FileDatabase.CustomSelection.ToJsonForSaving();
                DataHandler.FileDatabase.ImageSet.FolderSearchTermsAsJSON = DataHandler.FileDatabase.CustomSelection.FolderMetadata == null
                    ? string.Empty
                    : DataHandler.FileDatabase.CustomSelection.FolderMetadata.ToJsonForSaving(DataHandler.FileDatabase.CustomSelection.OlderVersionsCannotRestoreExactly());
                DataHandler.FileDatabase.UpdateSyncImageSetToDatabase();

                // ensure custom filter operator is synchronized in state for writing to user's registry
                State.CustomSelectionTermCombiningOperator = DataHandler.FileDatabase.CustomSelection.TermCombiningOperator;

                // Check if we should delete the DeletedFiles folder, and if so do it.
                // Note that we can only do this if we know where the DeletedFolder is,
                // i.e. because the datahandler and datahandler.FileDatabae is not null
                // That is why its in this if statement.
                // Not when the image set is only being reopened (undoing or redoing a check-in), as the user isn't closing it
                if (State.DeleteFolderManagement != DeleteFolderManagementEnum.ManualDelete && !isReopeningForUndo)
                {
                    DeleteTheDeletedFilesFolderIfNeeded();
                }
                // Save selection state
            }

            // persist user specific timelapse and template editor window position state to the registry
            if (Top > -10 && Left > -10)
            {
                State.TimelapseWindowPosition = new(new(Left, Top), new Size(Width, Height));
            }
            State.TimelapseWindowSize = new(Width, Height);

            //if (isCompleteShutdown && this.DataEntryControlPanel.IsVisible) // using the isCompleteShutdown flag wasn't working...
            if (DataEntryControlPanel.IsVisible)
            {
                // Save the layout only when we close an image set and the DataEntryControlPanel is visible, 
                // as otherwise it would be hidden the next time Timelapse is started
                this.AvalonLayout_TrySave(AvalonLayoutTags.LastUsed);
            }
            else if (isCompleteShutdown)
            {
                // If the data entry control panel is not visible, we should do a reduced layut save i.e.,
                // where we save ony the position and size of the main window and whether its maximized
                // This is useful for the situation where:
                // - the user has opened timelapse but not loaded an image set
                // - they moved/resized/ maximized the window
                // - they exited without loading an image set.
                // On reload, it will show the timelapse window at the former place/size/maximize state
                // The catch is that if there is a flaoting data entry window, that window will appear at its original place, i.e., where it was when
                // last used to analyze an image set. That is, it may be in an awkward position as it is not moved relative to the timelapse window. 
                // There is no real easy solution for that, except to make the (floating) data entry window always visible on loading (which I don't really want to do). But I don't expect it to be a big problem.
                this.AvalonLayout_TrySaveWindowPositionAndSizeAndMaximizeState(AvalonLayoutTags.LastUsed);
            }

            // persist user specific state to the registry
            // note that we have to set the bookmark scale and transform in the state, as it is not done elsewhere
            if (MarkableCanvas != null)
            {
                State.BookmarkScale = MarkableCanvas.GetBookmarkScale();
                State.BookmarkTranslation = MarkableCanvas.GetBookmarkTranslation();
            }
            
            // Clear the QuickPasteEntries from the ImageSet table and save its state, including the QuickPaste window position
            quickPasteEntries = null;
            if (quickPasteWindow != null)
            {
                State.QuickPasteWindowPosition = quickPasteWindow.Position;
            }

            // Save the state by writing it to the registry
            // Note that this gets called whenever we close an image set, and again when we exit Timelapse
            State.WriteSettingsToRegistry();

            if (false == isCompleteShutdown)
            {
                // This is just a close of the image set, so lets clean up some data structures

                // Clear the arguments, as we are starting a new session.
                Arguments = new(null);

                // SAULXXX
                // There was a memory leak somewhere. It was most evident when you open/close a large data set repeatedly, where
                // the amount of memory used went up every time. It seemed to be related to DataTables
                // The code below appeared to take care of a subset of the memory leak issues, but not everything.
                // FOr example, the memory profiler (dotMemory by JetBrains) suggests that far too many strings are allocated
                // e.g., the many RelativePaths are repeatedly allocated when opening a database
                // Needs to be investigated further
                DataHandler?.FileDatabase?.DisposeAsNeeded();
                DataHandler?.DisposeAsNeeded();
                DataEntryControls.DisposeAsNeeded();
            }
        }
        #endregion
    }
}
