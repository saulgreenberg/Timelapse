using System;
using System.Collections.Generic;

namespace Timelapse.Undo
{
    /// <summary>
    /// A change to one row of a table other than the file data's fields (see CellChange for those), e.g., a file's Markers row,
    /// a folder-level row, or a data row added or removed as a whole (Phase 2 in UndoPlan.md).
    /// The row is identified by the value (as text) of its key column, e.g., its ID, or its FolderDataPath.
    /// Before and After hold column values, as stored:
    /// - Before is null if the row didn't exist (the change inserted it); After then holds the whole new row, including its key column.
    /// - After is null if the row was removed; Before then holds the whole removed row, including its key column.
    /// - Otherwise (an update), they hold only the columns that changed.
    /// </summary>
    public sealed class RowChange
    {
        #region Properties
        public string Table { get; }
        public string KeyColumn { get; }
        public string Key { get; }
        public IReadOnlyDictionary<string, string> Before { get; }
        public IReadOnlyDictionary<string, string> After { get; }

        public bool IsInsert => Before == null;
        public bool IsRemove => After == null;

        // The number of values held, which counts towards the undo history's limit on fields (see UndoStep.CellCount)
        public int ValueCount => Math.Max(1, (Before?.Count ?? 0) + (After?.Count ?? 0));
        #endregion

        #region Constructor
        public RowChange(string table, string keyColumn, string key, IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(keyColumn);
            ArgumentNullException.ThrowIfNull(key);
            if (before == null && after == null)
            {
                throw new ArgumentException("A row change needs a Before or an After.");
            }
            Table = table;
            KeyColumn = keyColumn;
            Key = key;
            Before = before;
            After = after;
        }
        #endregion

        #region Public methods
        // Whether this is the same row as the other change's
        public bool IsSameRow(RowChange other)
        {
            return other != null && string.Equals(Table, other.Table, StringComparison.Ordinal)
                && string.Equals(KeyColumn, other.KeyColumn, StringComparison.Ordinal) && string.Equals(Key, other.Key, StringComparison.Ordinal);
        }

        // Whether the change leaves the row as it was (an update whose values are all unchanged)
        public bool IsNoChange
        {
            get
            {
                if (Before == null || After == null || Before.Count != After.Count)
                {
                    return false;
                }
                foreach ((string column, string value) in Before)
                {
                    if (!After.TryGetValue(column, out string after) || !string.Equals(value, after, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// This change followed by a later change to the same row, as one change: the row as it was before this one, and as it was after the later one.
        /// E.g., adding a file's first marker inserts its Markers row and then sets a point list: together, an insert of the row with that point list.
        /// Returns null if together they leave things as they were (e.g., a row inserted and then removed).
        /// </summary>
        public RowChange Then(RowChange later)
        {
            ArgumentNullException.ThrowIfNull(later);
            if (!IsSameRow(later))
            {
                throw new ArgumentException("Only changes to the same row can be combined.", nameof(later));
            }

            // Before: this change's Before. If it was an update and the later change removes the row, the whole row as it was originally
            // is the later change's Before, with this change's columns set back to their earlier values.
            IReadOnlyDictionary<string, string> before = Before == null ? null
                : later.Before == null ? Before
                : Overlay(later.Before, Before);
            // After: the later change's After. If it was an update of a row this change inserted (or updated), the row as this one left it,
            // with the later change's columns set.
            IReadOnlyDictionary<string, string> after = later.After == null ? null
                : After == null ? later.After
                : Overlay(After, later.After);

            if (before == null && after == null)
            {
                return null;
            }
            return new(Table, KeyColumn, Key, before, after);
        }
        #endregion

        #region Private methods
        // A copy of the first values, with the second ones set over them
        private static Dictionary<string, string> Overlay(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second)
        {
            Dictionary<string, string> result = new(first, StringComparer.Ordinal);
            foreach ((string column, string value) in second)
            {
                result[column] = value;
            }
            return result;
        }
        #endregion
    }
}
