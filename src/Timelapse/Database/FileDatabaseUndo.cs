using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Undo;
using Timelapse.Util;

namespace Timelapse.Database
{
    // The result of trying to apply an undo or redo
    public enum UndoApplyResult
    {
        Applied,    // the database and the in-memory file table now hold the step's values
        Changed,    // nothing was applied, as some field no longer holds the value the step left (it was changed in another way)
        Failed      // nothing was applied, as the database couldn't be written (the user gave up retrying)
    }

    // The stages of applying an undo or redo, as reported by UndoApplyAsync
    public enum UndoApplyStage
    {
        Checking,   // checking that the data still holds the values the step left
        Writing,    // writing the database
        Updating    // updating the files held in memory
    }

    // Filedatabase : Undo
    // - The undo history of the data edits made in this image set, and applying an undo or redo (see UndoPlan.md).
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
            if (!recorded && step.CellCount > UndoHistory.MaximumCells)
            {
                // Too large to keep, so the history was cleared (see UndoHistory.Record). Say so in the status bar.
                UndoShowTooLargeMessage(step.Name, step.CellCount);
            }
            if (UndoTiming.IsEnabled)
            {
                // Lets the timing log show what was recorded, to check recording and merging while testing
                UndoTiming.Note($"Undo recorded={recorded}: {step.Name} -> history {(UndoHistory.CanUndo ? UndoHistory.UndoName : "empty")}", UndoHistory.TotalCells);
            }
        }

        // May be called from a background thread
        private static void UndoShowTooLargeMessage(string name, int cellCount)
        {
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                GlobalReferences.MainWindow?.StatusBar.SetMessage($"'{name}' changed too many fields ({cellCount:N0}) to be undone. Earlier edits can no longer be undone either.")));
        }
        #endregion

        #region Recording marker changes (Phase 2)
        /// <summary>
        /// Record a change to a file's Markers row: inserted (before is null), removed (after is null), or a point list changed.
        /// Called by the marker methods once the change is saved. Adding or removing a marker wraps its writes (the counter and
        /// the Markers row) in an undo group (see TimelapseWindow's marker handlers), so this joins the counter's change as one step.
        /// </summary>
        private void UndoRecordMarkerRowChange(long imageID, Dictionary<string, string> before, Dictionary<string, string> after)
        {
            UndoRecord(new("Edit markers", [], null,
                [new RowChange(DBTables.Markers, DatabaseColumn.ID, imageID.ToString(System.Globalization.CultureInfo.InvariantCulture), before, after)]));
        }
        #endregion

        #region Recording bulk updates (Phase 1.5: populate dialogs, CSV import, date corrections, Delete data)
        // The bulk update methods record an update this way:
        //   List<CellChange> changes = UndoCaptureBulk(updates, undo);   // just before writing: reads the old values
        //   ... write the updates ...
        //   if (written) UndoRecordBulk(changes, undo);                  // only after a successful write
        // If the update can't be recorded, UndoCaptureBulk clears the history (as for any update that isn't undoable) and returns null.

        /// <summary>
        /// The changes a bulk update is about to make, with each field's current (old) value read from the database, or null if the
        /// update can't be recorded: its rows can't be identified, it changes more fields than the history can hold, or recording is off.
        /// In that case the undo history is cleared, as the update can't be undone and earlier edits could no longer be undone safely.
        /// The old values are read from the database rather than the in-memory rows, as callers may already have changed those rows
        /// (e.g., the date corrections), and the update may change rows outside the current selection (e.g., a CSV import).
        /// A field set more than once by the updates (e.g., cleared and then filled) keeps the last value set, as the database does.
        /// </summary>
        public List<CellChange> UndoCaptureBulk(IReadOnlyList<ColumnTuplesWithWhere> updates, UndoRequest undo)
        {
            ThrowIf.IsNullArgument(updates, nameof(updates));
            ThrowIf.IsNullArgument(undo, nameof(undo));
            if (!UndoHistory.IsRecordingEnabled)
            {
                UndoHistory.Clear("Fields were changed by an operation that isn't undoable");
                return null;
            }
            long timingStart = UndoTiming.Start();
            List<long[]> rows = UndoResolveRows(updates);
            if (rows == null)
            {
                UndoHistory.Clear($"'{undo.Name}' changed fields in a way that can't be undone");
                return null;
            }

            // The new value of each field, in the order written
            Dictionary<(long Id, string DataLabel), string> newValues = [];
            for (int i = 0; i < updates.Count; i++)
            {
                foreach (long id in rows[i])
                {
                    foreach (ColumnTuple column in updates[i].Columns)
                    {
                        newValues[(id, column.Name)] = column.Value;
                    }
                }
            }
            if (newValues.Count > UndoHistory.MaximumCells)
            {
                // Known before reading anything, so the old values aren't read for an update that can't be kept anyway
                UndoHistory.Clear($"'{undo.Name}' changed too many fields to be undone");
                UndoShowTooLargeMessage(undo.Name, newValues.Count);
                return null;
            }

            Dictionary<(long Id, string DataLabel), string> oldValues = UndoReadValues(newValues.Keys);
            if (oldValues == null)
            {
                UndoHistory.Clear($"The fields '{undo.Name}' changed could not be read, so it can't be undone");
                return null;
            }
            List<CellChange> changes = new(newValues.Count);
            foreach (((long id, string dataLabel), string newValue) in newValues)
            {
                changes.Add(new(id, dataLabel, oldValues[(id, dataLabel)], newValue));
            }
            UndoTiming.Stop(timingStart, "Bulk update undo capture", changes.Count);
            return changes;
        }

        /// <summary>
        /// Record a bulk update captured by UndoCaptureBulk, once it has been written. Its name gets the number of files it changed,
        /// e.g., "CSV import (48,000 files)". Undoing or redoing it reselects the files (see UndoStep.ReselectAfterApplying).
        /// </summary>
        public void UndoRecordBulk(List<CellChange> changes, UndoRequest undo)
        {
            if (changes == null || undo == null)
            {
                return;
            }
            long timingStart = UndoTiming.Start();
            int fileCount = changes.Select(change => change.Id).Distinct().Count();
            UndoRecord(new($"{undo.Name} ({fileCount:N0} {(fileCount == 1 ? "file" : "files")})", changes) { ReselectAfterApplying = true });
            UndoTiming.Stop(timingStart, "Bulk update undo record", changes.Count);
        }

        // The current values of the given fields, as stored, read for up to UndoIdsPerStatement files per query.
        // All the fields named are read for each file, which for most updates (the same fields in every file) is exactly what's needed.
        // Returns null if a query fails, as recording only some of an update's fields would make undoing it partial.
        private Dictionary<(long Id, string DataLabel), string> UndoReadValues(IEnumerable<(long Id, string DataLabel)> cells)
        {
            List<string> dataLabels = [];
            HashSet<long> idSet = [];
            foreach ((long id, string dataLabel) in cells)
            {
                idSet.Add(id);
                if (!dataLabels.Contains(dataLabel))
                {
                    dataLabels.Add(dataLabel);
                }
            }

            // CAST, so each value comes back as the stored text even for a column declared DATETIME (which would otherwise be converted)
            string select = $"SELECT {DatabaseColumn.ID}, {string.Join(", ", dataLabels.Select(dataLabel => $"CAST({dataLabel} AS TEXT)"))} FROM {DBTables.FileData}";
            Dictionary<(long Id, string DataLabel), string> values = new(idSet.Count * dataLabels.Count);

            // When most of the table's files are wanted (e.g., a CSV import or Copy to all), one read of the whole table is much quicker
            // than many reads of a few hundred files each
            if (idSet.Count >= UndoWholeTableReadMinimumFiles && idSet.Count * 2 >= UndoCountFiles())
            {
                DataTable table = Database.GetDataTableFromSelect(select);
                if (table == null)
                {
                    return null;
                }
                int found = 0;
                foreach (DataRow row in table.Rows)
                {
                    long id = Convert.ToInt64(row[0]);
                    if (idSet.Contains(id))
                    {
                        found++;
                        UndoAddRowValues(values, row, id, dataLabels);
                    }
                }
                // A failed read returns an empty (or no) table. The IDs come from the database or the file table, so a missing file also means
                // something has gone wrong (e.g., the file was deleted meanwhile): either way, return null.
                return found == idSet.Count ? values : null;
            }

            foreach (long[] ids in idSet.Order().Chunk(UndoIdsPerStatement))
            {
                DataTable table = Database.GetDataTableFromSelect($"{select} WHERE {DatabaseColumn.ID} IN ({string.Join(",", ids)})");
                // As above, a failed read or a missing file returns null
                if (table == null || table.Rows.Count != ids.Length)
                {
                    return null;
                }
                foreach (DataRow row in table.Rows)
                {
                    UndoAddRowValues(values, row, Convert.ToInt64(row[0]), dataLabels);
                }
            }
            return values;
        }

        // The fewest files for which UndoReadValues considers reading the whole table at once
        private const int UndoWholeTableReadMinimumFiles = 5000;

        private int UndoCountFiles()
        {
            DataTable table = Database.GetDataTableFromSelect($"SELECT COUNT(*) FROM {DBTables.FileData}");
            return table?.Rows.Count > 0 ? Convert.ToInt32(table.Rows[0][0]) : int.MaxValue;
        }

        private static void UndoAddRowValues(Dictionary<(long Id, string DataLabel), string> values, DataRow row, long id, List<string> dataLabels)
        {
            for (int i = 0; i < dataLabels.Count; i++)
            {
                values[(id, dataLabels[i])] = row[i + 1] == DBNull.Value ? null : Convert.ToString(row[i + 1]);
            }
        }
        #endregion

        #region Applying an undo or redo
        // The number of IDs in each "WHERE Id IN (...)" list
        private const int UndoIdsPerStatement = 500;

        /// <summary>
        /// Undo a step (write back its old values) or redo it (write its new values again), in the database and in the
        /// in-memory file table, then move it to the redo or undo list. It must be the step returned by UndoHistory.PeekUndo or PeekRedo.
        /// First, every field must still hold the value the step left; if any doesn't (e.g., it was changed in the SQLite console),
        /// nothing is written and Changed is returned, so an undo never overwrites a change it didn't make.
        /// All fields are written in one transaction. Runs under the same semaphore as edits, so it can't interleave with them.
        /// If given, reportStage is called (on the calling thread) as each stage starts: checking, writing, updating; e.g., to show
        /// it in a busy indicator during a large undo.
        /// </summary>
        public async Task<UndoApplyResult> UndoApplyAsync(UndoStep step, bool isUndo, Action<UndoApplyStage> reportStage = null)
        {
            ThrowIf.IsNullArgument(step, nameof(step));
            await _fileTableWriteSemaphore.WaitAsync();
            try
            {
                // Check, then build the statements, on a background thread, as a large step (e.g., Copy to all) can have many fields
                reportStage?.Invoke(UndoApplyStage.Checking);
                List<string> statements = await Task.Run(() => UndoCellsHoldExpectedValues(step, isUndo) && UndoRowsHoldExpectedValues(step, isUndo)
                    ? UndoBuildStatements(step, isUndo)
                    : null);
                if (statements == null)
                {
                    return UndoApplyResult.Changed;
                }

                reportStage?.Invoke(UndoApplyStage.Writing);
                CreateBackupIfNeeded();
                SqlOperationResult result = await Task.Run(() => Database.ExecuteNonQueryWithRollback(statements, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs));
                // As with other updates, keep offering Retry/Restart/Shut Down for as long as it keeps failing
                while (!result.Success)
                {
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, isUndo ? "undo your edit" : "redo your edit", result, this.FilePath);
                    if (retryChoice != true)
                    {
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return UndoApplyResult.Failed;
                    }
                    result = await Task.Run(() => Database.ExecuteNonQueryWithRollback(statements, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs));
                }

                // Update the rows that are in memory. Rows outside the current selection have none, and are read afresh when selected.
                reportStage?.Invoke(UndoApplyStage.Updating);
                await Task.Run(() =>
                {
                    foreach (CellChange change in step.Changes)
                    {
                        FileTable?.Find(change.Id)?.SetValueFromDatabaseString(change.DataLabel, isUndo ? change.OldValue : change.NewValue);
                    }
                });
                UndoReloadInMemoryTables(step);

                if (isUndo)
                {
                    UndoHistory.UndoApplied(step);
                }
                else
                {
                    UndoHistory.RedoApplied(step);
                }
                return UndoApplyResult.Applied;
            }
            finally
            {
                _fileTableWriteSemaphore.Release();
            }
        }

        // Whether every field of the step still holds the value the step left: its new value for an undo, its old value for a redo.
        // The values are read from the database rather than the in-memory file table, so that changes made outside Timelapse's
        // edits (e.g., by another program writing to the file) are caught too. The cost is only paid when undoing.
        private bool UndoCellsHoldExpectedValues(UndoStep step, bool isUndo)
        {
            // A file that is no longer in the database (e.g., deleted), or a failed read, also counts as changed
            Dictionary<(long Id, string DataLabel), string> current = UndoReadValues(step.Changes.Select(change => (change.Id, change.DataLabel)));
            if (current == null)
            {
                return false;
            }
            foreach (CellChange change in step.Changes)
            {
                if (!UndoIsSameValue(current[(change.Id, change.DataLabel)], isUndo ? change.NewValue : change.OldValue))
                {
                    return false;
                }
            }
            return true;
        }

        // Whether every row the step changed is still as the step left it: as its After for an undo, as its Before for a redo.
        // A row the step left missing (removed, or not yet inserted) must still be missing, and the columns the step set must hold its values.
        // Steps have few row changes (e.g., a marker step has one), so each row is read with its own query.
        private bool UndoRowsHoldExpectedValues(UndoStep step, bool isUndo)
        {
            foreach (RowChange change in step.RowChanges)
            {
                IReadOnlyDictionary<string, string> expected = isUndo ? change.After : change.Before;
                string where = $"{change.KeyColumn} = {Sql.Quote(change.Key)}";
                if (expected == null)
                {
                    DataTable count = Database.GetDataTableFromSelect($"SELECT COUNT(*) FROM {change.Table} WHERE {where}");
                    if (count == null || count.Rows.Count == 0 || Convert.ToInt64(count.Rows[0][0]) != 0)
                    {
                        return false;
                    }
                    continue;
                }
                List<string> columns = [.. expected.Keys];
                DataTable table = Database.GetDataTableFromSelect(
                    $"SELECT {string.Join(", ", columns.Select(column => $"CAST({column} AS TEXT)"))} FROM {change.Table} WHERE {where}");
                if (table == null || table.Rows.Count != 1)
                {
                    return false;
                }
                for (int i = 0; i < columns.Count; i++)
                {
                    string current = table.Rows[0][i] == DBNull.Value ? null : Convert.ToString(table.Rows[0][i]);
                    if (!UndoIsSameValue(current, expected[columns[i]]))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        // The statements that undo or redo the step, written in one transaction.
        // A step's changes are undone in the reverse of the order they were made, and redone in that order:
        // e.g., removing a file's data removes its markers and detections before the file's row, so undoing it re-inserts the file's row first.
        // Row changes are recorded in the order they were made; field changes come after any rows they need (e.g., a re-inserted row).
        private static List<string> UndoBuildStatements(UndoStep step, bool isUndo)
        {
            List<string> statements = [];
            if (isUndo)
            {
                statements.AddRange(UndoBuildUpdateStatements(step, isUndo));
                for (int i = step.RowChanges.Count - 1; i >= 0; i--)
                {
                    statements.Add(UndoBuildRowStatement(step.RowChanges[i], isUndo));
                }
            }
            else
            {
                foreach (RowChange change in step.RowChanges)
                {
                    statements.Add(UndoBuildRowStatement(change, isUndo));
                }
                statements.AddRange(UndoBuildUpdateStatements(step, isUndo));
            }
            return statements;
        }

        // The statement that takes a row from the values the change left (undo) or found (redo) to the others:
        // a DELETE if the row is to be missing, an INSERT if it is missing now, or else an UPDATE of the columns changed
        private static string UndoBuildRowStatement(RowChange change, bool isUndo)
        {
            IReadOnlyDictionary<string, string> target = isUndo ? change.Before : change.After;
            IReadOnlyDictionary<string, string> current = isUndo ? change.After : change.Before;
            string where = $"{change.KeyColumn} = {Sql.Quote(change.Key)}";
            if (target == null)
            {
                return $"DELETE FROM {change.Table} WHERE {where}";
            }
            if (current == null)
            {
                return $"INSERT INTO {change.Table} ({string.Join(", ", target.Keys)}) VALUES ({string.Join(", ", target.Values.Select(UndoSqlValue))})";
            }
            return $"UPDATE {change.Table} SET {string.Join(", ", target.Select(column => $"{column.Key} = {UndoSqlValue(column.Value)}"))} WHERE {where}";
        }

        private static string UndoSqlValue(string value)
        {
            return value == null ? Sql.Null.Trim() : Sql.Quote(value);
        }

        // Bring in-memory copies of the tables a step's row changes touched in line with the database.
        // Data rows added or removed are handled by reselecting the files (UndoStep.ReselectAfterApplying), done by the caller.
        private void UndoReloadInMemoryTables(UndoStep step)
        {
            if (step.RowChanges.Any(change => change.Table == DBTables.Markers))
            {
                MarkersLoadRowsFromDatabase();
            }
        }

        // One UPDATE statement per field and value, for up to UndoIdsPerStatement files each.
        // A Copy to all, for example, becomes a few statements per distinct old value rather than one per file.
        private static List<string> UndoBuildUpdateStatements(UndoStep step, bool isUndo)
        {
            Dictionary<(string DataLabel, string Value), List<long>> idsByFieldAndValue = [];
            foreach (CellChange change in step.Changes)
            {
                (string, string) key = (change.DataLabel, (isUndo ? change.OldValue : change.NewValue) ?? string.Empty);
                if (!idsByFieldAndValue.TryGetValue(key, out List<long> ids))
                {
                    ids = [];
                    idsByFieldAndValue[key] = ids;
                }
                ids.Add(change.Id);
            }

            List<string> statements = [];
            foreach (((string dataLabel, string value), List<long> ids) in idsByFieldAndValue)
            {
                foreach (long[] chunk in ids.Chunk(UndoIdsPerStatement))
                {
                    statements.Add($"UPDATE {DBTables.FileData} SET {dataLabel} = {Sql.Quote(value)} WHERE {DatabaseColumn.ID} IN ({string.Join(",", chunk)})");
                }
            }
            return statements;
        }

        /// <summary>
        /// The relative path and file name of each of the given file IDs, for showing which files an undo step affects.
        /// Read from the database rather than the in-memory file table, as that table may be being updated on a background
        /// thread (e.g., during a large Copy to all) while the Undo Stack window is refreshed. IDs no longer present are left out.
        /// </summary>
        public Dictionary<long, string> UndoGetFilePaths(IReadOnlyCollection<long> ids)
        {
            Dictionary<long, string> paths = [];
            foreach (long[] chunk in ids.Chunk(UndoIdsPerStatement))
            {
                DataTable table = Database.GetDataTableFromSelect(
                    $"SELECT {DatabaseColumn.ID}, {DatabaseColumn.RelativePath}, {DatabaseColumn.File} FROM {DBTables.FileData} WHERE {DatabaseColumn.ID} IN ({string.Join(",", chunk)})");
                if (table == null)
                {
                    continue;
                }
                foreach (DataRow row in table.Rows)
                {
                    string relativePath = Convert.ToString(row[1]) ?? string.Empty;
                    string file = Convert.ToString(row[2]) ?? string.Empty;
                    paths[Convert.ToInt64(row[0])] = relativePath.Length > 0 ? System.IO.Path.Combine(relativePath, file) : file;
                }
            }
            return paths;
        }

        /// <summary>
        /// The IDs of the rows each update changes, in the same order as the updates, or null if some update's rows can't be
        /// identified (see UndoRowMatcher). Updates that select by File (e.g., a CSV import) are resolved with one query of
        /// every row's ID, File and RelativePath.
        /// </summary>
        public List<long[]> UndoResolveRows(IReadOnlyList<ColumnTuplesWithWhere> updates)
        {
            ThrowIf.IsNullArgument(updates, nameof(updates));
            return UndoRowMatcher.Match([.. updates.Select(u => (u.WhereId, u.WhereFile, u.WhereRelativePath))], UndoReadAllFileRows);
        }

        private IEnumerable<(long Id, string File, string RelativePath)> UndoReadAllFileRows()
        {
            DataTable table = Database.GetDataTableFromSelect(
                $"SELECT {DatabaseColumn.ID}, {DatabaseColumn.File}, {DatabaseColumn.RelativePath} FROM {DBTables.FileData}");
            if (table == null)
            {
                yield break;
            }
            foreach (DataRow row in table.Rows)
            {
                yield return (Convert.ToInt64(row[0]),
                              row[1] == DBNull.Value ? null : Convert.ToString(row[1]),
                              row[2] == DBNull.Value ? null : Convert.ToString(row[2]));
            }
        }

        // Values are compared as stored, treating a missing value the same as an empty one
        private static bool UndoIsSameValue(string a, string b)
        {
            return string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);
        }
        #endregion
    }
}
