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
                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                    GlobalReferences.MainWindow?.StatusBar.SetMessage($"'{step.Name}' changed too many fields ({step.CellCount:N0}) to be undone. Earlier edits can no longer be undone either.")));
            }
            if (UndoTiming.IsEnabled)
            {
                // Lets the timing log show what was recorded, to check recording and merging while testing
                UndoTiming.Note($"Undo recorded={recorded}: {step.Name} -> history {(UndoHistory.CanUndo ? UndoHistory.UndoName : "empty")}", UndoHistory.TotalCells);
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
        /// </summary>
        public async Task<UndoApplyResult> UndoApplyAsync(UndoStep step, bool isUndo)
        {
            ThrowIf.IsNullArgument(step, nameof(step));
            await _fileTableWriteSemaphore.WaitAsync();
            try
            {
                // Check, then build the statements, on a background thread, as a large step (e.g., Copy to all) can have many fields
                List<string> statements = await Task.Run(() => UndoCellsHoldExpectedValues(step, isUndo) ? UndoBuildUpdateStatements(step, isUndo) : null);
                if (statements == null)
                {
                    return UndoApplyResult.Changed;
                }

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
                await Task.Run(() =>
                {
                    foreach (CellChange change in step.Changes)
                    {
                        FileTable?.Find(change.Id)?.SetValueFromDatabaseString(change.DataLabel, isUndo ? change.OldValue : change.NewValue);
                    }
                });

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
            Dictionary<string, Dictionary<long, string>> expectedByLabel = [];
            foreach (CellChange change in step.Changes)
            {
                if (!expectedByLabel.TryGetValue(change.DataLabel, out Dictionary<long, string> expectedById))
                {
                    expectedById = [];
                    expectedByLabel[change.DataLabel] = expectedById;
                }
                expectedById[change.Id] = isUndo ? change.NewValue : change.OldValue;
            }

            foreach ((string dataLabel, Dictionary<long, string> expectedById) in expectedByLabel)
            {
                foreach (long[] ids in expectedById.Keys.Chunk(UndoIdsPerStatement))
                {
                    // CAST, so the value comes back as the stored text even for a column declared DATETIME (which would otherwise be converted)
                    string query = $"SELECT {DatabaseColumn.ID}, CAST({dataLabel} AS TEXT) FROM {DBTables.FileData} WHERE {DatabaseColumn.ID} IN ({string.Join(",", ids)})";
                    DataTable table = Database.GetDataTableFromSelect(query);
                    // A file that is no longer in the database (e.g., deleted) also counts as changed
                    if (table == null || table.Rows.Count != ids.Length)
                    {
                        return false;
                    }
                    foreach (DataRow row in table.Rows)
                    {
                        long id = Convert.ToInt64(row[0]);
                        string current = row[1] == DBNull.Value ? string.Empty : Convert.ToString(row[1]);
                        if (!expectedById.TryGetValue(id, out string expected) || !UndoIsSameValue(current, expected))
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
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
