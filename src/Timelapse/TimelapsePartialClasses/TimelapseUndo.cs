using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.Database;
using Timelapse.DataTables;
using Timelapse.Dialog;
using Timelapse.Enums;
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

        // The Undo Stack window (Options > Show Undo Stack), or null when it isn't open
        private UndoStackWindow undoStackWindow;
        #endregion

        #region Undo Stack window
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
                // Let any edit still being saved (e.g., the last keystroke) finish first, and end its step, so that it is the one undone
                await DataHandler.UndoWaitForPendingEditsAsync();
                UndoHistory history = fileDatabase.UndoHistory;
                history.Seal();
                UndoStep step = isUndo ? history.PeekUndo() : history.PeekRedo();
                if (step == null)
                {
                    ToastNotifier.ShowInformationByCursor(UndoNotAvailableMessage);
                    return;
                }

                // If the step changed a single file that isn't the one shown, show that file first, so the change can be seen
                UndoShowStepFileIfNeeded(fileDatabase, step);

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
                        if (step.ReselectAfterApplying)
                        {
                            // A bulk operation (e.g., a CSV import or date correction) can change which files are selected and their order,
                            // so reselect them, as the operation itself did afterwards. Selecting shows its own busy message.
                            await FilesSelectAndShowAsync();
                        }
                        else
                        {
                            UndoRefreshDisplay();
                        }
                        if (step.RowChanges.Any(change => change.Table == DBTables.Markers))
                        {
                            UndoRefreshMarkersOfShownFile();
                        }
                        StatusBar.SetMessage($"{(isUndo ? "Undid" : "Redid")}: {step.Name}");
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
            if (id < 0 || DataHandler.ImageCache.Current?.ID == id || fileDatabase.FileTable?.Find(id) is not ImageRow row)
            {
                return;
            }
            FileShow(fileDatabase.FileTable.IndexOf(row));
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
