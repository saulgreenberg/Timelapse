using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Timelapse.Constant;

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

        // Raised (with the changed history as sender) after any history's steps change: a step recorded or merged,
        // undone or redone, or the history cleared. It may be raised on a background thread, and many times in a row
        // (e.g., once per keystroke), so a listener such as the Undo/Redo operations window should marshal to its own thread and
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

        // While the Folder editor is open, clearing is held back (see BeginDeferringClears): the reasons of the clears asked for meanwhile
        private bool isDeferringClears;
        private string pendingClearReason;
        private string pendingPathClearReason;
        private bool wasRecordedWhileDeferring;

        // The open groups, by id. While an action's group is open, the steps recorded by that action (see currentGroupId) are collected
        // into its one step. A group that grows too large to keep discards its remaining steps until it is ended.
        // Several can be open at once: an action's group is ended a moment after the action (once its writes are done), and another
        // action may start meanwhile (e.g., a marker click just after a QuickPaste). Each action's steps go into its own group.
        private sealed class OpenGroup(UndoStep step)
        {
            public UndoStep Step { get; set; } = step;
            public bool IsTooLarge { get; set; }
        }
        private readonly Dictionary<int, OpenGroup> openGroups = [];
        private static int lastGroupId;

        // The group of the action whose steps are being recorded, or 0 if none. An AsyncLocal, so it flows with the action's writes
        // onto the threads, continuations and queued dispatcher operations that record them, and other actions' writes aren't affected.
        private static readonly AsyncLocal<int> currentGroupId = new();
        #endregion

        #region Constructor
        // ReSharper disable once ConvertToPrimaryConstructor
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
        /// Returns false if nothing was recorded: every change was a no-op,
        /// or the step was too large to keep (in which case the whole history is cleared, so no older step can be undone past it).
        /// </summary>
        public bool Record(UndoStep step)
        {
            if (step == null || step.CellCount == 0)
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
                    return RecordLocked(step, isGroupBeingEnded: false);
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
        // isGroupBeingEnded: the step is an ended group's, so it goes on the stack rather than into a group.
        private bool RecordLocked(UndoStep step, bool isGroupBeingEnded)
        {
            wasRecordedWhileDeferring |= isDeferringClears;
            {
                if (!isGroupBeingEnded && currentGroupId.Value != 0 && openGroups.TryGetValue(currentGroupId.Value, out OpenGroup group))
                {
                    // A group that grows too large can't be undone, and neither can anything before it.
                    // The group stays open but discards the rest of its steps, so they aren't recorded separately (see ClearLocked).
                    if (group.IsTooLarge)
                    {
                        return false;
                    }
                    if (group.Step.CellCount + step.CellCount > MaximumCells)
                    {
                        ClearLocked("An action was too large to undo");
                        return false;
                    }
                    group.Step.Merge(step);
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
        /// Start collecting the steps the current action records into one step with the given name, e.g., the several fields set by a QuickPaste.
        /// The steps collected are those recorded by writes started from here on, in this action (see currentGroupId).
        /// Groups can't be nested: within an action whose group is open, a second BeginGroup is ignored (and returns false), and its steps join the first.
        /// End the group with EndGroup in the same action, or with LeaveGroup then EndGroup(id) once the action's writes are done.
        /// </summary>
        public bool BeginGroup(string name)
        {
            lock (historyLock)
            {
                if (currentGroupId.Value != 0 && openGroups.ContainsKey(currentGroupId.Value))
                {
                    return false;
                }
                int id = Interlocked.Increment(ref lastGroupId);
                openGroups[id] = new(new(name, []));
                currentGroupId.Value = id;
                return true;
            }
        }

        /// <summary>
        /// Stop the current action's group (see BeginGroup), and record it as one step if it has any changes. The group is sealed.
        /// Returns whether a step was recorded.
        /// </summary>
        public bool EndGroup()
        {
            return EndGroup(LeaveGroup());
        }

        /// <summary>
        /// Stop the given group (from LeaveGroup), and record it as one step if it has any changes. The group is sealed.
        /// Returns whether a step was recorded.
        /// </summary>
        public bool EndGroup(int groupId)
        {
            bool isChanged = false;
            try
            {
                lock (historyLock)
                {
                    if (!openGroups.Remove(groupId, out OpenGroup group) || group.IsTooLarge || group.Step.CellCount == 0)
                    {
                        return false;
                    }
                    isChanged = true;
                    bool recorded = RecordLocked(group.Step, isGroupBeingEnded: true);
                    if (undoSteps.Count > 0)
                    {
                        undoSteps[^1].IsSealed = true;
                    }
                    return recorded;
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

        /// <summary>
        /// The current action's group id (0 if none), which the action is no longer in: later writes in this flow aren't collected into it.
        /// Call at the end of an action whose group is ended later (see EndGroup(int)), so that what runs next isn't taken as part of it.
        /// </summary>
        public static int LeaveGroup()
        {
            int id = currentGroupId.Value;
            currentGroupId.Value = 0;
            return id;
        }

        public bool IsGroupOpen { get { lock (historyLock) { return openGroups.Count > 0; } } }

        /// <summary>
        /// Start a write whose steps are recorded on their own, not into the current action's group: e.g., saving typing
        /// that was finished before a QuickPaste began, whose write may only start once the QuickPaste's group is open.
        /// </summary>
        public static T StartOutsideGroup<T>(Func<T> start)
        {
            int previous = currentGroupId.Value;
            currentGroupId.Value = 0;
            try
            {
                return start();
            }
            finally
            {
                currentGroupId.Value = previous;
            }
        }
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
        /// or when an undo couldn't be applied. Any open group discards its steps until it is ended.
        /// </summary>
        public void Clear(string reason)
        {
            bool hadSteps;
            lock (historyLock)
            {
                if (isDeferringClears)
                {
                    // Held back until EndDeferringClears (Folder editor)
                    pendingClearReason = reason;
                    return;
                }
                hadSteps = undoSteps.Count > 0 || redoSteps.Count > 0;
                ClearLocked(reason);
            }
            // Clear is called after every operation that isn't undoable, so listeners are only told if something was actually removed
            if (hadSteps)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// After folders were renamed or moved, or files moved between folders (Folder editor): discard the history only if some step depends on
        /// files' folders or names (see DependsOnFilePaths). Otherwise keep it, as its steps find their files by ID, which those changes don't alter.
        /// Returns true if the history was cleared.
        /// </summary>
        public bool ClearIfAnyStepDependsOnFilePaths(string reason)
        {
            bool hadSteps;
            lock (historyLock)
            {
                if (isDeferringClears)
                {
                    // Held back until EndDeferringClears (Folder editor)
                    pendingPathClearReason ??= reason;
                    return false;
                }
                // An open group is an action still being recorded, so it is cleared to be safe
                if (openGroups.Count == 0 && false == undoSteps.Any(DependsOnFilePaths) && false == redoSteps.Any(DependsOnFilePaths))
                {
                    return false;
                }
                hadSteps = undoSteps.Count > 0 || redoSteps.Count > 0;
                ClearLocked(reason);
            }
            if (hadSteps)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
            return true;
        }

        /// <summary>
        /// Folder editor: hold back any clearing of the history (Clear, ClearIfAnyStepDependsOnFilePaths) until EndDeferringClears,
        /// as the editor's own Undo can put everything back the way it was, leaving the history still valid.
        /// </summary>
        public void BeginDeferringClears()
        {
            lock (historyLock)
            {
                isDeferringClears = true;
                pendingClearReason = null;
                pendingPathClearReason = null;
                wasRecordedWhileDeferring = false;
            }
        }

        /// <summary>
        /// End BeginDeferringClears. If everything changed meanwhile was put back as it was (allChangesUndone), the held-back clearing
        /// is dropped, so the history is kept; otherwise it is applied now. Returns true if the history was cleared.
        /// </summary>
        public bool EndDeferringClears(bool allChangesUndone)
        {
            string clearReason;
            string pathClearReason;
            lock (historyLock)
            {
                if (false == isDeferringClears)
                {
                    return false;
                }
                isDeferringClears = false;
                clearReason = pendingClearReason;
                pathClearReason = pendingPathClearReason;
                pendingClearReason = null;
                pendingPathClearReason = null;
                // A step recorded meanwhile means something outside the editor's Undo changed, so the held-back clearing still applies
                if (allChangesUndone && false == wasRecordedWhileDeferring)
                {
                    return false;
                }
            }
            if (clearReason != null)
            {
                Clear(clearReason);
                return true;
            }
            return pathClearReason != null && ClearIfAnyStepDependsOnFilePaths(pathClearReason);
        }

        // Whether undoing or redoing a step would put back, or rely on, files' folders or names, which folder changes may have made out of date:
        // - it changed a file's RelativePath or File,
        // - it changed a row holding a path: a folder data row (keyed by its folder's path), or a whole record added or removed (which holds its path),
        // - it moved files on disk (a created file, or deleted files set aside), or it replaces the whole database (check in).
        // Ordinary field edits (and marker changes, keyed by ID) don't.
        private static bool DependsOnFilePaths(UndoStep step)
        {
            static bool HasPathColumn(IReadOnlyDictionary<string, string> values) =>
                values != null && (values.ContainsKey(DatabaseColumn.RelativePath) || values.ContainsKey(DatabaseColumn.File));

            return step.CreatedFile != null
                   || step.DeletedFiles is { Count: > 0 }
                   || step.DatabaseSnapshot != null
                   || step.Changes.Any(change => change.DataLabel == DatabaseColumn.RelativePath || change.DataLabel == DatabaseColumn.File)
                   || step.RowChanges.Any(rowChange => rowChange.KeyColumn == DatabaseColumn.FolderDataPath
                                                       || HasPathColumn(rowChange.Before) || HasPathColumn(rowChange.After));
        }
        #endregion

        #region Private methods (call only while holding historyLock)
        private void ClearLocked(string reason)
        {
            undoSteps.Clear();
            redoSteps.Clear();
            foreach (OpenGroup group in openGroups.Values)
            {
                // An open group stays open, but discards the rest of its steps: its earlier ones are gone, so the rest
                // must not be recorded on their own either (e.g., a CSV import whose main update was too large to undo)
                group.Step = new(group.Step.Name, []);
                group.IsTooLarge = true;
            }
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
