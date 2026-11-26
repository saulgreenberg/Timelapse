using Timelapse.DebuggingSupport;
using Timelapse.Undo;

namespace Timelapse.Database
{
    // Filedatabase : Undo
    // - The undo history of the data edits made in this image set (see UndoPlan.md).
    //   As each opened image set has its own FileDatabase, the history starts empty whenever an image set is opened.
    public partial class FileDatabase
    {
        #region Undo history
        public UndoHistory UndoHistory { get; } = new();

        // The name of a data field as the user sees it (its label), for naming undo steps (e.g., "Edit Species")
        public string UndoFieldLabel(string dataLabel)
        {
            return GetControlFromControls(dataLabel)?.Label ?? dataLabel;
        }

        // Record a step in the undo history. Only call this after the step's edit was successfully written to the database.
        public void UndoRecord(UndoStep step)
        {
            bool recorded = UndoHistory.Record(step);
            if (UndoTiming.IsEnabled)
            {
                // Lets the timing log show what was recorded, to check recording and merging while testing
                UndoTiming.Note($"Undo recorded={recorded}: {step.Name} -> history {(UndoHistory.CanUndo ? UndoHistory.UndoName : "empty")}", UndoHistory.TotalCells);
            }
        }
        #endregion
    }
}
