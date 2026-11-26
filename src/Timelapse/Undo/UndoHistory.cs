using System;
using System.Collections.Generic;
using System.Threading;

namespace Timelapse.Undo
{
    /// <summary>
    /// The undo and redo history of the data edits made in one open image set (see UndoPlan.md).
    /// It only keeps the record: applying an undo or redo to the database and the screen is done elsewhere,
    /// which then calls UndoApplied / RedoApplied (or Clear, if it couldn't be applied).
    /// All methods are thread-safe, as some edits are recorded from a background thread.
    /// </summary>
    public class UndoHistory
    {
        #region Constants and static
        public const int DefaultMaximumSteps = 100;
        public const int DefaultMaximumCells = 2_000_000;

        // Temporary switch for timing comparisons (see UndoPlan.md, P1.0 and P1.9):
        // setting the environment variable TIMELAPSE_UNDO to 0 turns recording off.
        public static readonly bool IsRecordingEnabled = Environment.GetEnvironmentVariable("TIMELAPSE_UNDO") != "0";

        // Raised (with the changed history as sender) after any history's steps change: a step recorded or merged,
        // undone or redone, or the history cleared. It may be raised on a background thread, and many times in a row
        // (e.g., once per keystroke), so a listener such as the Undo Stack window should marshal to its own thread and
        // batch its updates. Static, so a listener keeps working when a new image set (and so a new history) is opened.
        public static event EventHandler Changed;
        #endregion

        #region Properties
        public int MaximumSteps { get; }
        public int MaximumCells { get; }

        public bool CanUndo { get { lock (historyLock) { return undoSteps.Count > 0; } } }
        public bool CanRedo { get { lock (historyLock) { return redoSteps.Count > 0; } } }
        public string UndoName { get { lock (historyLock) { return undoSteps.Count > 0 ? undoSteps[^1].Name : null; } } }
        public string RedoName { get { lock (historyLock) { return redoSteps.Count > 0 ? redoSteps[^1].Name : null; } } }

        // The number of recorded cells across both stacks, which the cell limit applies to
        public int TotalCells { get { lock (historyLock) { return totalCells; } } }

        // Why the history was last cleared (e.g., "Recognitions were imported"), for status messages and debugging
        public string LastClearReason { get { lock (historyLock) { return lastClearReason; } } }
        #endregion

        #region Private variables
        private readonly Lock historyLock = new();

        // The most recent step is last in each list
        private readonly List<UndoStep> undoSteps = [];
        private readonly List<UndoStep> redoSteps = [];
        private int totalCells;
        private string lastClearReason;

        // While a group is open, recorded steps are collected into this one step.
        // If it grows too large to keep, it discards its remaining steps until it is ended.
        private UndoStep openGroup;
        private bool isOpenGroupTooLarge;
        #endregion

        #region Constructor
        public UndoHistory(int maximumSteps = DefaultMaximumSteps, int maximumCells = DefaultMaximumCells)
        {
            MaximumSteps = maximumSteps;
            MaximumCells = maximumCells;
        }
        #endregion

        #region Public methods: Record, Seal
        /// <summary>
        /// Record a step after its edit was successfully written. Any redo history is discarded.
        /// If the latest step is unsealed and has the same non-null merge key, the step is merged into it.
        /// Returns false if nothing was recorded: recording is off, every change was a no-op,
        /// or the step was too large to keep (in which case the whole history is cleared, so no older step can be undone past it).
        /// </summary>
        public bool Record(UndoStep step)
        {
            if (!IsRecordingEnabled || step == null || step.CellCount == 0)
            {
                return false;
            }
            // Listeners are told once the lock is released
            bool isChanged = false;
            try
            {
                lock (historyLock)
                {
                    isChanged = true;
                    return RecordLocked(step);
                }
            }
            finally
            {
                if (isChanged)
                {
                    Changed?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        // The body of Record. Call only while holding historyLock.
        private bool RecordLocked(UndoStep step)
        {
            {
                if (openGroup != null)
                {
                    // A group that grows too large can't be undone, and neither can anything before it.
                    // The group stays open but discards the rest of its steps, so they aren't recorded separately.
                    if (isOpenGroupTooLarge)
                    {
                        return false;
                    }
                    if (openGroup.CellCount + step.CellCount > MaximumCells)
                    {
                        UndoStep group = openGroup;
                        ClearLocked("An action was too large to undo");
                        openGroup = new(group.Name, []);
                        isOpenGroupTooLarge = true;
                        return false;
                    }
                    openGroup.Merge(step);
                    return true;
                }
                if (step.CellCount > MaximumCells)
                {
                    ClearLocked("An action was too large to undo");
                    return false;
                }

                ClearRedoLocked();
                UndoStep latest = undoSteps.Count > 0 ? undoSteps[^1] : null;
                if (latest is { IsSealed: false } && step.MergeKey != null && string.Equals(latest.MergeKey, step.MergeKey, StringComparison.Ordinal))
                {
                    totalCells -= latest.CellCount;
                    latest.Merge(step);
                    totalCells += latest.CellCount;
                }
                else
                {
                    if (latest != null)
                    {
                        latest.IsSealed = true;
                    }
                    undoSteps.Add(step);
                    totalCells += step.CellCount;
                }
                TrimLocked();
                return true;
            }
        }

        /// <summary>
        /// Seal the latest step, so the next recorded step starts a new one even if it has the same merge key.
        /// Called when the user moves to another file or field, when a data entry control loses focus, and so on.
        /// </summary>
        public void Seal()
        {
            lock (historyLock)
            {
                if (undoSteps.Count > 0)
                {
                    undoSteps[^1].IsSealed = true;
                }
            }
        }
        #endregion

        #region Public methods: Groups
        /// <summary>
        /// Start collecting recorded steps into one step with the given name, e.g., the several fields set by a QuickPaste.
        /// Groups can't be nested: while one is open, a second BeginGroup is ignored (and returns false).
        /// </summary>
        public bool BeginGroup(string name)
        {
            lock (historyLock)
            {
                if (openGroup != null)
                {
                    return false;
                }
                openGroup = new(name, []);
                return true;
            }
        }

        /// <summary>
        /// Stop collecting, and record the group as one step if it has any changes. The group is sealed.
        /// Returns whether a step was recorded.
        /// </summary>
        public bool EndGroup()
        {
            UndoStep group;
            bool wasTooLarge;
            lock (historyLock)
            {
                group = openGroup;
                wasTooLarge = isOpenGroupTooLarge;
                openGroup = null;
                isOpenGroupTooLarge = false;
            }
            if (group == null || wasTooLarge || group.CellCount == 0)
            {
                return false;
            }
            bool recorded = Record(group);
            Seal();
            return recorded;
        }

        public bool IsGroupOpen { get { lock (historyLock) { return openGroup != null; } } }
        #endregion

        #region Public methods: Undo and redo bookkeeping
        // The step that Undo would undo, or null. The caller applies its old values, then calls UndoApplied.
        public UndoStep PeekUndo()
        {
            lock (historyLock)
            {
                return undoSteps.Count > 0 ? undoSteps[^1] : null;
            }
        }

        // The step that Redo would redo, or null. The caller applies its new values, then calls RedoApplied.
        public UndoStep PeekRedo()
        {
            lock (historyLock)
            {
                return redoSteps.Count > 0 ? redoSteps[^1] : null;
            }
        }

        // Move the step that was just undone from the undo stack to the redo stack
        public void UndoApplied(UndoStep step)
        {
            lock (historyLock)
            {
                if (undoSteps.Count == 0 || !ReferenceEquals(undoSteps[^1], step))
                {
                    throw new InvalidOperationException("UndoApplied must be given the step returned by PeekUndo.");
                }
                step.IsSealed = true;
                undoSteps.RemoveAt(undoSteps.Count - 1);
                redoSteps.Add(step);
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        // Move the step that was just redone from the redo stack back to the undo stack
        public void RedoApplied(UndoStep step)
        {
            lock (historyLock)
            {
                if (redoSteps.Count == 0 || !ReferenceEquals(redoSteps[^1], step))
                {
                    throw new InvalidOperationException("RedoApplied must be given the step returned by PeekRedo.");
                }
                redoSteps.RemoveAt(redoSteps.Count - 1);
                undoSteps.Add(step);
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// A copy of the steps, for display: the steps that can be undone, most recent first,
        /// and the steps that can be redone, the next one to redo first.
        /// </summary>
        public (List<UndoStep> UndoSteps, List<UndoStep> RedoSteps) GetSteps()
        {
            lock (historyLock)
            {
                List<UndoStep> undo = [.. undoSteps];
                undo.Reverse();
                List<UndoStep> redo = [.. redoSteps];
                redo.Reverse();
                return (undo, redo);
            }
        }
        #endregion

        #region Public methods: Clear
        /// <summary>
        /// Discard all undo and redo history, e.g., after an operation that isn't recorded,
        /// or when an undo couldn't be applied. Any open group is discarded too.
        /// </summary>
        public void Clear(string reason)
        {
            bool hadSteps;
            lock (historyLock)
            {
                hadSteps = undoSteps.Count > 0 || redoSteps.Count > 0;
                ClearLocked(reason);
            }
            // Clear is called after every operation that isn't undoable, so listeners are only told if something was actually removed
            if (hadSteps)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        #endregion

        #region Private methods (call only while holding historyLock)
        private void ClearLocked(string reason)
        {
            undoSteps.Clear();
            redoSteps.Clear();
            openGroup = null;
            isOpenGroupTooLarge = false;
            totalCells = 0;
            lastClearReason = reason;
        }

        private void ClearRedoLocked()
        {
            foreach (UndoStep step in redoSteps)
            {
                totalCells -= step.CellCount;
            }
            redoSteps.Clear();
        }

        // Drop the oldest steps until the history is within its limits. The newest step is always kept,
        // as Record has already rejected any step larger than the cell limit on its own.
        private void TrimLocked()
        {
            while (undoSteps.Count > 1 && (undoSteps.Count > MaximumSteps || totalCells > MaximumCells))
            {
                totalCells -= undoSteps[0].CellCount;
                undoSteps.RemoveAt(0);
            }
        }
        #endregion
    }
}
