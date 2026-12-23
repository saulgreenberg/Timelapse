using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.Database;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.QuickPaste;
using Timelapse.Undo;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Undo and redo of data edits (see UndoPlan.md): the Edit menu items, their shortcuts (in TimelapseKeyboardShortcuts),
    // and showing the result. Recording the edits is done where they are made; applying an undo to the data is in FileDatabaseUndo.
    public partial class TimelapseWindow
    {
        #region Private variables
        // Shown beside the cursor when there is nothing that can be undone or redone, e.g., after an operation that isn't undoable
        private const string UndoNotAvailableMessage = "Operation is not undoable";

        private bool isUndoOrRedoInProgress;

        // Undoing or redoing at least this many values shows the busy indicator (as for large updates, see FileDatabase.UpdateFilesCore)
        private const int UndoBusyIndicatorThreshold = 10000;

        // How long an undo or redo waits for an action that groups its edits (e.g., a QuickPaste) to finish recording them
        private const int UndoGroupWaitLimitMs = 3000;

        // The Undo/Redo operations window (Edit > Show Undo/Redo window...), or null when it isn't open
        private UndoStackWindow undoStackWindow;
        #endregion

        #region Undo/Redo operations window
        private void MenuItemShowUndoStack_Click(object sender, RoutedEventArgs e)
        {
            if (MenuItemShowUndoStack.IsChecked)
            {
                UndoStackWindowShow();
            }
            else
            {
                undoStackWindow?.Close();
            }
        }

        private void UndoStackWindowShow()
        {
            if (undoStackWindow == null)
            {
                // Its buttons use the same undo and redo as the Edit menu and the shortcut keys
                undoStackWindow = new(() => DataHandler?.FileDatabase, UndoOrRedoAsync) { Owner = this };
                // Closing the window (e.g., with its close button) unchecks the menu item
                undoStackWindow.Closed += (_, _) =>
                {
                    undoStackWindow = null;
                    MenuItemShowUndoStack.IsChecked = false;
                };
            }
            undoStackWindow.Show();
            undoStackWindow.Activate();
        }
        #endregion

        #region Menu callbacks
        private void MenuItemUndo_Click(object sender, RoutedEventArgs e)
        {
            UndoOrRedoAsync(true).ContinueWith(t => Trace.WriteLine(t.Exception), TaskContinuationOptions.OnlyOnFaulted);
        }

        private void MenuItemRedo_Click(object sender, RoutedEventArgs e)
        {
            UndoOrRedoAsync(false).ContinueWith(t => Trace.WriteLine(t.Exception), TaskContinuationOptions.OnlyOnFaulted);
        }

        // Called when the Edit menu opens: name the edit that Undo and Redo would act on, and grey them out when there is none
        private void UndoSetMenuItems()
        {
            UndoHistory history = DataHandler?.FileDatabase?.UndoHistory;
            bool isAvailable = history != null && !isUndoOrRedoInProgress && !BusyCancelIndicator.IsBusy;
            string undoName = isAvailable ? history.UndoName : null;
            string redoName = isAvailable ? history.RedoName : null;
            MenuItemUndo.IsEnabled = undoName != null;
            MenuItemRedo.IsEnabled = redoName != null;
            // Underscores in a step's name (e.g., from a field's label) are doubled, so they aren't taken as access keys
            MenuItemUndo.Header = undoName != null ? $"_Undo {undoName.Replace("_", "__")}" : "_Undo";
            MenuItemRedo.Header = redoName != null ? $"Re_do {redoName.Replace("_", "__")}" : "Re_do";
        }
        #endregion

        #region Undo or redo
        /// <summary>
        /// Undo the latest edit (isUndo) or redo the latest undone one, then show the result.
        /// If there's nothing to undo or redo, a brief notice is shown beside the cursor instead.
        /// </summary>
        private async Task UndoOrRedoAsync(bool isUndo)
        {
            FileDatabase fileDatabase = DataHandler?.FileDatabase;
            if (fileDatabase == null || isUndoOrRedoInProgress || BusyCancelIndicator.IsBusy)
            {
                return;
            }
            isUndoOrRedoInProgress = true;
            bool showBusy = false;
            try
            {
                // A folder data field saves its typing when it loses the focus, so move the focus out of it first: any typing is then saved
                // as a step, and is the one undone, as for the data entry fields
                UndoMoveFocusOutOfFolderData();

                // Let any edit still being saved (e.g., the last keystroke) finish first, and end its step, so that it is the one undone
                await DataHandler.UndoWaitForPendingEditsAsync();
                UndoHistory history = fileDatabase.UndoHistory;

                // Likewise let an action that groups its edits (e.g., a QuickPaste just done) finish recording them, as its group
                // is ended a moment later (see DataEntryHandler.UndoEndGroupAfterPendingEdits); otherwise the step before it would be undone.
                // A group still open after the time limit is left alone, and nothing is undone.
                Stopwatch groupWait = Stopwatch.StartNew();
                while (history.IsGroupOpen && groupWait.ElapsedMilliseconds < UndoGroupWaitLimitMs)
                {
                    await Task.Delay(10);
                }
                if (history.IsGroupOpen)
                {
                    ToastNotifier.ShowInformationByCursor(UndoNotAvailableMessage);
                    return;
                }
                history.Seal();
                UndoStep step = isUndo ? history.PeekUndo() : history.PeekRedo();
                if (step == null)
                {
                    ToastNotifier.ShowInformationByCursor(UndoNotAvailableMessage);
                    return;
                }

                // A check-in is undone and redone by putting back a copy of the whole database, and reopening the image set
                if (step.DatabaseSnapshot != null)
                {
                    await UndoOrRedoCheckInAsync(step, isUndo);
                    return;
                }

                // If the step changed a single file that isn't the one shown, show that file first, so the change can be seen.
                // Likewise, for a change to a folder's data, show an image in that folder, as the Folder data tab shows the current image's folder.
                UndoShowStepFileIfNeeded(fileDatabase, step);
                UndoShowStepFolderIfNeeded(fileDatabase, step);

                // Release the image cache's hold on any file whose record this removes (e.g., undoing a duplicate), while its row is still in memory:
                // the cache reads the shown file's ID, which a removed row no longer has, and an extracted frame's image may be moved aside
                foreach (RowChange change in step.RowChanges.Where(change => change.Table == DBTables.FileData && (isUndo ? change.Before : change.After) == null))
                {
                    if (long.TryParse(change.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out long removedId))
                    {
                        DataHandler.ImageCache.TryInvalidate(removedId);
                    }
                }

                // Undoing a deletion of files moves them back from the DeletedFiles folder. If some are no longer there, say so first,
                // and only undo if the user agrees (their data comes back, and they show as missing files).
                if (step.DeletedFiles != null)
                {
                    if (isUndo)
                    {
                        List<string> missingFiles = [.. step.DeletedFiles
                            .Where(file => !System.IO.File.Exists(file.SetAsidePath) && !System.IO.File.Exists(file.Path))
                            .Select(file => System.IO.Path.GetRelativePath(fileDatabase.RootPathToImages, file.Path))];
                        if (missingFiles.Count > 0 && !Dialogs.UndoDeletedFilesMissingDialog(this, step.Name, missingFiles, step.DeletedFiles.Count))
                        {
                            return;
                        }
                    }
                    // Release the image cache's hold on the files, so they can be moved (as deleting them does)
                    foreach (FileSetAside file in step.DeletedFiles)
                    {
                        DataHandler.ImageCache.TryInvalidate(file.FileId);
                    }
                    GC.Collect();
                }

                // A large step (e.g., a Copy to all or CSV import) can take a while, so show the busy indicator, with each stage as its message.
                // The work itself runs on background threads (see UndoApplyAsync), so the indicator stays responsive.
                // As elsewhere, the indicator only appears if the work takes longer than a moment.
                showBusy = step.CellCount >= UndoBusyIndicatorThreshold || step.ReselectAfterApplying;
                if (showBusy)
                {
                    BusyCancelIndicator.Reset(true);
                    BusyCancelIndicator.IsIndeterminate = true;
                    BusyCancelIndicator.CancelButtonIsEnabled = false;
                    BusyCancelIndicator.CancelButtonText = "Please wait...";
                }
                string doing = isUndo ? "Undoing" : "Redoing";
                // An undo can bring back files to an empty image set (e.g., undoing deleting all files and their data), and a redo can remove them all.
                // Either way, the menus and controls (disabled while the image set is empty) are then enabled or disabled to match.
                bool wasEmpty = fileDatabase.CountAllCurrentlySelectedFiles == 0;
                UndoApplyResult result = await fileDatabase.UndoApplyAsync(step, isUndo, showBusy
                    ? stage => BusyCancelIndicator.Message = stage switch
                    {
                        UndoApplyStage.Checking => $"{doing} '{step.Name}'.{Environment.NewLine}Checking that its {step.CellCount:N0} values haven't been changed since...",
                        UndoApplyStage.Writing => $"{doing} '{step.Name}'.{Environment.NewLine}Updating the database...",
                        _ => $"{doing} '{step.Name}'.{Environment.NewLine}Updating the files...",
                    }
                    : null);
                switch (result)
                {
                    case UndoApplyResult.Applied:
                        UndoShowTabOfStep(step);
                        if (step.CreatedFile != null)
                        {
                            UndoMoveCreatedFile(step, isUndo);
                        }
                        if (step.DeletedFiles != null)
                        {
                            await UndoMoveDeletedFilesAsync(step, isUndo);
                        }
                        if (step.ReselectAfterApplying && !fileDatabase.UndoIsFileTableUpdatedInPlace)
                        {
                            // A bulk operation (e.g., a CSV import or date correction) can change which files are selected and their order,
                            // so reselect them, as the operation itself did afterwards. Selecting shows its own busy message.
                            // Show the file the step names, if any (e.g., the original after undoing a duplicate), as the one shown may no longer exist
                            long fileToShow = isUndo ? step.FileToShowAfterUndo : step.FileToShowAfterRedo;
                            if (fileToShow >= 0)
                            {
                                await FilesSelectAndShowAsync(fileToShow, DataHandler.FileDatabase.FileSelectionEnum);
                            }
                            else
                            {
                                await FilesSelectAndShowAsync();
                            }
                        }
                        else if (step.RowChanges.Any(change => change.Table == DBTables.FileData))
                        {
                            // A record added or removed without reselecting (e.g., Duplicate record, or Delete data while the same files are selected):
                            // the in-memory file table was updated directly
                            await UndoShowAfterFileTableChangedAsync(step, isUndo);
                        }
                        else
                        {
                            UndoRefreshDisplay();
                        }
                        if (step.RowChanges.Any(change => change.Table == DBTables.Markers))
                        {
                            UndoRefreshMarkersOfShownFile();
                        }
                        if (wasEmpty != (DataHandler.FileDatabase.CountAllCurrentlySelectedFiles == 0))
                        {
                            EnableOrDisableMenusAndControls();
                        }
                        UndoRefreshFolderData(step);
                        UndoFlashChangedFields(step);
                        StatusBar.SetMessage($"{(isUndo ? "Undid" : "Redid")}: {step.Name}");
                        UndoNoticeIfStepFilesNotSelected(fileDatabase, step, isUndo);
                        break;
                    case UndoApplyResult.Changed:
                        history.Clear("The data was changed in another way after the edit was made");
                        ToastNotifier.ShowInformationByCursor(UndoNotAvailableMessage);
                        StatusBar.SetMessage($"Could not {(isUndo ? "undo" : "redo")} '{step.Name}', as its data was since changed in another way. Nothing was changed. Undo is no longer available for earlier edits.");
                        break;
                    case UndoApplyResult.Failed:
                        history.Clear($"The {(isUndo ? "undo" : "redo")} could not be saved");
                        StatusBar.SetMessage($"Could not {(isUndo ? "undo" : "redo")} '{step.Name}', as it could not be saved. Nothing was changed.");
                        break;
                }
            }
            finally
            {
                if (showBusy)
                {
                    BusyCancelIndicator.Reset(false);
                }
                isUndoOrRedoInProgress = false;
            }
        }

        // Show the tab where the step's change can be seen: the Folder data tab (and the level's tab within it) for a change to folder data,
        // or the View images tab for a change to files when the Folder data or Instructions tab is shown. The Data table also shows files' data,
        // so it is left as it is.
        private void UndoShowTabOfStep(UndoStep step)
        {
            List<int> folderLevels = [.. step.RowChanges.Select(change => FileDatabase.UndoTryGetFolderLevel(change.Table, out int level) ? level : -1)
                .Where(level => level >= 0).Distinct()];
            bool isFileChange = step.Changes.Count > 0 || step.RowChanges.Any(change => !FileDatabase.UndoTryGetFolderLevel(change.Table, out _));
            if (folderLevels.Count > 0 && !isFileChange)
            {
                // A tab selects itself when keyboard focus goes into it, so the focus was moved out of the folder data before undoing
                // (see UndoOrRedoAsync). The level's tab is selected again once the refresh after the undo is done, in case anything in it moves the focus.
                FolderMetadataPane.IsSelected = true;
                MetadataUI.SelectLevelTab(folderLevels[0]);
                int level = folderLevels[0];
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => MetadataUI.SelectLevelTab(level)));
            }
            else if (isFileChange && (FolderMetadataPane.IsSelected || InstructionPane.IsSelected))
            {
                ImageSetPane.IsSelected = true;
            }
        }

        // Move the keyboard focus out of the folder data fields, if it is in one (which saves any typing in it): to the image if it is shown,
        // otherwise to the window, so that keys (e.g., the next Ctrl+Z) still reach Timelapse. (The image can't take the focus while it is hidden,
        // e.g., when the Folder data tab is shown.)
        private void UndoMoveFocusOutOfFolderData()
        {
            if (!MetadataUI.IsKeyboardFocusWithin)
            {
                return;
            }
            Keyboard.ClearFocus();
            // The window remembers its last focused element, and would give it the focus back, so forget it
            FocusManager.SetFocusedElement(this, null);
            if (MarkableCanvas.IsVisible)
            {
                Keyboard.Focus(MarkableCanvas);
            }
            else
            {
                Focus();
            }
        }

        // For a step that changed a folder's data, show the first image in that folder if the current image is in another folder at that level,
        // as the Folder data tab's next and previous folder buttons do. Not in the Overview, which shows the selected images instead.
        private void UndoShowStepFolderIfNeeded(FileDatabase fileDatabase, UndoStep step)
        {
            if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                return;
            }
            RowChange folderChange = step.RowChanges.FirstOrDefault(change => FileDatabase.UndoTryGetFolderLevel(change.Table, out _));
            if (folderChange == null || !FileDatabase.UndoTryGetFolderLevel(folderChange.Table, out int level)
                || string.Equals(MetadataUI.GetFolderOfLevel(level), folderChange.Key, StringComparison.Ordinal))
            {
                return;
            }
            int fileIndex = fileDatabase.FindFirstImageWithRootRelativePath(folderChange.Key);
            if (fileIndex >= 0)
            {
                FileShow(fileIndex);
            }
        }

        // Briefly flash the fields the step changed, with the green flash used when pasting, so the change is easy to see:
        // the shown file's fields (or in the Overview, those of any file), and the fields of a folder's data
        private void UndoFlashChangedFields(UndoStep step)
        {
            long shownId = DataHandler?.ImageCache?.Current?.ID ?? -1;
            bool isOverview = MarkableCanvas.IsThumbnailGridVirtualizedVisible;
            HashSet<string> fileLabels = [.. step.Changes.Where(change => isOverview || change.Id == shownId).Select(change => change.DataLabel)];
            foreach (string dataLabel in fileLabels)
            {
                if (DataEntryControls.ControlsByDataLabelThatAreVisible.TryGetValue(dataLabel, out ControlsDataEntry.DataEntryControl control))
                {
                    control.FlashContentControl(FlashEnum.UsePasteFlash);
                }
            }
            foreach (RowChange change in step.RowChanges)
            {
                if (FileDatabase.UndoTryGetFolderLevel(change.Table, out int level))
                {
                    MetadataUI.FlashFields(level, (change.After ?? change.Before).Keys);
                }
            }
        }

        // In the single-file view, show the file a step changed, if it changed only one file, and that file is in the selection but not shown.
        // The files are those of its field changes, and of any Markers rows it changed (e.g., removing a marker from a counter already at 0).
        private void UndoShowStepFileIfNeeded(FileDatabase fileDatabase, UndoStep step)
        {
            if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                return;
            }
            IEnumerable<long> ids = step.Changes.Select(change => change.Id)
                .Concat(step.RowChanges.Where(change => change.Table == DBTables.Markers).Select(change => long.Parse(change.Key, CultureInfo.InvariantCulture)));
            long id = -1;
            foreach (long changedId in ids)
            {
                if (id >= 0 && changedId != id)
                {
                    return;
                }
                id = changedId;
            }
            if (id < 0 || DataHandler.ImageCache.Current?.ID == id || fileDatabase.FileTable?.Find(id) is not { } row)
            {
                return;
            }
            FileShow(fileDatabase.FileTable.IndexOf(row));
        }

        // If none of the files whose fields or markers the step changed is in the current selection (e.g., other files were selected since),
        // nothing visibly changes, so say so briefly beside the cursor. Otherwise the undo could seem to have done nothing.
        // Not for steps that add or remove files (e.g., deleting files or their data), whose files may no longer exist.
        private void UndoNoticeIfStepFilesNotSelected(FileDatabase fileDatabase, UndoStep step, bool isUndo)
        {
            if (step.RowChanges.Any(change => change.Table == DBTables.FileData))
            {
                return;
            }
            // Listed once, as parsing the marker keys each time the ids are checked and counted would repeat that work
            List<long> ids = [.. step.Changes.Select(change => change.Id)
                .Concat(step.RowChanges.Where(change => change.Table == DBTables.Markers).Select(change => long.Parse(change.Key, CultureInfo.InvariantCulture)))];
            // Stop at the first file that is selected, as usually one is; count the files only when none is
            if (ids.Count == 0 || ids.Any(id => fileDatabase.FileTable?.Find(id) != null))
            {
                return;
            }
            int count = ids.Distinct().Count();
            string files = count == 1 ? "a file that isn't" : $"{count:N0} files that aren't";
            ToastNotifier.ShowInformationByCursor($"{(isUndo ? "Undid" : "Redid")} '{step.Name}' for {files} in the current selection");
        }

        // Reload and redraw the markers of the file shown in the single-image view: after an undo or redo changed markers, and
        // when returning from the Overview (see SwitchedToSingleImagesView). In the Overview, an undo only refreshes the fields, and
        // the image is hidden there, so its markers are redrawn once it is shown again at its size.
        private void UndoRefreshMarkersOfShownFile()
        {
            if (DataHandler?.ImageCache?.Current == null)
            {
                return;
            }
            markersOnCurrentFile = DataHandler.FileDatabase.MarkersGetMarkersForCurrentFile(DataHandler.ImageCache.Current.ID);
            MarkableCanvas_UpdateMarkers();
        }

        // After a record was added to or removed from the in-memory file table (see FileDatabase.UndoUpdateFileTableRows), show the file the step
        // names, as duplicating a record does: reset the slider to the new file count, then show the file. In the Overview, whose grid shows
        // the file table, the files are reselected instead.
        private async Task UndoShowAfterFileTableChangedAsync(UndoStep step, bool isUndo)
        {
            long fileToShow = isUndo ? step.FileToShowAfterUndo : step.FileToShowAfterRedo;
            Func<int, int> newPosition = DataHandler.FileDatabase.UndoTakeFileTablePositionMap();
            if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                // Update the Overview in place, as duplicating does, as reselecting can be slow with many files. Reselect only if that fails.
                int currentRow = fileToShow >= 0 && DataHandler.FileDatabase.FileTable.Find(fileToShow) is { } shown
                    ? DataHandler.FileDatabase.FileTable.IndexOf(shown)
                    : newPosition?.Invoke(Math.Max(0, DataHandler.ImageCache.CurrentRow)) ?? 0;
                if (newPosition != null && TryUpdatePositionsAfterFileTableChanged(newPosition, currentRow))
                {
                    Episodes.Episodes.Reset();
                    return;
                }
                await (fileToShow >= 0 ? FilesSelectAndShowAsync(fileToShow, DataHandler.FileDatabase.FileSelectionEnum) : FilesSelectAndShowAsync());
                return;
            }
            Episodes.Episodes.Reset();
            FileNavigatorSliderReset();
            int index = fileToShow >= 0 && DataHandler.FileDatabase.FileTable.Find(fileToShow) is { } row
                ? DataHandler.FileDatabase.FileTable.IndexOf(row)
                : Math.Min(Math.Max(0, DataHandler.ImageCache.CurrentRow), DataHandler.FileDatabase.FileTable.RowCount - 1);
            if (index >= 0)
            {
                FileShow(index, true);
            }
        }

        // Undoing a step that created a file (e.g., Extract video frame) moves that file aside, into the DeletedFiles folder; redoing moves it back.
        // A file that can't be moved is left where it is, with a status bar note: the data was still undone or redone.
        private void UndoMoveCreatedFile(UndoStep step, bool isUndo)
        {
            // The image cache has already released the file (see UndoOrRedoAsync)
            string from = isUndo ? step.CreatedFile.Path : step.CreatedFile.SetAsidePath;
            string to = isUndo ? step.CreatedFile.SetAsidePath : step.CreatedFile.Path;
            bool isMoved = false;
            try
            {
                if (System.IO.Path.GetDirectoryName(to) is { } toFolder)
                {
                    System.IO.Directory.CreateDirectory(toFolder);
                }
                isMoved = !System.IO.File.Exists(to) && Util.FilesFolders.TryMoveFileIfExists(from, to);
            }
            catch (Exception exception)
            {
                DebuggingSupport.TracePrint.CatchException(exception.Message);
            }
            if (!isMoved)
            {
                StatusBar.SetMessage($"The file {System.IO.Path.GetFileName(from)} could not be moved to {System.IO.Path.GetDirectoryName(to)}, so it was left where it is.");
            }
        }

        // Undo or redo a check-in (see FileDatabase.UndoRecordCheckIn): after the user agrees, close the image set, swap the database with its copy
        // from just before the check-in (undo) or just after it (redo), and reopen the image set, which carries on with the same undo history.
        // The swap renames the files (quick whatever their size, as the copies are on the same drive): the database is set aside under the other
        // copy's path, then the copy takes its place. If that fails (e.g., another program has the database open), the image set is reopened unchanged.
        private async Task UndoOrRedoCheckInAsync(UndoStep step, bool isUndo)
        {
            string copyPath = isUndo ? step.DatabaseSnapshot.BeforePath : step.DatabaseSnapshot.AfterPath;
            string setAsidePath = isUndo ? step.DatabaseSnapshot.AfterPath : step.DatabaseSnapshot.BeforePath;
            if (!System.IO.File.Exists(copyPath))
            {
                Dialogs.UndoCheckInCopyMissingDialog(this, step.Name, copyPath);
                return;
            }
            if (!Dialogs.UndoCheckInConfirmDialog(this, step.Name, isUndo))
            {
                return;
            }

            string databasePath = DataHandler.FileDatabase.FilePath;
            string templatePath = templateDatabase?.FilePath;
            UndoHistory history = DataHandler.FileDatabase.UndoHistory;
            // The image set's notes (log) and QuickPaste entries aren't undo steps, so they are kept as they are now, rather than going back
            // to those in the copy. Both are saved to the image set whenever they change, so these are their current values.
            string keptLog = DataHandler.FileDatabase.ImageSet.Log;
            string keptQuickPasteJson = DataHandler.FileDatabase.ImageSet.QuickPasteAsJSON;
            // The bounding box display threshold is kept too, but only if the user changed it since the check-in (or its last undo or redo):
            // otherwise it goes back to the copy's, as the check-in itself resets it (see DatabaseSnapshot)
            DatabaseSnapshot snapshot = step.DatabaseSnapshot;
            float? currentThreshold = DataHandler.FileDatabase.UndoGetBoundingBoxThreshold();
            float? leftThreshold = isUndo ? snapshot.BoundingBoxThresholdAfter : snapshot.BoundingBoxThresholdBefore;
            bool isThresholdKept = currentThreshold.HasValue && leftThreshold.HasValue && !currentThreshold.Value.Equals(leftThreshold.Value);
            Mouse.OverrideCursor = Cursors.Wait;
            CloseImageSet(isReopeningForUndo: true);

            bool isReplaced = false;
            bool isSetAside = false;
            try
            {
                System.IO.File.Move(databasePath, setAsidePath, false);
                isSetAside = true;
                System.IO.File.Move(copyPath, databasePath, false);
                isReplaced = true;
            }
            catch (Exception exception)
            {
                DebuggingSupport.TracePrint.CatchException(exception.Message);
                if (isSetAside)
                {
                    // Put the database back, so the image set reopens unchanged
                    try
                    {
                        System.IO.File.Move(setAsidePath, databasePath, false);
                    }
                    catch (Exception moveBackException)
                    {
                        DebuggingSupport.TracePrint.CatchException(moveBackException.Message);
                    }
                }
            }

            if (!System.IO.File.Exists(databasePath))
            {
                // Neither the copy nor the database itself could be put in place, so the database is only under the set-aside name.
                // Don't reopen, as opening a missing database creates a new, empty one. Keep both files, and say where the data is.
                Mouse.OverrideCursor = null;
                global::Timelapse.Database.FileDatabase.UndoKeepDatabaseCopy(setAsidePath);
                global::Timelapse.Database.FileDatabase.UndoKeepDatabaseCopy(copyPath);
                Dialogs.UndoCheckInDatabaseMissingDialog(this, step.Name, databasePath, setAsidePath);
                return;
            }

            // With the busy indicator showing, as for any other open, so the integrity check (which runs when the database was swapped,
            // and can take over a minute on a network drive) runs in the background and can be skipped with "Skip this test".
            // The reopen itself can't be cancelled, as that would leave the image set closed partway through the undo or redo.
            Tuple<bool, string> opened = await OpenImageSetWithBusyIndicatorAsync(
                () => TryOpenTemplateAndBeginLoadFoldersAsync(templatePath, databasePath, false, allowCancel: false, allowSkipIntegrityCheck: true)).ConfigureAwait(true);
            Mouse.OverrideCursor = null;
            if (!opened.Item1 || DataHandler?.FileDatabase == null)
            {
                // The undo history went with the image set. If the swap was done, the database as it was is now only in the set-aside copy,
                // so keep that copy (it is otherwise deleted when the image set closes), and say where it is.
                string kept = string.Empty;
                if (isReplaced)
                {
                    global::Timelapse.Database.FileDatabase.UndoKeepDatabaseCopy(setAsidePath);
                    kept = $" The database as it was before is kept in {setAsidePath}";
                }
                StatusBar.SetMessage($"The image set could not be reopened after {(isUndo ? "undoing" : "redoing")} '{step.Name}'. Open it again to continue.{kept}");
                return;
            }
            DataHandler.FileDatabase.UndoAdoptHistory(history);
            if (!isReplaced)
            {
                StatusBar.SetMessage($"Could not {(isUndo ? "undo" : "redo")} '{step.Name}', as the database could not be replaced (another program may have it open). Nothing was changed.");
                return;
            }

            // Put back the notes and QuickPaste entries kept above
            DataHandler.FileDatabase.ImageSet.Log = keptLog;
            DataHandler.FileDatabase.ImageSet.QuickPasteAsJSON = keptQuickPasteJson;
            quickPasteEntries = QuickPasteOperations.QuickPasteEntriesFromJSON(DataHandler.FileDatabase, keptQuickPasteJson);
            QuickPasteRefreshWindowAndJSON();
            if (isThresholdKept && DataHandler.FileDatabase.TrySetBoundingBoxDisplayThreshold(currentThreshold.Value))
            {
                State.BoundingBoxDisplayThresholdResetToValueInDataBase();
            }
            // The database set aside holds the threshold as it was; the one now in place, the threshold now stored
            float? nowThreshold = DataHandler.FileDatabase.UndoGetBoundingBoxThreshold();
            if (isUndo)
            {
                snapshot.BoundingBoxThresholdAfter = currentThreshold;
                snapshot.BoundingBoxThresholdBefore = nowThreshold;
            }
            else
            {
                snapshot.BoundingBoxThresholdBefore = currentThreshold;
                snapshot.BoundingBoxThresholdAfter = nowThreshold;
            }
            if (isUndo && ReferenceEquals(history.PeekUndo(), step))
            {
                history.UndoApplied(step);
            }
            else if (!isUndo && ReferenceEquals(history.PeekRedo(), step))
            {
                history.RedoApplied(step);
            }
            StatusBar.SetMessage($"{(isUndo ? "Undid" : "Redid")}: {step.Name}");
        }

        // Undoing a deletion of files moves them back from the DeletedFiles folder to where they were; redoing it moves them there again.
        // A file is moved only if it is where it is expected, and nothing is in its way (e.g., a file put back by hand is left alone).
        // Files that can't be moved stay where they are, with a status bar note: the data was still undone or redone.
        // The files are moved on a background thread, as there can be many.
        private async Task UndoMoveDeletedFilesAsync(UndoStep step, bool isUndo)
        {
            List<string> notMoved = await Task.Run(() =>
            {
                List<string> failed = [];
                foreach (FileSetAside file in step.DeletedFiles)
                {
                    string from = isUndo ? file.SetAsidePath : file.Path;
                    string to = isUndo ? file.Path : file.SetAsidePath;
                    if (!System.IO.File.Exists(from) || System.IO.File.Exists(to))
                    {
                        // Already where it should be (or gone): only a file in the way of one that is there is a problem
                        if (System.IO.File.Exists(from))
                        {
                            failed.Add(System.IO.Path.GetFileName(from));
                        }
                        continue;
                    }
                    try
                    {
                        if (System.IO.Path.GetDirectoryName(to) is { } toFolder)
                        {
                            System.IO.Directory.CreateDirectory(toFolder);
                        }
                        if (!Util.FilesFolders.TryMoveFileIfExists(from, to))
                        {
                            failed.Add(System.IO.Path.GetFileName(from));
                        }
                    }
                    catch (Exception exception)
                    {
                        DebuggingSupport.TracePrint.CatchException(exception.Message);
                        failed.Add(System.IO.Path.GetFileName(from));
                    }
                }
                return failed;
            });
            if (notMoved.Count > 0)
            {
                string which = notMoved.Count == 1 ? $"The file {notMoved[0]}" : $"{notMoved.Count:N0} files (e.g., {notMoved[0]})";
                StatusBar.SetMessage($"{which} could not be moved {(isUndo ? "back from" : "to")} the {Constant.File.DeletedFilesFolder} folder, so {(notMoved.Count == 1 ? "it was" : "they were")} left where {(notMoved.Count == 1 ? "it is" : "they are")}.");
            }
        }

        // Show the folder data fields a step changed with their values now. The folder tables have been reloaded (see FileDatabase.UndoReloadInMemoryTables),
        // so setting a field to its value doesn't save it again: saving a folder field stops when the value is already the one held.
        private void UndoRefreshFolderData(UndoStep step)
        {
            MetadataDataHandler?.IsProgrammaticControlUpdate = true;
            try
            {
                // Each folder level's panel shows its folder's data afresh: its fields' values, or the button to create it if it was removed
                foreach (int level in step.RowChanges.Select(change => FileDatabase.UndoTryGetFolderLevel(change.Table, out int level) ? level : -1).Where(level => level >= 0).Distinct())
                {
                    MetadataUI.RefreshAfterUndo(level);
                }
            }
            finally
            {
                MetadataDataHandler?.IsProgrammaticControlUpdate = false;
            }
        }

        // Show the values now in the data: the shown file's fields, or in the Overview, the fields of the selected files
        private void UndoRefreshDisplay()
        {
            if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                DataEntryControls.SetEnableState(ControlsEnableStateEnum.MultipleImageView, MarkableCanvas.ThumbnailGridVirtualized.SelectedCount());
            }
            else if (DataHandler.ImageCache.CurrentRow >= 0)
            {
                FileShow(DataHandler.ImageCache.CurrentRow, true);
            }
        }
        #endregion
    }
}
