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

        // For a step that reselects (see ReselectAfterApplying): the ID of the file to show afterwards, or -1 for the file shown before.
        // E.g., undoing a Duplicate record shows the original again, as the duplicate that was shown no longer exists.
        public long FileToShowAfterUndo { get; internal set; } = -1;
        public long FileToShowAfterRedo { get; internal set; } = -1;

        // For records added after other records (duplicates): the ID of the record each one follows, so redoing puts it back there.
        // For records removed (Delete data): the ID of the record each one followed (NoRecordBefore if first), so undoing can put it back there.
        // Usually null
        public IReadOnlyDictionary<long, long> RecordInsertedAfter { get; internal set; }

        // In RecordInsertedAfter, for a record that was first in the file table
        public const long NoRecordBefore = 0;

        // For a step that reselects but removed records from the file table (Delete data): the query that selected that table (FileTable.SelectQuery).
        // While the same query selects the files, they are in the same order, so the records are put back or removed again in place rather than
        // reselecting, as reselecting can be slow with many files. Usually null
        public string FileTableSelectQuery { get; internal set; }

        // A file the action created on disk, which undoing moves aside and redoing moves back (e.g., an extracted video frame); usually null
        public FileSetAside CreatedFile { get; internal set; }

        // The files the action deleted by moving them into the DeletedFiles folder, which undoing moves back and redoing moves aside again
        // (e.g., Delete files); usually null
        public IReadOnlyList<FileSetAside> DeletedFiles { get; internal set; }

        // For an action undone and redone by replacing the whole database (Check in): its before and after copies; usually null
        public DatabaseSnapshot DatabaseSnapshot { get; internal set; }

        public IReadOnlyList<CellChange> Changes => changes;

        // The rows of other tables the action changed, added or removed (e.g., a file's Markers row), in the order first changed; usually none
        public IReadOnlyList<RowChange> RowChanges => rowChanges ?? (IReadOnlyList<RowChange>)[];

        // The size of the step, for the undo history's limits: its field changes, plus the values held by its row changes,
        // plus one per deleted file it moves (so that a step that only moves files, e.g., deleting a file not marked for deletion, isn't empty),
        // plus one for a database snapshot (whose copies are on disk, not in memory)
        public int CellCount => changes.Count + rowValueCount + (DeletedFiles?.Count ?? 0) + (DatabaseSnapshot != null ? 1 : 0);

        // Increases each time a later step is merged into this one, which can change its values without changing its cell count
        // (e.g., typing a backspace), so that anything summarizing the step (e.g., the Undo/Redo operations window) knows to do so again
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
            // A step holds one created file and one database snapshot, and no action groups steps that have either
            CreatedFile ??= later.CreatedFile;
            DatabaseSnapshot ??= later.DatabaseSnapshot;
            // Files deleted and records put back are combined, so undoing or redoing the merged step handles every one of them
            DeletedFiles = DeletedFiles == null ? later.DeletedFiles
                : later.DeletedFiles == null ? DeletedFiles
                : [.. DeletedFiles, .. later.DeletedFiles];
            if (RecordInsertedAfter == null || later.RecordInsertedAfter == null)
            {
                RecordInsertedAfter ??= later.RecordInsertedAfter;
            }
            else
            {
                Dictionary<long, long> combined = new(RecordInsertedAfter);
                foreach ((long id, long after) in later.RecordInsertedAfter)
                {
                    // The earliest position is kept, as undoing goes back to before the first step
                    combined.TryAdd(id, after);
                }
                RecordInsertedAfter = combined;
            }
            FileTableSelectQuery ??= later.FileTableSelectQuery;
            // Undoing a group goes back to before its first step; redoing it goes forward to after its last
            if (FileToShowAfterUndo < 0)
            {
                FileToShowAfterUndo = later.FileToShowAfterUndo;
            }
            if (later.FileToShowAfterRedo >= 0)
            {
                FileToShowAfterRedo = later.FileToShowAfterRedo;
            }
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

        // Add later row changes, combining each with an earlier change to the same row.
        // A step can hold many row changes (e.g., removing the data of thousands of files), so rows are found through a lookup.
        private void MergeRowChanges(IEnumerable<RowChange> later)
        {
            rowChanges ??= [];
            Dictionary<(string Table, string KeyColumn, string Key), int> indexByRow = new(rowChanges.Count);
            for (int i = 0; i < rowChanges.Count; i++)
            {
                indexByRow[(rowChanges[i].Table, rowChanges[i].KeyColumn, rowChanges[i].Key)] = i;
            }
            bool isAnyRemoved = false;
            foreach (RowChange change in later)
            {
                (string, string, string) row = (change.Table, change.KeyColumn, change.Key);
                if (!indexByRow.TryGetValue(row, out int index))
                {
                    if (!change.IsNoChange)
                    {
                        indexByRow[row] = rowChanges.Count;
                        rowChanges.Add(change);
                    }
                    continue;
                }
                // An earlier pair of changes to this row may have cancelled out (null): then this change starts afresh
                RowChange existing = rowChanges[index];
                RowChange combined = existing == null ? change : existing.Then(change);
                if (combined != null && combined.IsNoChange)
                {
                    combined = null;
                }
                // A combined change that leaves the row as it was is marked here and removed below, so the indexes stay valid meanwhile
                rowChanges[index] = combined;
                isAnyRemoved |= combined == null;
            }
            if (isAnyRemoved)
            {
                rowChanges.RemoveAll(change => change == null);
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
