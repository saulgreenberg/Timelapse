using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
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
        public UndoHistory UndoHistory { get; private set; } = new();

        /// <summary>
        /// Carry on with the undo history of the database this one replaces: after undoing or redoing a check-in, the image set is
        /// reopened from a copy of the database, which is the same image set at another point in its history.
        /// If anything opening it changed data in a way that isn't undoable (which cleared the new, empty history), that history is cleared too.
        /// </summary>
        public void UndoAdoptHistory(UndoHistory history)
        {
            string clearReason = UndoHistory.LastClearReason;
            UndoHistory = history;
            if (clearReason != null)
            {
                history.Clear(clearReason);
            }
        }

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

        #region Recording folder data changes (Phase 2)
        /// <summary>
        /// Record an edit of one field of a folder's data (a row of a folder-level table, e.g., "Level2", identified by its FolderDataPath),
        /// once it is saved. fieldLabel is the field's name as the user sees it, for naming the step.
        /// </summary>
        public void UndoRecordFolderDataChange(int level, string folderDataPath, string dataLabel, string fieldLabel, string oldValue, string newValue)
        {
            if (folderDataPath == null)
            {
                return;
            }
            UndoRecord(new($"Edit folder data: {fieldLabel}", [], null,
                [new RowChange(MetadataComposeTableNameFromLevel(level), DatabaseColumn.FolderDataPath, folderDataPath,
                    new Dictionary<string, string> { [dataLabel] = oldValue }, new Dictionary<string, string> { [dataLabel] = newValue })]));
        }

        // Record the creation of a folder's data row (e.g., by 'Click to edit data for this folder'), once saved.
        // Undoing it removes the row, so the folder's panel offers to create it again.
        public void UndoRecordFolderRowAdded(int level, string folderDataPath)
        {
            string table = MetadataComposeTableNameFromLevel(level);
            List<RowChange> rows = UndoReadRowsAsChanges(table, DatabaseColumn.FolderDataPath, $"{DatabaseColumn.FolderDataPath} = {Sql.Quote(folderDataPath)}", isInsert: true);
            if (rows == null || rows.Count != 1)
            {
                UndoHistory.Clear("Folder data was created");
                return;
            }
            UndoRecord(new($"Create folder data: {UndoFolderDisplayName(table, folderDataPath)}", [], null, rows));
        }

        // How a folder of folder data is shown to the user (e.g., in the Undo/Redo operations window): a folder icon, the name of its level, and the folder,
        // e.g., "📁 Station:Station4". The folder data path can include the folders above; only the folder itself is shown.
        public string UndoFolderDisplayName(string table, string folderDataPath)
        {
            const string folderIcon = "\U0001F4C1"; // 📁
            string folder = System.IO.Path.GetFileName((folderDataPath ?? string.Empty).TrimEnd('\\', '/'));
            string alias = UndoTryGetFolderLevel(table, out int level) ? MetadataInfo?.FirstOrDefault(row => row.Level == level)?.Alias : null;
            return string.IsNullOrEmpty(alias) ? $"{folderIcon} {folder}" : $"{folderIcon} {alias}:{folder}";
        }

        // The folder level of a folder data table (named as by MetadataComposeTableNameFromLevel, e.g., "Level2"), or false for other tables
        public static bool UndoTryGetFolderLevel(string table, out int level)
        {
            level = 0;
            const string prefix = "Level";
            return table != null && table.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(table.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out level)
                && table == MetadataComposeTableNameFromLevel(level);
        }
        #endregion

        #region Recording rows added or removed (Phase 2: duplicate record, extract frame, Delete data)
        /// <summary>
        /// The rows of a table that match a where clause, each as a RowChange that inserts it (isInsert) or removes it, holding all its columns as stored.
        /// keyColumn identifies each row: its primary key, or another column unique to each row (e.g., DetectionID in DetectionsVideo).
        /// Returns null if the table's columns can't be read.
        /// </summary>
        public List<RowChange> UndoReadRowsAsChanges(string table, string keyColumn, string where, bool isInsert)
        {
            DataTable columnsOnly = Database.GetDataTableFromSelect($"SELECT * FROM {table} LIMIT 0");
            if (columnsOnly == null || columnsOnly.Columns.Count == 0)
            {
                return null;
            }
            List<string> columns = [.. columnsOnly.Columns.Cast<DataColumn>().Select(column => column.ColumnName)];
            if (!columns.Contains(keyColumn, StringComparer.OrdinalIgnoreCase))
            {
                columns.Insert(0, keyColumn);
            }
            DataTable rows = Database.GetDataTableFromSelect($"SELECT {string.Join(", ", columns.Select(column => $"CAST({column} AS TEXT)"))} FROM {table} WHERE {where}");
            if (rows == null)
            {
                return null;
            }
            int keyIndex = columns.FindIndex(column => string.Equals(column, keyColumn, StringComparison.OrdinalIgnoreCase));
            List<RowChange> changes = new(rows.Rows.Count);
            foreach (DataRow row in rows.Rows)
            {
                Dictionary<string, string> values = new(columns.Count, StringComparer.Ordinal);
                for (int i = 0; i < columns.Count; i++)
                {
                    values[columns[i]] = row[i] == DBNull.Value ? null : Convert.ToString(row[i]);
                }
                changes.Add(new(table, keyColumn, values[columns[keyIndex]], isInsert ? null : values, isInsert ? values : null));
            }
            return changes;
        }

        /// <summary>
        /// The rows that make up the given files' records, read from the database, as RowChanges that insert them (isInsert) or remove them:
        /// each file's data row, its Markers row, its detections, and their video frames. Read in batches of files.
        /// They are in the order the database adds (isInsert) or removes them: additions parents first, removals children first.
        /// Undo applies a step's row changes in reverse order, so it re-inserts a file's data row before its children, and removes children first.
        /// Returns null if any file's data row can't be read.
        /// </summary>
        public List<RowChange> UndoReadFileRecordRows(IReadOnlyCollection<long> fileIDs, bool isInsert)
        {
            List<RowChange> dataRows = [];
            List<RowChange> markerRows = [];
            List<RowChange> detectionRows = [];
            List<RowChange> videoRows = [];
            bool hasDetections = Database.TableExists(DBTables.Detections);
            bool hasVideos = hasDetections && Database.TableExists(DBTables.DetectionsVideo);
            foreach (long[] chunk in fileIDs.Chunk(UndoIdsPerStatement))
            {
                string ids = string.Join(",", chunk);
                List<RowChange> chunkDataRows = UndoReadRowsAsChanges(DBTables.FileData, DatabaseColumn.ID, $"{DatabaseColumn.ID} IN ({ids})", isInsert);
                if (chunkDataRows == null || chunkDataRows.Count != chunk.Length)
                {
                    return null;
                }
                dataRows.AddRange(chunkDataRows);
                markerRows.AddRange(UndoReadRowsAsChanges(DBTables.Markers, DatabaseColumn.ID, $"{DatabaseColumn.ID} IN ({ids})", isInsert) ?? []);
                if (hasDetections)
                {
                    detectionRows.AddRange(UndoReadRowsAsChanges(DBTables.Detections, DetectionColumns.DetectionID, $"{DetectionColumns.ImageID} IN ({ids})", isInsert) ?? []);
                }
                if (hasVideos)
                {
                    // Keyed by DetectionID (one video frame row per detection) rather than rowid, as the VACUUM after deleting files can renumber rowids
                    videoRows.AddRange(UndoReadRowsAsChanges(DBTables.DetectionsVideo, DetectionColumns.DetectionID,
                        $"{DetectionColumns.DetectionID} IN (SELECT {DetectionColumns.DetectionID} FROM {DBTables.Detections} WHERE {DetectionColumns.ImageID} IN ({ids}))", isInsert) ?? []);
                }
            }
            return isInsert
                ? [.. dataRows, .. markerRows, .. detectionRows, .. videoRows]
                : [.. videoRows, .. detectionRows, .. markerRows, .. dataRows];
        }

        // The number of columns of a table, or 0 if it can't be read
        private int UndoCountColumns(string table)
        {
            return Database.GetDataTableFromSelect($"SELECT * FROM {table} LIMIT 0")?.Columns.Count ?? 0;
        }

        /// <summary>
        /// For Delete data: the rows that removing these files' data will remove, read just before, or null if the removal can't be recorded
        /// (it would hold more values than the undo history can, or the rows can't be read). In that case the history is cleared, as for
        /// any change that can't be undone, with a status bar note if it was too large. Record the rows with UndoRecordRowsRemoved once removed.
        /// </summary>
        public List<RowChange> UndoCaptureFilesRemoved(IReadOnlyCollection<long> fileIDs, string name)
        {
            // Each file's data row alone holds a value per column, so a removal too large to keep is known before reading anything
            long estimatedValues = (long)fileIDs.Count * Math.Max(1, UndoCountColumns(DBTables.FileData));
            if (estimatedValues > UndoHistory.MaximumCells)
            {
                UndoHistory.Clear($"'{name}' changed too many fields to be undone");
                UndoShowTooLargeMessage(name, (int)Math.Min(int.MaxValue, estimatedValues));
                return null;
            }
            List<RowChange> rows = UndoReadFileRecordRows(fileIDs, isInsert: false);
            if (rows == null)
            {
                UndoHistory.Clear($"The data '{name}' removes could not be read, so it can't be undone");
            }
            return rows;
        }

        /// <summary>
        /// Record a removal of files' data captured by UndoCaptureFilesRemoved, once done, while the in-memory file table still holds the files.
        /// Undoing it re-inserts the rows and shows the first of the files; redoing it shows the file just after that one that remains, or if none
        /// (e.g., the last file was deleted), the one just before. Where each file was in the file table is kept, so that while the same query selects the files, undoing and redoing update
        /// the file table in place rather than reselecting the files, as reselecting can be slow with many files.
        /// </summary>
        public void UndoRecordRowsRemoved(string name, List<RowChange> rows, IReadOnlyCollection<long> removedFileIDs, IReadOnlyList<FileSetAside> deletedFiles = null)
        {
            if (rows == null)
            {
                return;
            }
            HashSet<long> removed = [.. removedFileIDs];
            Dictionary<long, long> recordAfter = new(removed.Count);
            long previousId = UndoStep.NoRecordBefore;
            long firstRemoved = -1;
            long beforeFirst = -1;
            long afterFirst = -1;
            FileTable fileTable = FileTable;
            int count = fileTable?.RowCount ?? 0;
            for (int i = 0; i < count; i++)
            {
                long id = fileTable![i].ID;
                if (removed.Contains(id))
                {
                    recordAfter[id] = previousId;
                    if (firstRemoved < 0)
                    {
                        firstRemoved = id;
                        beforeFirst = previousId == UndoStep.NoRecordBefore ? -1 : previousId;
                    }
                }
                else if (firstRemoved >= 0 && afterFirst < 0)
                {
                    afterFirst = id;
                }
                previousId = id;
            }
            // In place only if every file was in the file table, and its order isn't random (a random sample)
            string selectQuery = FileTable?.SelectQuery;
            bool isInPlace = recordAfter.Count == removed.Count && selectQuery != null && !selectQuery.Contains("RANDOM()", StringComparison.OrdinalIgnoreCase);
            UndoRecord(new(name, [], null, rows)
            {
                ReselectAfterApplying = true,
                FileToShowAfterUndo = firstRemoved >= 0 ? firstRemoved : removedFileIDs.FirstOrDefault(-1),
                FileToShowAfterRedo = afterFirst >= 0 ? afterFirst : beforeFirst,
                RecordInsertedAfter = isInPlace ? recordAfter : null,
                FileTableSelectQuery = isInPlace ? selectQuery : null,
                DeletedFiles = deletedFiles?.Count > 0 ? deletedFiles : null,
            });
        }

        /// <summary>
        /// Record deleting files but not their data (Delete files), once done: the files moved into the DeletedFiles folder, and their
        /// Delete flags, which were cleared. Undoing it moves the files back and sets the flags again; redoing it does the deletion again.
        /// Like deleting them, both reselect the files.
        /// </summary>
        public void UndoRecordFilesDeleted(string name, List<CellChange> deleteFlagChanges, IReadOnlyList<FileSetAside> deletedFiles)
        {
            UndoRecord(new(name, deleteFlagChanges)
            {
                ReselectAfterApplying = true,
                DeletedFiles = deletedFiles.Count > 0 ? deletedFiles : null,
            });
        }

        /// <summary>
        /// Record the addition of several files' records at once (Duplicate in the Overview), once complete, as one undo step.
        /// Each record follows its original (originalFileIDs, in the same order) in the file table, and redoing puts it back there.
        /// </summary>
        public void UndoRecordFileRecordsAdded(string name, IReadOnlyList<long> fileIDs, IReadOnlyList<long> originalFileIDs)
        {
            if (fileIDs.Count == 0)
            {
                return;
            }
            // As for Delete data, a step too large to keep is known before reading the records (each holds a value per column)
            long estimatedValues = (long)fileIDs.Count * Math.Max(1, UndoCountColumns(DBTables.FileData));
            if (estimatedValues > UndoHistory.MaximumCells)
            {
                UndoHistory.Clear($"'{name}' changed too many fields to be undone");
                UndoShowTooLargeMessage(name, (int)Math.Min(int.MaxValue, estimatedValues));
                return;
            }
            List<RowChange> rows = UndoReadFileRecordRows(fileIDs, isInsert: true);
            if (rows == null)
            {
                UndoHistory.Clear($"'{name}' could not be recorded, so it can't be undone");
                return;
            }
            Dictionary<long, long> insertedAfter = new(fileIDs.Count);
            for (int i = 0; i < fileIDs.Count && i < originalFileIDs.Count; i++)
            {
                insertedAfter[fileIDs[i]] = originalFileIDs[i];
            }
            UndoRecord(new(name, [], null, rows)
            {
                FileToShowAfterUndo = originalFileIDs[0],
                FileToShowAfterRedo = fileIDs[0],
                RecordInsertedAfter = insertedAfter,
            });
        }

        /// <summary>
        /// Record the addition of a file's record (e.g., by Duplicate record or Extract video frame), once it is complete.
        /// Undoing it removes the record's rows, showing originalFileID (e.g., the record that was duplicated);
        /// redoing it shows the added record again. createdFile, if any, is moved aside (see FileSetAside).
        /// If the record can't be read back, the history is cleared instead, as the addition can't be undone.
        /// </summary>
        public void UndoRecordFileRecordAdded(string name, long fileID, long originalFileID, FileSetAside createdFile = null)
        {
            List<RowChange> rows = UndoReadFileRecordRows([fileID], isInsert: true);
            if (rows == null)
            {
                UndoHistory.Clear($"'{name}' could not be recorded, so it can't be undone");
                return;
            }
            // Like adding the record, undoing and redoing it update the in-memory file table directly rather than reselecting
            // (see UndoUpdateFileTableRows), as reselecting can be slow with many files
            UndoRecord(new(name, [], null, rows)
            {
                CreatedFile = createdFile,
                FileToShowAfterUndo = originalFileID,
                FileToShowAfterRedo = fileID,
            });
        }
        #endregion

        #region Database snapshots (Check in)
        // The folder (under the image set's Backups folder) holding the database copies that undoing and redoing a check-in put back
        private const string UndoCheckInFolder = "UndoCheckIn";

        private static string UndoCheckInFolderPath(string databasePath)
        {
            return Path.Combine(Path.GetDirectoryName(databasePath) ?? string.Empty, Constant.File.BackupFolder, UndoCheckInFolder);
        }

        // The copies made this session (by any image set), so that only they are deleted when their image set closes. Copies not made
        // this session, or kept because an undo of a check-in failed partway (see UndoKeepDatabaseCopy), may hold the only copy of some data,
        // so they are never deleted automatically. Static, as undoing a check-in reopens the image set (a new FileDatabase).
        private static readonly HashSet<string> undoDatabaseCopiesThisSession = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Lock undoDatabaseCopiesLock = new();

        /// <summary>
        /// A new path for a copy of the database kept for undoing or redoing a check-in (label says which, e.g., "before"), in the UndoCheckIn folder.
        /// The path is noted as one of this session's copies, so whatever is put there is deleted when the image set closes.
        /// </summary>
        public string UndoDatabaseCopyPath(string label)
        {
            string path = Path.Combine(UndoCheckInFolderPath(FilePath), $"{Path.GetFileNameWithoutExtension(FilePath)}.{label}.{DateTime.Now:yyyy-MM-dd.HH-mm-ss-fff}{Path.GetExtension(FilePath)}");
            lock (undoDatabaseCopiesLock)
            {
                undoDatabaseCopiesThisSession.Add(path);
            }
            return path;
        }

        /// <summary>
        /// Copy the database file, as it is now, for undoing or redoing a check-in (label says which, e.g., "before"). Returns the copy's path,
        /// or null if it couldn't be made. Only call this when no write is in progress (the database file alone then holds all the data).
        /// </summary>
        public string UndoTryCopyDatabase(string label)
        {
            try
            {
                Directory.CreateDirectory(UndoCheckInFolderPath(FilePath));
                string copyPath = UndoDatabaseCopyPath(label);
                System.IO.File.Copy(FilePath, copyPath, false);
                return copyPath;
            }
            catch (Exception exception)
            {
                TracePrint.CatchException(exception.Message);
                return null;
            }
        }

        /// <summary>
        /// Keep a check-in copy when its image set closes, as it may hold the only copy of the data (e.g., an undo of a check-in failed partway)
        /// </summary>
        public static void UndoKeepDatabaseCopy(string copyPath)
        {
            lock (undoDatabaseCopiesLock)
            {
                undoDatabaseCopiesThisSession.Remove(copyPath);
            }
        }

        /// <summary>
        /// Delete this session's check-in copies of this database (see UndoTryCopyDatabase), e.g., when the image set closes, as the undo history goes with it.
        /// All of this session's copies in the database's UndoCheckIn folder go, so copies made under an earlier name of the database go too.
        /// </summary>
        public static void UndoDeleteDatabaseCopies(string databasePath)
        {
            if (string.IsNullOrEmpty(databasePath))
            {
                return;
            }
            try
            {
                string folder = UndoCheckInFolderPath(databasePath);
                List<string> copies;
                lock (undoDatabaseCopiesLock)
                {
                    copies = [.. undoDatabaseCopiesThisSession.Where(copy => string.Equals(Path.GetDirectoryName(copy), folder, StringComparison.OrdinalIgnoreCase))];
                    undoDatabaseCopiesThisSession.ExceptWith(copies);
                }
                foreach (string copy in copies)
                {
                    FilesFolders.TryDeleteFileIfExists(copy);
                }
                if (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length == 0)
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception exception)
            {
                TracePrint.CatchException(exception.Message);
            }
        }

        // Record a check-in, once done, as a step undone and redone by swapping the database with its copy from before or after it.
        // Only the before copy exists to begin with: undoing moves the database to afterCopyPath and the before copy into its place, and redoing the reverse.
        // thresholdBefore: the bounding box display threshold before the check-in (see DatabaseSnapshot); the one after is read now.
        public void UndoRecordCheckIn(string name, string beforeCopyPath, string afterCopyPath, IReadOnlyList<string> checkedInPaths, float? thresholdBefore)
        {
            UndoRecord(new(name, [])
            {
                DatabaseSnapshot = new(beforeCopyPath, afterCopyPath, checkedInPaths)
                {
                    BoundingBoxThresholdBefore = thresholdBefore,
                    BoundingBoxThresholdAfter = UndoGetBoundingBoxThreshold()
                }
            });
        }

        // The bounding box display threshold stored in the database, or null if it can't be read (e.g., an older database without one)
        public float? UndoGetBoundingBoxThreshold()
        {
            return TryGetBoundingBoxDisplayThreshold(out float threshold) ? threshold : null;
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
        /// update can't be recorded: its rows can't be identified, or it changes more fields than the history can hold.
        /// In that case the undo history is cleared, as the update can't be undone and earlier edits could no longer be undone safely.
        /// The old values are read from the database rather than the in-memory rows, as callers may already have changed those rows
        /// (e.g., the date corrections), and the update may change rows outside the current selection (e.g., a CSV import).
        /// A field set more than once by the updates (e.g., cleared and then filled) keeps the last value set, as the database does.
        /// </summary>
        public List<CellChange> UndoCaptureBulk(IReadOnlyList<ColumnTuplesWithWhere> updates, UndoRequest undo)
        {
            ThrowIf.IsNullArgument(updates, nameof(updates));
            ThrowIf.IsNullArgument(undo, nameof(undo));
            List<long[]> rows = UndoResolveRows(updates);
            if (rows == null)
            {
                UndoHistory.Clear($"'{undo.Name}' changed fields in a way that can't be undone");
                return null;
            }

            // An update too large to keep is known from its size alone, before anything is built: e.g., a CSV import of a million files
            // would otherwise build a dictionary of every field only to refuse it. (This counts a field set twice twice, which is rare.)
            long fieldCount = 0;
            for (int i = 0; i < updates.Count; i++)
            {
                fieldCount += (long)rows[i].Length * updates[i].Columns.Count;
            }
            if (fieldCount > UndoHistory.MaximumCells)
            {
                UndoHistory.Clear($"'{undo.Name}' changed too many fields to be undone");
                UndoShowTooLargeMessage(undo.Name, (int)Math.Min(int.MaxValue, fieldCount));
                return null;
            }

            // Equal values share one string while the step is held (see UndoShareValue): e.g., a CSV import's many empty or repeated values
            Dictionary<string, string> sharedValues = new(StringComparer.Ordinal);

            // The new value of each field, in the order written
            Dictionary<(long Id, string DataLabel), string> newValues = [];
            for (int i = 0; i < updates.Count; i++)
            {
                foreach (long id in rows[i])
                {
                    foreach (ColumnTuple column in updates[i].Columns)
                    {
                        newValues[(id, column.Name)] = UndoShareValue(sharedValues, column.Value);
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

            Dictionary<(long Id, string DataLabel), string> oldValues = UndoReadValues(newValues.Keys, sharedValues);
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
            int fileCount = changes.Select(change => change.Id).Distinct().Count();
            UndoRecord(new($"{undo.Name} ({fileCount:N0} {(fileCount == 1 ? "file" : "files")})", changes) { ReselectAfterApplying = true });
        }

        // The current values of the given fields, as stored, read for up to UndoIdsPerStatement files per query.
        // All the fields named are read for each file, which for most updates (the same fields in every file) is exactly what's needed.
        // Returns null if a query fails, as recording only some of an update's fields would make undoing it partial.
        // If sharedValues is given, equal values read share one string (see UndoShareValue), for values the undo history will hold.
        private Dictionary<(long Id, string DataLabel), string> UndoReadValues(IEnumerable<(long Id, string DataLabel)> cells, Dictionary<string, string> sharedValues = null)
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
                        UndoAddRowValues(values, row, id, dataLabels, sharedValues);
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
                    UndoAddRowValues(values, row, Convert.ToInt64(row[0]), dataLabels, sharedValues);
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

        private static void UndoAddRowValues(Dictionary<(long Id, string DataLabel), string> values, DataRow row, long id, List<string> dataLabels, Dictionary<string, string> sharedValues)
        {
            for (int i = 0; i < dataLabels.Count; i++)
            {
                string value = row[i + 1] == DBNull.Value ? null : Convert.ToString(row[i + 1]);
                values[(id, dataLabels[i])] = sharedValues == null ? value : UndoShareValue(sharedValues, value);
            }
        }

        // The string already held for an equal value, or this one, which is then held for later equal values.
        // Values read from the database, or set per file (e.g., by a CSV import), are each a separate string even when equal,
        // which for a bulk step costs about 24–64 bytes per field on top of the field's 32 (see CellChange)
        private static string UndoShareValue(Dictionary<string, string> sharedValues, string value)
        {
            if (value == null)
            {
                return null;
            }
            if (sharedValues.TryGetValue(value, out string shared))
            {
                return shared;
            }
            sharedValues[value] = value;
            return value;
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
                // A step may have nothing to write (e.g., deleting a file that wasn't marked for deletion only moves the file)
                SqlOperationResult result = statements.Count == 0
                    ? SqlOperationResult.Ok()
                    : await Task.Run(() => Database.ExecuteNonQueryWithRollback(statements, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs));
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
                UndoReloadInMemoryTables(step, isUndo);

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
        // Rows are read in batches, grouped by table and by the columns compared, as a step can hold thousands (e.g., removing many files' data).
        private bool UndoRowsHoldExpectedValues(UndoStep step, bool isUndo)
        {
            foreach (IGrouping<(string Table, string KeyColumn, string Columns), RowChange> group in step.RowChanges.GroupBy(change =>
                (change.Table, change.KeyColumn, (isUndo ? change.After : change.Before) is { } expected ? string.Join("\u001F", expected.Keys) : null)))
            {
                (string table, string keyColumn, string columnsKey) = group.Key;
                foreach (RowChange[] chunk in group.Chunk(UndoIdsPerStatement))
                {
                    string keys = string.Join(",", chunk.Select(change => Sql.Quote(change.Key)));
                    if (columnsKey == null)
                    {
                        DataTable count = Database.GetDataTableFromSelect($"SELECT COUNT(*) FROM {table} WHERE {keyColumn} IN ({keys})");
                        if (count == null || count.Rows.Count == 0 || Convert.ToInt64(count.Rows[0][0]) != 0)
                        {
                            return false;
                        }
                        continue;
                    }
                    List<string> columns = [.. (isUndo ? chunk[0].After : chunk[0].Before).Keys];
                    DataTable rows = Database.GetDataTableFromSelect(
                        $"SELECT CAST({keyColumn} AS TEXT), {string.Join(", ", columns.Select(column => $"CAST({column} AS TEXT)"))} FROM {table} WHERE {keyColumn} IN ({keys})");
                    if (rows == null || rows.Rows.Count != chunk.Length)
                    {
                        return false;
                    }
                    Dictionary<string, RowChange> changeByKey = chunk.ToDictionary(change => change.Key, StringComparer.Ordinal);
                    foreach (DataRow row in rows.Rows)
                    {
                        if (!changeByKey.TryGetValue(Convert.ToString(row[0]) ?? string.Empty, out RowChange change))
                        {
                            return false;
                        }
                        IReadOnlyDictionary<string, string> expected = isUndo ? change.After : change.Before;
                        for (int i = 0; i < columns.Count; i++)
                        {
                            string current = row[i + 1] == DBNull.Value ? null : Convert.ToString(row[i + 1]);
                            if (!UndoIsSameValue(current, expected[columns[i]]))
                            {
                                return false;
                            }
                        }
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
                statements.AddRange(UndoBuildUpdateStatements(step, isUndo: true));
                for (int i = step.RowChanges.Count - 1; i >= 0; i--)
                {
                    statements.Add(UndoBuildRowStatement(step.RowChanges[i], isUndo: true));
                }
            }
            else
            {
                foreach (RowChange change in step.RowChanges)
                {
                    statements.Add(UndoBuildRowStatement(change, isUndo: false));
                }
                statements.AddRange(UndoBuildUpdateStatements(step, isUndo: false));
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
        // Data rows added or removed are handled in place where possible (see UndoIsFileTableUpdatedInPlace), otherwise by reselecting the files
        // (UndoStep.ReselectAfterApplying), done by the caller.
        private void UndoReloadInMemoryTables(UndoStep step, bool isUndo)
        {
            // Not when the selection is, or would become, empty, as reselecting also handles showing no files
            UndoIsFileTableUpdatedInPlace = !step.ReselectAfterApplying
                || (step.FileTableSelectQuery != null && step.Changes.Count == 0 && FileTable is { } fileTable
                    && string.Equals(fileTable.SelectQuery, step.FileTableSelectQuery, StringComparison.Ordinal)
                    && fileTable.RowCount > (isUndo ? 0 : step.RowChanges.Count(change => change.Table == DBTables.FileData)));
            if (UndoIsFileTableUpdatedInPlace)
            {
                UndoUpdateFileTableRows(step, isUndo);
            }
            else
            {
                undoFileTablePositionMap = null;
            }
            if (step.RowChanges.Any(change => change.Table == DBTables.Markers))
            {
                MarkersLoadRowsFromDatabase();
            }
            if (step.Changes.Any(change => change.DataLabel == DatabaseColumn.RelativePath))
            {
                // Files now point at other folders (e.g., Find missing file), so the folder list is rebuilt when next needed
                InvalidateAllFoldersCache();
            }
            if (step.RowChanges.Any(change => change.Table == DBTables.Detections || change.Table == DBTables.DetectionsVideo))
            {
                // The in-memory copy of the detections is rebuilt when next needed (see GetDetectionsFromFileID)
                detectionDataTable = null;
            }
            foreach (string table in step.RowChanges.Select(change => change.Table).Distinct())
            {
                if (UndoTryGetFolderLevel(table, out int level))
                {
                    MetadataTableLoadRowsFromDatabase(level);
                }
            }
        }

        // For a step that adds or removes a file's record without reselecting (e.g., Duplicate record, which avoids an expensive reselect):
        // remove its data row from the in-memory file table, or re-insert it after the record it follows (e.g., its original, as duplicating it did,
        // or for undoing Delete data, the record it followed). The other rows (detections etc.) are only in the database.
        // The positions changed are kept, so the display can be updated in place (see UndoTakeFileTablePositionMap).
        private void UndoUpdateFileTableRows(UndoStep step, bool isUndo)
        {
            undoFileTablePositionMap = null;
            if (FileTable == null)
            {
                return;
            }
            List<ImageRow> toRemove = [];
            List<long> toInsert = [];
            foreach (RowChange change in step.RowChanges.Where(change => change.Table == DBTables.FileData))
            {
                if (!long.TryParse(change.Key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long id))
                {
                    continue;
                }
                bool isNowPresent = (isUndo ? change.Before : change.After) != null;
                ImageRow inMemory = FileTable.Find(id);
                if (!isNowPresent && inMemory != null)
                {
                    toRemove.Add(inMemory);
                }
                else if (isNowPresent && inMemory == null)
                {
                    toInsert.Add(id);
                }
            }

            // Removed from the last position back, so the positions noted are those before any removal
            List<int> removedPositions = [.. toRemove.Select(row => FileTable.IndexOf(row)).Where(index => index >= 0).Order()];
            for (int i = removedPositions.Count - 1; i >= 0; i--)
            {
                FileTable.RemoveAt(removedPositions[i]);
            }

            List<long> insertedIds = [];
            Dictionary<long, DataRow> rowsById = [];
            foreach (long[] chunk in toInsert.Chunk(UndoIdsPerStatement))
            {
                DataTable rows = Database.GetDataTableFromSelect($"SELECT * FROM {DBTables.FileData} WHERE {DatabaseColumn.ID} IN ({string.Join(",", chunk)})");
                foreach (DataRow row in rows?.Rows.Cast<DataRow>() ?? [])
                {
                    rowsById[Convert.ToInt64(row[DatabaseColumn.ID], System.Globalization.CultureInfo.InvariantCulture)] = row;
                }
            }
            // A record may follow another one being put back (e.g., consecutive files whose data was removed), so that one goes in first
            HashSet<long> pending = [.. toInsert];
            Stack<long> chain = new();
            foreach (long first in toInsert)
            {
                for (long id = first; pending.Remove(id); id = step.RecordInsertedAfter?.GetValueOrDefault(id, -1) ?? -1)
                {
                    chain.Push(id);
                }
                while (chain.Count > 0)
                {
                    long id = chain.Pop();
                    if (!rowsById.TryGetValue(id, out DataRow row))
                    {
                        continue;
                    }
                    long followsId = step.RecordInsertedAfter?.GetValueOrDefault(id, -1) ?? step.FileToShowAfterUndo;
                    int index;
                    if (followsId == UndoStep.NoRecordBefore)
                    {
                        index = 0;
                    }
                    else if (followsId >= 0 && FileTable.Find(followsId) is { } follows)
                    {
                        index = FileTable.IndexOf(follows) + 1;
                    }
                    else if (step.FileTableSelectQuery == null)
                    {
                        // The record it follows (e.g., a duplicate's original) isn't in the current selection (e.g., another folder is shown),
                        // so neither is this one: it is only in the database
                        continue;
                    }
                    else
                    {
                        // The same query selects the files (see UndoReloadInMemoryTables), so the record belongs in the selection
                        index = FileTable.RowCount;
                    }
                    FileTable.InsertRow(index, row);
                    insertedIds.Add(id);
                }
            }
            // The inserted rows' final positions, once all are in
            List<int> insertedPositions = [.. insertedIds.Select(id => FileTable.Find(id) is { } row ? FileTable.IndexOf(row) : -1).Where(index => index >= 0).Order()];

            // Each inserted position less its rank: as the positions are sorted and distinct, these never decrease, so they can be binary searched.
            // A position p (once removals are taken off) moves on by one for each insertion at or before it, which is the number of these that are <= p.
            List<int> insertedLessRank = [.. insertedPositions.Select((inserted, rank) => inserted - rank)];
            int count = FileTable.RowCount;
            undoFileTablePositionMap = position =>
            {
                // A removed position becomes the file that followed it; each insertion at or before a position moves it on by one.
                // Binary searches, as the display may map many positions after a large undo (e.g., Delete data of thousands of files).
                int newPosition = position - UndoCountAtOrBelow(removedPositions, position - 1);
                newPosition += UndoCountAtOrBelow(insertedLessRank, newPosition);
                return Math.Clamp(newPosition, 0, Math.Max(0, count - 1));
            };
        }

        // The number of values in a sorted list that are at most the given value
        private static int UndoCountAtOrBelow(List<int> sorted, int value)
        {
            int low = 0;
            int high = sorted.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (sorted[middle] <= value)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            return low;
        }

        // Maps each file table position before the last in-place undo or redo (see UndoUpdateFileTableRows) to its position after; null if none
        private Func<int, int> undoFileTablePositionMap;

        /// <summary>
        /// Whether the last undo or redo updated the in-memory file table in place, so the files needn't be reselected even if its step
        /// says to (UndoStep.ReselectAfterApplying): e.g., undoing Delete data while the same query selects the files.
        /// </summary>
        public bool UndoIsFileTableUpdatedInPlace { get; private set; }

        /// <summary>
        /// The position mapping for the file table change made by the last undo or redo of an added or removed record, for updating
        /// whatever holds positions (e.g., the Overview's grid) in place, as duplicating does. Returns null if there was none; it is returned once.
        /// </summary>
        public Func<int, int> UndoTakeFileTablePositionMap()
        {
            Func<int, int> map = undoFileTablePositionMap;
            undoFileTablePositionMap = null;
            return map;
        }

        // One UPDATE statement per field and value, for up to UndoIdsPerStatement files each.
        // A Copy to all, for example, becomes a few statements per distinct old value rather than one per file.
        private static List<string> UndoBuildUpdateStatements(UndoStep step, bool isUndo)
        {
            Dictionary<(string DataLabel, string Value), List<long>> idsByFieldAndValue = [];
            foreach (CellChange change in step.Changes)
            {
                // A missing (NULL) value stays missing, rather than becoming an empty string
                (string, string) key = (change.DataLabel, isUndo ? change.OldValue : change.NewValue);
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
                    statements.Add($"UPDATE {DBTables.FileData} SET {dataLabel} = {UndoSqlValue(value)} WHERE {DatabaseColumn.ID} IN ({string.Join(",", chunk)})");
                }
            }
            return statements;
        }

        /// <summary>
        /// The relative path and file name of each of the given file IDs, for showing which files an undo step affects.
        /// Read from the database rather than the in-memory file table, as that table may be being updated on a background
        /// thread (e.g., during a large Copy to all) while the Undo/Redo operations window is refreshed. IDs no longer present are left out.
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
