using System.Collections.Generic;

namespace Timelapse.Undo
{
    /// <summary>
    /// One user action that can be undone and redone as a whole, e.g., "Typing in Species" or "Copy to all: Species".
    /// It holds the data fields the action changed and, for some actions, whole rows of other tables it changed, added or removed
    /// (e.g., a file's markers; see RowChange). Steps with the same merge key can be merged,
    /// e.g., so that typing a word in a field becomes one step rather than one per keystroke.
    /// </summary>
    public class UndoStep
    {
        #region Properties
        // The action's name, as shown in the Edit menu (e.g., Undo "Typing in Species")
        public string Name { get; }

        // Steps with the same non-null merge key merge while the earlier one is unsealed. Null means never merge.
        public string MergeKey { get; }

        // A sealed step accepts no more merging
        public bool IsSealed { get; internal set; }

        // Whether undoing or redoing the step should reselect the files, rather than just redisplay them.
        // Set for bulk operations (e.g., a CSV import or a date correction), whose changes can affect which files are selected and their order.
        // A group (or merged step) reselects if any step in it does.
        public bool ReselectAfterApplying { get; internal set; }

        public IReadOnlyList<CellChange> Changes => changes;

        // The rows of other tables the action changed, added or removed (e.g., a file's Markers row), in the order first changed; usually none
        public IReadOnlyList<RowChange> RowChanges => rowChanges ?? (IReadOnlyList<RowChange>)[];

        // The size of the step, for the undo history's limits: its field changes, plus the values held by its row changes
        public int CellCount => changes.Count + rowValueCount;

        // Increases each time a later step is merged into this one, which can change its values without changing its cell count
        // (e.g., typing a backspace), so that anything summarizing the step (e.g., the Undo Stack window) knows to do so again
        public int Version { get; private set; }
        #endregion

        #region Private variables
        private readonly List<CellChange> changes;
        private List<RowChange> rowChanges;
        private int rowValueCount;
        #endregion

        #region Constructor
        // No-op changes (where the old and new values are the same) are left out.
        // Several row changes to the same row are combined into one (see RowChange.Then).
        public UndoStep(string name, IEnumerable<CellChange> cellChanges, string mergeKey = null, IEnumerable<RowChange> rowChanges = null)
        {
            Name = name;
            MergeKey = mergeKey;
            changes = cellChanges is ICollection<CellChange> collection ? new(collection.Count) : [];
            foreach (CellChange change in cellChanges)
            {
                if (!change.IsNoChange)
                {
                    changes.Add(change);
                }
            }
            if (rowChanges != null)
            {
                MergeRowChanges(rowChanges);
            }
        }
        #endregion

        #region Internal methods: Merge
        // Merge a later step into this one. For each cell, the earliest old value and the latest new value are kept.
        // Cells that end up back at their original value stay in the step; undoing them just rewrites the same value.
        // Also used to collect the steps of a group (e.g., the several fields set by a QuickPaste) into one.
        internal void Merge(UndoStep later)
        {
            Version++;
            ReselectAfterApplying |= later.ReselectAfterApplying;
            if (later.rowChanges != null)
            {
                MergeRowChanges(later.rowChanges);
            }
            // A group starts empty, so its first step (e.g., a CSV import's write) is simply taken as it is
            if (changes.Count == 0)
            {
                changes.AddRange(later.changes);
                return;
            }
            // The common case (typing in the same field of the same files) has the same cells in the same order,
            // so the new values can be updated position by position without a lookup
            if (later.changes.Count == changes.Count && HasSameCellsInSameOrder(later))
            {
                for (int i = 0; i < changes.Count; i++)
                {
                    changes[i] = changes[i].WithNewValue(later.changes[i].NewValue);
                }
                return;
            }

            Dictionary<(long, string), int> indexByCell = new(changes.Count);
            for (int i = 0; i < changes.Count; i++)
            {
                indexByCell[(changes[i].Id, changes[i].DataLabel)] = i;
            }
            foreach (CellChange change in later.changes)
            {
                if (indexByCell.TryGetValue((change.Id, change.DataLabel), out int index))
                {
                    changes[index] = changes[index].WithNewValue(change.NewValue);
                }
                else
                {
                    indexByCell[(change.Id, change.DataLabel)] = changes.Count;
                    changes.Add(change);
                }
            }
        }

        // Add later row changes, combining each with an earlier change to the same row. Steps have few row changes, so a search is enough.
        private void MergeRowChanges(IEnumerable<RowChange> later)
        {
            rowChanges ??= [];
            foreach (RowChange change in later)
            {
                int index = rowChanges.FindIndex(existing => existing.IsSameRow(change));
                RowChange combined = index < 0 ? change : rowChanges[index].Then(change);
                if (combined != null && combined.IsNoChange)
                {
                    combined = null;
                }
                if (index < 0)
                {
                    if (combined != null)
                    {
                        rowChanges.Add(combined);
                    }
                }
                else if (combined == null)
                {
                    rowChanges.RemoveAt(index);
                }
                else
                {
                    rowChanges[index] = combined;
                }
            }
            rowValueCount = 0;
            foreach (RowChange change in rowChanges)
            {
                rowValueCount += change.ValueCount;
            }
        }

        private bool HasSameCellsInSameOrder(UndoStep other)
        {
            for (int i = 0; i < changes.Count; i++)
            {
                if (changes[i].Id != other.changes[i].Id || !string.Equals(changes[i].DataLabel, other.changes[i].DataLabel, System.StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }
        #endregion
    }
}
