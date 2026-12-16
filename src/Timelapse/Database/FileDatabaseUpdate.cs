using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.ControlsDataEntry;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.SearchingAndSorting;
using Timelapse.Undo;
using Timelapse.Util;

namespace Timelapse.Database
{
    // Filedatabase : Update methods
    // - Collects FileDatabase methods that updates the database and/or corresponding data structures
    public partial class FileDatabase
    {
        // Serializes concurrent in-memory FileTable writes to prevent DataTable UniqueConstraint
        // violations caused by concurrent background thread access to the DataTable's internal
        // hash structures (which are not thread-safe).
        private readonly SemaphoreSlim _fileTableWriteSemaphore = new(1, 1);

        #region Update Files
        /// <summary>
        /// Update the datalabel column in an ImageRow (identified by its fileID) and Database to the provided value
        /// </summary>
        public void UpdateFile(long fileID, string dataLabel, string value)
        {
            // Get the ImageRow identified by the fileID and set it to the new value.
            // The row may not be in the current selection (e.g., it came from SelectAllFiles), in which case
            // there is no in-memory row to update, but the database row still needs updating.
            ImageRow image = this.FileTable?.Find(fileID);
            image?.SetValueFromDatabaseString(dataLabel, value);

            // This change isn't recorded, so earlier edits can no longer be undone safely
            UndoHistory.Clear("A field was changed by an operation that isn't undoable");
            this.CreateBackupIfNeeded();

            // update the row in the database
            ColumnTuplesWithWhere columnToUpdate = new();
            columnToUpdate.Columns.Add(new(dataLabel, value)); // Populate the data
            columnToUpdate.SetWhere(fileID);

            SqlOperationResult updateResult = this.Database.Update(DBTables.FileData, columnToUpdate);
            // Database.Update already retried automatically (short budget, ~2.5s) before reporting
            // failure. Keep offering Retry/Restart/Shut Down for as long as it keeps failing -
            // TimelapseOperationRetryDialog itself handles Restart (launches a new instance and
            // shuts this one down) and covers the "give up" case via Shut Down, so no separate
            // fatal dialog is needed here.
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save your edit", updateResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                updateResult = this.Database.Update(DBTables.FileData, columnToUpdate);
            }
        }

        /// <summary>
        /// Async version of UpdateFile for use in async contexts (e.g. fire-and-forget update paths).
        /// Serialized with UpdateFilesCore via _fileTableWriteSemaphore to prevent concurrent
        /// DataTable access which can corrupt the UniqueConstraint's internal hash structures.
        /// If undoName is given (only for edits the user makes), the edit is recorded in the undo history under that name.
        /// Returns false if the edit couldn't be saved.
        /// </summary>
        public async Task<bool> UpdateFileAsync(long fileID, string dataLabel, string value, string undoName = null)
        {
            await _fileTableWriteSemaphore.WaitAsync();
            try
            {
                ImageRow image = this.FileTable?.Find(fileID);
                // Read the old value here, inside the semaphore, so that rapid edits (e.g., keystrokes) each see the value
                // left by the previous one. Without an in-memory row there is no old value, so the edit isn't recorded.
                string oldValue = undoName != null ? image?.GetValueDatabaseString(dataLabel) : null;
                if (undoName == null)
                {
                    // An edit that isn't recorded (e.g., a counter changed by adding a marker): earlier edits can no longer be undone safely
                    UndoHistory.Clear("A field was changed by an operation that isn't undoable");
                }
                image?.SetValueFromDatabaseString(dataLabel, value);

                this.CreateBackupIfNeeded();

                ColumnTuplesWithWhere columnToUpdate = new();
                columnToUpdate.Columns.Add(new(dataLabel, value));
                columnToUpdate.SetWhere(fileID);

                SqlOperationResult updateResult = this.Database.Update(DBTables.FileData, columnToUpdate);
                while (!updateResult.Success)
                {
                    // Database.Update already retried automatically (short budget, ~2.5s) before
                    // reporting failure. Keep offering Retry/Restart/Shut Down for as long as it
                    // keeps failing - no separate fatal dialog is needed here.
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save your edit", updateResult, this.FilePath);
                    if (retryChoice != true)
                    {
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return false;
                    }
                    updateResult = this.Database.Update(DBTables.FileData, columnToUpdate);
                }

                if (undoName != null && image != null)
                {
                    // Consecutive edits to the same field of the same file merge into one step (see UndoStep.Merge)
                    UndoRecord(new(undoName, [new CellChange(fileID, dataLabel, oldValue, value)], $"{dataLabel}|{fileID}"));
                }
                return true;
            }
            finally
            {
                _fileTableWriteSemaphore.Release();
            }
        }

        /// <summary>
        /// Set one property on all rows in the selected view to a given value
        /// If undo is given, the update is recorded in the undo history (see UndoRequest).
        /// </summary>
        public async Task UpdateFiles(ImageRow valueSource, DataEntryControl control, UndoRequest undo = null)
        {
            // We update the the files using the database format for dates (Time is the same across all of them)
            if (control is DataEntryDateTimeCustom dateTimeCustom)
            {
                if (dateTimeCustom.ContentControl.Value != null)
                {
                    string dateTimeAsDatabaseString = DateTimeHandler.ToStringDatabaseDateTime((DateTime)dateTimeCustom.ContentControl.Value);
                    await UpdateFiles(dateTimeAsDatabaseString, control.DataLabel, 0, CountAllCurrentlySelectedFiles - 1, undo);
                }
            }
            else if (control is DataEntryDate date)
            {
                if (date.ContentControl.Value != null)
                {
                    string dateAsDatabaseString = DateTimeHandler.ToStringDatabaseDate((DateTime)date.ContentControl.Value);
                    await UpdateFiles(dateAsDatabaseString, control.DataLabel, 0, CountAllCurrentlySelectedFiles - 1, undo);
                }
            }
            // No need to do DataEntryTime as the database and display format are the same.
            else
            {
                await UpdateFiles(valueSource, control.DataLabel, undo);
            }
        }

        public async Task UpdateFiles(ImageRow valueSource, DataEntryControl control, int from, int to, UndoRequest undo = null)
        {
            // We update the the files using the database format for dates (Time is the same across all of them)
            if (control is DataEntryDateTimeCustom dateTimeCustom)
            {
                if (dateTimeCustom.ContentControl.Value != null)
                {
                    string dateTimeAsDatabaseString = DateTimeHandler.ToStringDatabaseDateTime((DateTime)dateTimeCustom.ContentControl.Value);
                    await UpdateFiles(dateTimeAsDatabaseString, control.DataLabel, from, to, undo);
                }
            }
            else if (control is DataEntryDate date)
            {
                if (date.ContentControl.Value != null)
                {
                    string dateAsDatabaseString = DateTimeHandler.ToStringDatabaseDate((DateTime)date.ContentControl.Value);
                    await UpdateFiles(dateAsDatabaseString, control.DataLabel, from, to, undo);
                }
            }
            else if (control is DataEntryTime time)
            {
                if (time.ContentControl.Value != null)
                {
                    string timeString = DateTimeHandler.ToStringTime((DateTime)time.ContentControl.Value);
                    await UpdateFiles(timeString, control.DataLabel, from, to, undo);
                }
            }
            else
            {
                await UpdateFiles(valueSource, control.DataLabel, from, to, undo);
            }
        }

        public async Task UpdateFiles(ImageRow valueSource, string dataLabel, UndoRequest undo = null)
        {
            await UpdateFiles(valueSource, dataLabel, 0, CountAllCurrentlySelectedFiles - 1, undo);
        }



        // Given a list of column/value pairs (the string,object) and the FILE name indicating a row, update it
        // busyTimeoutMs defaults to 0 (short retry budget) since this is also called synchronously
        // from the UI thread (e.g. DataEntryHandler.DateTimeUpdate on every date/time picker edit).
        // Only pass ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs from call sites confirmed
        // to run on a background thread (see SQLiteNeededFixes.md finding #7).
        // Returns false if the update couldn't be saved.
        // If undo is given (e.g., by a populate dialog or CSV import), the update is recorded as one undo step (see UndoCaptureBulk).
        // Otherwise, unless the caller records the update for undo itself (isRecordedForUndo), the undo history is cleared,
        // as the update can't be undone and earlier edits could no longer be undone safely.
        public bool UpdateFiles(List<ColumnTuplesWithWhere> filesToUpdate, int busyTimeoutMs = 0, bool isRecordedForUndo = false, UndoRequest undo = null)
        {
            List<CellChange> undoChanges = null;
            if (undo != null)
            {
                undoChanges = UndoCaptureBulk(filesToUpdate, undo);
            }
            else if (!isRecordedForUndo)
            {
                UndoHistory.Clear("Fields were changed by an operation that isn't undoable");
            }
            CreateBackupIfNeeded();
            SqlOperationResult updateResult = Database.Update(DBTables.FileData, filesToUpdate, busyTimeoutMs);
            // Database.Update already retried automatically before reporting failure. Keep offering
            // Retry/Restart/Shut Down for as long as it keeps failing. Safe to call regardless of
            // which thread this runs on - TimelapseOperationRetryDialog self-marshals to the UI
            // thread if needed.
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, $"update {filesToUpdate.Count} file(s)", updateResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return false;
                }
                updateResult = Database.Update(DBTables.FileData, filesToUpdate, busyTimeoutMs);
            }
            UndoRecordBulk(undoChanges, undo);
            return true;
        }

        public void UpdateFiles(ColumnTuplesWithWhere filesToUpdate)
        {
            UndoHistory.Clear("Fields were changed by an operation that isn't undoable");
            List<ColumnTuplesWithWhere> imagesToUpdateList = [filesToUpdate];
            SqlOperationResult updateResult = Database.Update(DBTables.FileData, imagesToUpdateList);
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save your edit", updateResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                updateResult = Database.Update(DBTables.FileData, imagesToUpdateList);
            }
        }

        public void UpdateFiles(ColumnTuple columnToUpdate)
        {
            UndoHistory.Clear("Fields were changed by an operation that isn't undoable");
            SqlOperationResult updateResult = Database.Update(DBTables.FileData, columnToUpdate);
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save your changes", updateResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                updateResult = Database.Update(DBTables.FileData, columnToUpdate);
            }
        }

        // Given a range of selected files, update the field identified by dataLabel with the value from valueSource
        public async Task UpdateFiles(ImageRow valueSource, string dataLabel, int fromIndex, int toIndex, UndoRequest undo = null)
        {
            ThrowIf.IsNullArgument(valueSource, nameof(valueSource));
            await UpdateFiles(valueSource.GetValueDatabaseString(dataLabel), dataLabel, fromIndex, toIndex, undo);
        }

        // Given a range of selected files, update the field identified by dataLabel with the given value
        public async Task UpdateFiles(string value, string dataLabel, int fromIndex, int toIndex, UndoRequest undo = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(fromIndex);
            if (toIndex < fromIndex || toIndex > CountAllCurrentlySelectedFiles - 1)
            {
                throw new ArgumentOutOfRangeException(nameof(toIndex));
            }
            int count = toIndex - fromIndex + 1;
            await UpdateFilesCore(Enumerable.Range(fromIndex, count), count, dataLabel, value, undo);
        }

        // Given a list of selected files, update the field identified by dataLabel with the given value
        public async Task UpdateFiles(List<int> fileIndexes, string dataLabel, string value, UndoRequest undo = null)
        {
            ThrowIf.IsNullArgument(fileIndexes, nameof(fileIndexes));
            if (fileIndexes.Count == 0)
            {
                return;
            }
            await UpdateFilesCore(fileIndexes, fileIndexes.Count, dataLabel, value, undo);
        }

        // The minimum file count required before the BusyCancelIndicator progress is shown
        private const int ProgressIndicatorThreshold = 10000;

        // Updates both the in-memory FileTable rows and the database for each index in fileIndexes.
        // For large updates (above ProgressIndicatorThreshold) the BusyCancelIndicator is raised and
        // the loop runs on a background thread so the UI and progress bar remain responsive.
        // Performance note: the per-row cost is dominated by DataRow's internal record-versioning
        // machinery (proposed-record allocation + copy on every SetValueFromDatabaseString call);
        // this cannot be eliminated through the public DataRow API.
        // If undo is given, each row's old value is captured in the same loop, and the update is recorded in the undo history
        // once it has been saved. Capturing costs a small fraction of the loop (see UndoPlan.md, P1.1 and P1.4).
        private async Task UpdateFilesCore(IEnumerable<int> fileIndexes, int count, string dataLabel, string value, UndoRequest undo = null)
        {
            // Serialize with UpdateFileAsync to prevent concurrent DataTable access.
            // Concurrent Task.Run calls both touching the DataTable can corrupt the UniqueConstraint's
            // internal hash structures, manifesting as a spurious ConstraintException on the ID column.
            await _fileTableWriteSemaphore.WaitAsync();
            try
            {
                // Show the BusyCancelIndicator with a determinate progress bar for large updates
                bool showProgress = count >= ProgressIndicatorThreshold;
                BusyCancelIndicator bci = showProgress ? GlobalReferences.BusyCancelIndicator : null;
                if (bci != null)
                {
                    bci.Reset(true);
                    bci.UseStaticProgressBar = false;
                    bci.IsIndeterminate = false;
                    bci.CancelButtonIsEnabled = false;
                    bci.CancelButtonText = "Please wait...";
                    bci.Percent = 0;
                    bci.Message = $"Updating {dataLabel} for {count:N0} files...";
                }

                // Progress<T> captures the calling thread's SynchronizationContext, so reports are
                // automatically marshalled back to the UI thread to update the indicator safely.
                IProgress<ProgressBarArguments> progress = bci != null
                    ? new Progress<ProgressBarArguments>(args =>
                    {
                        bci.Percent = args.PercentDone;
                        bci.Message = args.Message;
                    })
                    : null;

                // Run the in-memory update loop on a background thread so the UI and progress bar
                // remain responsive.
                List<CellChange> undoChanges = undo != null ? new(count) : null;
                if (undo == null)
                {
                    UndoHistory.Clear("Fields were changed by an operation that isn't undoable");
                }
                List<long> listOfIDs = await Task.Run(() =>
                {
                    List<long> ids = new(count);
                    int reportEvery = 25000; //Math.Max(1, count / 100); // report approximately every 1%
                    int i = 0;
                    foreach (int index in fileIndexes)
                    {
                        if (FileTable[index] is not { } image)
                        {
                            TracePrint.StackTrace($"in FileDatabase.UpdateFiles: FileTable returned null as there is no index: {index}");
                            i++;
                            continue;
                        }
                        undoChanges?.Add(new(image.ID, dataLabel, image.GetValueDatabaseString(dataLabel), value));
                        image.SetValueFromDatabaseString(dataLabel, value);
                        ids.Add(image.ID);
                        i++;
                        if (progress != null && i % reportEvery == 0)
                        {
                            int percent = (int)(100.0 * i / count);
                            progress.Report(new(percent, $"Updating {dataLabel} for {i:N0}/{count:N0} files...", false, false));
                        }
                    }
                    return ids;
                });

                // Update bci directly — we're on the UI thread here, so direct assignment renders
                // immediately once the await below yields back to the dispatcher.
                bci?.Message = $"Updating the database for {count:N0} files...";

                // Wrapping Database.Update in Task.Run serves two purposes:
                // 1. The await yields to the dispatcher, allowing the message above to render.
                // 2. The database update itself no longer blocks the UI thread.
                SqlOperationResult result = await Task.Run(() =>
                {
                    CreateBackupIfNeeded();
                    return Database.Update(DBTables.FileData, Constant.DatabaseColumn.ID, listOfIDs, dataLabel, value, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs);
                });
                // Database.Update already retried automatically (extended background budget) before
                // reporting failure. Keep offering Retry/Restart/Shut Down for as long as it keeps
                // failing - no separate fatal dialog is needed here.
                while (!result.Success)
                {
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, $"update {dataLabel} for {count:N0} file(s)", result, this.FilePath);
                    if (retryChoice != true)
                    {
                        bci?.Reset(false);
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return;
                    }
                    result = await Task.Run(() => Database.Update(DBTables.FileData, Constant.DatabaseColumn.ID, listOfIDs, dataLabel, value, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs));
                }

                if (undoChanges != null)
                {
                    // Steps that may merge are keyed by the field and the exact set of files, so typing while the same files
                    // are selected merges, but editing a different selection starts a new step
                    string mergeKey = undo.MergeWithSameFiles ? $"{dataLabel}|{UndoFilesKey(listOfIDs)}" : null;
                    UndoRecord(new(undo.Name, undoChanges, mergeKey));
                }
                bci?.Reset(false);
            }
            finally
            {
                _fileTableWriteSemaphore.Release();
            }
        }

        // A short key identifying a set of file IDs (their count and a 64-bit FNV-1a hash), for merging undo steps
        private static string UndoFilesKey(List<long> ids)
        {
            unchecked
            {
                ulong hash = 14695981039346656037;
                foreach (long id in ids)
                {
                    hash = (hash ^ (ulong)id) * 1099511628211;
                }
                return $"{ids.Count}:{hash:x16}";
            }
        }
        #endregion

        #region Update Sync to database 
        public void UpdateSyncImageSetToDatabase()
        {
            // don't trigger backups on image set updates as none of the properties in the image set table is particularly important
            // For example, this avoids creating a backup when a custom selection is reverted to all when Timelapse exits.
            SqlOperationResult updateResult = Database.Update(DBTables.ImageSet, ImageSet.CreateColumnTuplesWithWhereByID());
            // Database.Update already retried automatically (short budget, ~2.5s) before reporting
            // failure. Keep offering Retry/Restart/Shut Down for as long as it keeps failing.
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save your sort/search settings", updateResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                updateResult = Database.Update(DBTables.ImageSet, ImageSet.CreateColumnTuplesWithWhereByID());
            }
        }

        // Write a file's whole Markers row. Returns false if it couldn't be saved (the user gave up retrying).
        // The caller records the change for undo (see MarkersUpdateMarkerRow).
        public bool UpdateSyncMarkerToDatabase(MarkerRow marker)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(marker, nameof(marker));

            CreateBackupIfNeeded();
            SqlOperationResult updateResult = Database.Update(DBTables.Markers, marker.CreateColumnTuplesWithWhereByID());
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save your marker changes", updateResult, this.FilePath);
                if (retryChoice != true)
                {
                    UndoHistory.Clear("A marker change could not be saved");
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return false;
                }
                updateResult = Database.Update(DBTables.Markers, marker.CreateColumnTuplesWithWhereByID());
            }
            return true;
        }
        #endregion

        #region Update Markers
        // The id is the row to update, the datalabels are the labels of each control to updata, 
        // and the markers are the respective point lists for each of those labels
        // ReSharper disable once UnusedMember.Global
        public void UpdateMarkers(List<ColumnTuplesWithWhere> markersToUpdate)
        {
            // update markers in database
            UndoHistory.Clear("Markers were changed");
            CreateBackupIfNeeded();
            SqlOperationResult updateResult = Database.Update(DBTables.Markers, markersToUpdate);
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save your marker changes", updateResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                updateResult = Database.Update(DBTables.Markers, markersToUpdate);
            }

            // Refresh the markers data table
            RefreshMarkers();
        }
        #endregion

        #region Update File Dates and Times
        // Update all selected files with the given time adjustment
        // If undo is given, the correction is recorded as one undo step (see UndoCaptureBulk); otherwise the undo history is cleared
        public void UpdateAdjustedFileTimes(TimeSpan adjustment, UndoRequest undo = null)
        {
            UpdateAdjustedFileTimes(adjustment, 0, CountAllCurrentlySelectedFiles - 1, undo);
        }

        // Update all selected files between the start and end row with the given time adjustment
        public void UpdateAdjustedFileTimes(TimeSpan adjustment, int startRow, int endRow, UndoRequest undo = null)
        {
            if (adjustment.Milliseconds != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(adjustment), "The current format of the time column does not support milliseconds.");
            }
            UpdateAdjustedFileTimes((_, _, _, imageTime) => imageTime + adjustment, startRow, endRow, CancellationToken.None, undo);
        }

        // Given a time difference in ticks, update all the date/time field in the database
        // Note that it does NOT update the dataTable - this has to be done outside of this routine by regenerating the datatables with whatever selection is being used..
        public void UpdateAdjustedFileTimes(Func<string, int, int, DateTime, DateTime> adjustment, int startRow, int endRow, CancellationToken token, UndoRequest undo = null)
        {
            // Check the arguments for null 
            ThrowIf.IsNullArgument(adjustment, nameof(adjustment));

            if (IsFileRowInRange(startRow) == false)
            {
                throw new ArgumentOutOfRangeException(nameof(startRow));
            }
            if (IsFileRowInRange(endRow) == false)
            {
                throw new ArgumentOutOfRangeException(nameof(endRow));
            }
            if (endRow < startRow)
            {
                throw new ArgumentOutOfRangeException(nameof(endRow), "endRow must be greater than or equal to startRow.");
            }
            if (CountAllCurrentlySelectedFiles == 0)
            {
                return;
            }

            // We now have an unselected temporary data table
            // Get the original value of each, and update each date by the corrected amount if possible
            List<ImageRow> filesToAdjust = [];
            int count = endRow - startRow + 1;
            int fileIndex = 0;
            for (int row = startRow; row <= endRow; ++row)
            {
                if (token.IsCancellationRequested)
                {
                    // A cancel was requested. Clear all pending changes and abort
                    return;
                }
                ImageRow image = FileTable[row];
                DateTime currentImageDateTime = image.DateTime;

                // adjust the date/time
                fileIndex++;
                DateTime newImageDateTime = adjustment.Invoke(image.File, fileIndex, count, currentImageDateTime);
                TimeSpan mostRecentAdjustment = newImageDateTime - currentImageDateTime;
                if (mostRecentAdjustment.Duration() < TimeSpan.FromSeconds(1))
                {
                    // Ignore changes if it results in less than a 1 second change, 
                    continue;
                }
                image.SetDateTime(newImageDateTime);
                filesToAdjust.Add(image);
            }

            if (token.IsCancellationRequested)
            {
                // Don't update the database, as a cancellation was requested.
                return;
            }

            // update the database with the new date/time values
            List<ColumnTuplesWithWhere> imagesToUpdate = [];
            foreach (ImageRow image in filesToAdjust)
            {
                imagesToUpdate.Add(image.GetDateTimeColumnTuples());
            }

            if (imagesToUpdate.Count > 0)
            {
                // The in-memory rows already have their new dates, so UndoCaptureBulk reads the old ones from the database
                List<CellChange> undoChanges = null;
                if (undo != null)
                {
                    undoChanges = UndoCaptureBulk(imagesToUpdate, undo);
                }
                else
                {
                    UndoHistory.Clear("Dates and times were corrected");
                }
                CreateBackupIfNeeded();
                // All four callers confirmed to run on a background thread (inside Task.Run) — see
                // SQLiteNeededFixes.md finding #7 — so it's safe to opt into the extended budget.
                SqlOperationResult updateResult = Database.Update(DBTables.FileData, imagesToUpdate, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs);
                // Database.Update already retried automatically (extended background budget) before
                // reporting failure. Keep offering Retry/Restart/Shut Down for as long as it keeps
                // failing. TimelapseOperationRetryDialog self-marshals to the UI thread, so it's safe
                // to call from this background-thread call site.
                while (!updateResult.Success)
                {
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, $"adjust the date/time of {imagesToUpdate.Count} file(s)", updateResult, this.FilePath);
                    if (retryChoice != true)
                    {
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return;
                    }
                    updateResult = Database.Update(DBTables.FileData, imagesToUpdate, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs);
                }
                UndoRecordBulk(undoChanges, undo);
            }
        }

        // Update all the date fields between the start and end index by swapping the days and months.
        // If undo is given, the swap is recorded as one undo step (see UndoCaptureBulk); otherwise the undo history is cleared
        public void UpdateExchangeDayAndMonthInFileDates(int startRow, int endRow, UndoRequest undo = null)
        {
            if (IsFileRowInRange(startRow) == false)
            {
                throw new ArgumentOutOfRangeException(nameof(startRow));
            }
            if (IsFileRowInRange(endRow) == false)
            {
                throw new ArgumentOutOfRangeException(nameof(endRow));
            }
            if (endRow < startRow)
            {
                throw new ArgumentOutOfRangeException(nameof(endRow), "endRow must be greater than or equal to startRow.");
            }
            if (CountAllCurrentlySelectedFiles == 0)
            {
                return;
            }

            // Get the original date value of each. If we can swap the date order, do so. 
            List<ColumnTuplesWithWhere> imagesToUpdate = [];
            for (int row = startRow; row <= endRow; row++)
            {
                ImageRow image = FileTable[row];
                DateTime originalDateTime = image.DateTime;

                if (DateTimeHandler.TrySwapDayMonth(originalDateTime, out DateTime reversedDateTime) == false)
                {
                    continue;
                }

                // Now update the actual database with the new date/time values stored in the temporary table
                image.SetDateTime(reversedDateTime);
                imagesToUpdate.Add(image.GetDateTimeColumnTuples());
            }

            if (imagesToUpdate.Count > 0)
            {
                // The in-memory rows already have their new dates, so UndoCaptureBulk reads the old ones from the database
                List<CellChange> undoChanges = null;
                if (undo != null)
                {
                    undoChanges = UndoCaptureBulk(imagesToUpdate, undo);
                }
                else
                {
                    UndoHistory.Clear("Dates were corrected");
                }
                CreateBackupIfNeeded();
                // Sole caller (DateTimeCorrectAmbiguous.xaml.cs) confirmed to run on a background
                // thread (inside Task.Run) — see SQLiteNeededFixes.md finding #7.
                SqlOperationResult updateResult = Database.Update(DBTables.FileData, imagesToUpdate, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs);
                while (!updateResult.Success)
                {
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, $"swap the day and month for {imagesToUpdate.Count} file(s)", updateResult, this.FilePath);
                    if (retryChoice != true)
                    {
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return;
                    }
                    updateResult = Database.Update(DBTables.FileData, imagesToUpdate, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs);
                }
                UndoRecordBulk(undoChanges, undo);
            }
        }
        #endregion

        #region Update RelativePaths (used mostly by RelativePathEditor)
        /// <summary>
        /// Rename a folder in the database (Folder editor | Rename folder): the relative paths of the files in it and in its
        /// sub-folders, and the folder data of it and its sub-folders at every folder level, all in one transaction.
        /// Paths match regardless of capitalization (as in Windows), so a change of capitalization alone also works.
        /// A folder selection (Select | Folder) in or under the folder follows it.
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool RenameFolderPath(string oldPath, string newPath)
        {
            return MoveFolderPath(oldPath, newPath, true, null, "rename the folder in the data file");
        }

        /// <summary>
        /// Move a folder in the database (Folder editor | dragging a folder onto another one), all in one transaction:
        /// - first delete the folder data rows in folderDataToDelete (level, path), e.g., data left at the destination for a folder that no longer exists,
        /// - then change the relative paths of the files in and under the folder,
        /// - and either move the folder's (and its sub-folders') folder data with it (keepFolderData, i.e., when it stays at the same level),
        ///   or delete that data, as it doesn't fit the levels the folders move to.
        /// Paths match regardless of capitalization. A folder selection in or under the folder follows it.
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool MoveFolderPath(string oldPath, string newPath, bool keepFolderData, List<(int Level, string Path)> folderDataToDelete,
            string operationDescription = "move the folder in the data file", List<FolderDataTransfer> folderDataTransfers = null)
        {
            List<string> queries = [];
            if (folderDataToDelete != null)
            {
                foreach ((int level, string path) in folderDataToDelete)
                {
                    string tableName = MetadataComposeTableNameFromLevel(level);
                    if (level > 1 && Database.TableExists(tableName))
                    {
                        queries.Add($"DELETE FROM {tableName} WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(path)} COLLATE NOCASE");
                    }
                }
            }
            // Folder data that keeps its meaning as the folder changes level is moved to a new parent (never copied).
            // Done before the moved folders' remaining data is deleted below
            foreach (FolderDataTransfer transfer in folderDataTransfers ?? [])
            {
                string tableName = MetadataComposeTableNameFromLevel(transfer.Level);
                if (transfer.Level <= 1 || false == Database.TableExists(tableName))
                {
                    continue;
                }
                queries.Add($"UPDATE {tableName} SET {DatabaseColumn.FolderDataPath} = {Sql.Quote(transfer.ToPath)} " +
                            $"WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(transfer.FromPath)} COLLATE NOCASE");
            }
            queries.Add(CreateRenameFolderPathQuery(DBTables.FileData, DatabaseColumn.RelativePath, oldPath, newPath));
            if (MetadataInfo != null)
            {
                foreach (MetadataInfoRow metadataInfoRow in MetadataInfo)
                {
                    // Level 1 is the root folder, whose folder data has an empty path, so it never changes
                    string tableName = MetadataComposeTableNameFromLevel(metadataInfoRow.Level);
                    if (metadataInfoRow.Level > 1 && Database.TableExists(tableName))
                    {
                        queries.Add(keepFolderData
                            ? CreateRenameFolderPathQuery(tableName, DatabaseColumn.FolderDataPath, oldPath, newPath)
                            : $"DELETE FROM {tableName} WHERE {CreateSameOrUnderFolderCondition(DatabaseColumn.FolderDataPath, oldPath)}");
                    }
                }
            }

            return ExecuteFolderPathQueries(queries, oldPath, newPath, operationDescription);
        }

        /// <summary>
        /// A copy of a folder data row, so it can be put back (Folder editor | Undo): its level, and every column's value, including its ID and path
        /// </summary>
        public sealed record FolderDataRowCopy(int Level, Dictionary<string, string> Values);

        /// <summary>
        /// Folder data at a level, moved from one folder's path to another's, as a moved folder changes level (Folder editor).
        /// Folder data is never copied by a folder edit: each set of folder data belongs to one folder.
        /// </summary>
        public sealed record FolderDataTransfer(int Level, string FromPath, string ToPath);

        /// <summary>
        /// Copies of the folder data rows in or under any of the folders, at every level below the root's, regardless of capitalization
        /// </summary>
        public List<FolderDataRowCopy> CopyFolderDataRowsInOrUnderFolders(IEnumerable<string> folders)
        {
            List<string> folderList = [.. folders];
            return CopyFolderDataRows(path => folderList.Any(folder => IsSameOrUnderFolder(path, folder)));
        }

        /// <summary>
        /// Copies of all the folder data rows, at every level below the root's
        /// </summary>
        public List<FolderDataRowCopy> CopyAllFolderDataRows()
        {
            return CopyFolderDataRows(_ => true);
        }

        private List<FolderDataRowCopy> CopyFolderDataRows(Func<string, bool> includePath)
        {
            List<FolderDataRowCopy> copies = [];
            if (MetadataTablesByLevel == null)
            {
                return copies;
            }
            foreach ((int level, DataTableBackedList<MetadataRow> rows) in MetadataTablesByLevel)
            {
                if (level <= 1 || rows == null)
                {
                    continue;
                }
                foreach (MetadataRow row in rows)
                {
                    if (includePath(row[DatabaseColumn.FolderDataPath]))
                    {
                        copies.Add(new(level, rows.ColumnNames.ToDictionary(column => column, column => row[column])));
                    }
                }
            }
            return copies;
        }

        /// <summary>
        /// Undo a folder move (Folder editor | Undo), all in one transaction: move the files' paths from currentPath back to originalPath,
        /// and replace the folder data in or under either path with the rows copied before the move (so data the move deleted or replaced comes back).
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool UndoMoveFolderPath(string currentPath, string originalPath, List<FolderDataRowCopy> savedRows, List<(int Level, string Path)> otherRowsToDelete = null)
        {
            List<string> queries = [];
            if (MetadataInfo != null)
            {
                foreach (MetadataInfoRow metadataInfoRow in MetadataInfo)
                {
                    string tableName = MetadataComposeTableNameFromLevel(metadataInfoRow.Level);
                    if (metadataInfoRow.Level > 1 && Database.TableExists(tableName))
                    {
                        queries.Add($"DELETE FROM {tableName} WHERE {CreateSameOrUnderFolderCondition(DatabaseColumn.FolderDataPath, currentPath)} " +
                                    $"OR {CreateSameOrUnderFolderCondition(DatabaseColumn.FolderDataPath, originalPath)}");
                    }
                }
            }
            // Rows the move put elsewhere, e.g., folder data moved to a new parent folder (which had none before)
            foreach ((int level, string path) in otherRowsToDelete ?? [])
            {
                string tableName = MetadataComposeTableNameFromLevel(level);
                if (level > 1 && Database.TableExists(tableName))
                {
                    queries.Add($"DELETE FROM {tableName} WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(path)} COLLATE NOCASE");
                }
            }
            queries.Add(CreateRenameFolderPathQuery(DBTables.FileData, DatabaseColumn.RelativePath, currentPath, originalPath));
            AddInsertFolderDataRowQueries(queries, savedRows);
            return ExecuteFolderPathQueries(queries, currentPath, originalPath, "undo the folder move in the data file");
        }

        /// <summary>
        /// The files in each of these folders (not their sub-folders): their ID and their relative path exactly as recorded
        /// </summary>
        public List<(long Id, string RelativePath)> GetFileIdsAndPathsInFolders(IEnumerable<string> folders)
        {
            List<string> folderList = [.. folders];
            List<(long Id, string RelativePath)> files = [];
            if (folderList.Count == 0)
            {
                return files;
            }
            string query = $"SELECT {DatabaseColumn.ID}, {DatabaseColumn.RelativePath} FROM {DBTables.FileData} " +
                           $"WHERE {DatabaseColumn.RelativePath} COLLATE NOCASE IN ({string.Join(", ", folderList.Select(Sql.Quote))})";
            System.Data.DataTable table = Database.GetDataTableFromSelect(query);
            if (table != null)
            {
                foreach (System.Data.DataRow row in table.Rows)
                {
                    files.Add((Convert.ToInt64(row[0]), row[1] as string ?? string.Empty));
                }
            }
            return files;
        }

        /// <summary>
        /// Undo finding missing folders (Folder editor | Undo), in one transaction: give the files their old relative paths back (by ID),
        /// and replace all the folder data with the rows copied before (as finding them can move folder data).
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool UndoFindMissingFolders(List<(long Id, string RelativePath)> oldFilePaths, List<FolderDataRowCopy> savedRows)
        {
            const int idsPerQuery = 500;
            List<string> queries = [];
            if (MetadataInfo != null)
            {
                foreach (MetadataInfoRow metadataInfoRow in MetadataInfo)
                {
                    string tableName = MetadataComposeTableNameFromLevel(metadataInfoRow.Level);
                    if (metadataInfoRow.Level > 1 && Database.TableExists(tableName))
                    {
                        queries.Add($"DELETE FROM {tableName}");
                    }
                }
            }
            foreach (IGrouping<string, (long Id, string RelativePath)> folder in (oldFilePaths ?? []).GroupBy(file => file.RelativePath, StringComparer.Ordinal))
            {
                foreach ((long Id, string RelativePath)[] chunk in folder.Chunk(idsPerQuery))
                {
                    queries.Add($"UPDATE {DBTables.FileData} SET {DatabaseColumn.RelativePath} = {Sql.Quote(folder.Key)} " +
                                $"WHERE {DatabaseColumn.ID} IN ({string.Join(", ", chunk.Select(file => file.Id))})");
                }
            }
            AddInsertFolderDataRowQueries(queries, savedRows);
            return ExecuteFolderPathQueries(queries, null, null, "undo finding the missing folder in the data file");
        }

        /// <summary>
        /// Delete these folder data rows (level, path), regardless of capitalization, in one transaction (Folder editor | Delete folder).
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool DeleteFolderDataRows(List<(int Level, string Path)> rows)
        {
            List<string> queries = [];
            foreach ((int level, string path) in rows ?? [])
            {
                string tableName = MetadataComposeTableNameFromLevel(level);
                if (level > 1 && Database.TableExists(tableName))
                {
                    queries.Add($"DELETE FROM {tableName} WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(path)} COLLATE NOCASE");
                }
            }
            return queries.Count == 0 || ExecuteFolderPathQueries(queries, null, null, "delete the folder data in the data file");
        }

        /// <summary>
        /// Put back folder data rows copied earlier (see CopyFolderDataRowsInOrUnderFolders), each with its old ID, in one transaction (Folder editor | Undo).
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool RestoreFolderDataRows(List<FolderDataRowCopy> rows)
        {
            List<string> queries = [];
            AddInsertFolderDataRowQueries(queries, rows);
            return queries.Count == 0 || ExecuteFolderPathQueries(queries, null, null, "put back the folder data in the data file");
        }

        /// <summary>
        /// Give a folder these folder data values at a level (data label, value), replacing any data it has there, in one transaction
        /// (Folder editor | Paste folder data). The row gets a new ID.
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool SetFolderDataRow(int level, string path, Dictionary<string, string> values)
        {
            string tableName = MetadataComposeTableNameFromLevel(level);
            if (level <= 1 || false == Database.TableExists(tableName) || values == null)
            {
                return false;
            }
            List<string> queries =
            [
                $"DELETE FROM {tableName} WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(path)} COLLATE NOCASE",
                $"INSERT INTO {tableName} ({string.Join(", ", values.Keys.Prepend(DatabaseColumn.FolderDataPath))}) " +
                $"VALUES ({string.Join(", ", values.Values.Select(value => value == null ? "NULL" : Sql.Quote(value)).Prepend(Sql.Quote(path)))})"
            ];
            return ExecuteFolderPathQueries(queries, null, null, "paste the folder data in the data file", "Folder data was pasted");
        }

        /// <summary>
        /// Undo a change to one folder's data (Folder editor | Undo of Paste folder data or Edit folder data): remove the folder's data at that
        /// level, then put back the row it had before (savedRow, with its old ID), or none if savedRow is null, in one transaction.
        /// Also for the root folder (level 1, whose path is empty).
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool PutBackFolderDataRow(int level, string path, FolderDataRowCopy savedRow)
        {
            string tableName = MetadataComposeTableNameFromLevel(level);
            if (level < 1 || false == Database.TableExists(tableName))
            {
                return false;
            }
            List<string> queries = [$"DELETE FROM {tableName} WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(path)} COLLATE NOCASE"];
            AddInsertFolderDataRowQueries(queries, savedRow == null ? [] : [savedRow]);
            return ExecuteFolderPathQueries(queries, null, null, "put back the folder data in the data file", "Folder data was changed");
        }

        // Queries that put copied folder data rows back, each with its old ID. (Copies of the root folder's row, at level 1, come only from
        // PutBackFolderDataRow: CopyFolderDataRowsInOrUnderFolders and CopyAllFolderDataRows leave it out, as folder moves never change it)
        private void AddInsertFolderDataRowQueries(List<string> queries, List<FolderDataRowCopy> savedRows)
        {
            foreach (FolderDataRowCopy savedRow in savedRows ?? [])
            {
                string tableName = MetadataComposeTableNameFromLevel(savedRow.Level);
                if (savedRow.Level < 1 || false == Database.TableExists(tableName))
                {
                    continue;
                }
                // The ID goes back unquoted, so the row gets its old ID
                string values = string.Join(", ", savedRow.Values.Select(pair =>
                    pair.Key == DatabaseColumn.ID && long.TryParse(pair.Value, out long id)
                        ? id.ToString()
                        : pair.Value == null ? "NULL" : Sql.Quote(pair.Value)));
                queries.Add($"INSERT INTO {tableName} ({string.Join(", ", savedRow.Values.Keys)}) VALUES ({values})");
            }
        }

        // Run the queries that change folder paths in one transaction, offering to retry if that fails, then refresh what depends on the paths:
        // the undo history is cleared, the folder lists and folder data are reloaded, and a folder selection in or under oldPath follows it to newPath.
        // Returns false if the database couldn't be updated, in which case nothing was changed.
        // undoClearReason: why the undo history was cleared, if it was
        private bool ExecuteFolderPathQueries(List<string> queries, string oldPath, string newPath, string operationDescription, string undoClearReason = "Folders were renamed or moved")
        {
            SqlOperationResult updateResult = Database.ExecuteNonQueryWithRollback(queries);
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, operationDescription, updateResult, FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return false;
                }
                updateResult = Database.ExecuteNonQueryWithRollback(queries);
            }

            // Field edits recorded by file ID stay undoable; steps that depend on files' folders or names are cleared
            UndoHistory.ClearIfAnyStepDependsOnFilePaths(undoClearReason);
            ResetAfterPossibleRelativePathChanges();
            InvalidateAllFoldersCache();
            MetadataTableLoadRowsFromDatabase();

            // Keep a folder selection on the folder (or the sub-folder it was on). No paths (null) leave it as it is
            SearchTerm relativePathTerm = CustomSelection?.SearchTerms.Find(term => term.DataLabel == DatabaseColumn.RelativePath);
            if (oldPath != null && newPath != null && relativePathTerm != null && IsSameOrUnderFolder(relativePathTerm.DatabaseValue, oldPath))
            {
                relativePathTerm.DatabaseValue = newPath + relativePathTerm.DatabaseValue[oldPath.Length..];
            }
            return true;
        }

        /// <summary>
        /// Move the files directly in a folder (not those in its sub-folders) into its new sub-folder, in the database only
        /// (Folder editor | Create a new folder and move this folder's image/video files into it).
        /// The folder's path matches regardless of capitalization, and each file keeps the folder's capitalization as recorded.
        /// No folder data changes: the files' folders at each existing level are the same as before.
        /// A folder selection on the folder still includes the files, as selections include sub-folders.
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool MoveFilesInFolderIntoSubfolder(string folderPath, string subfolderName)
        {
            string query;
            if (string.IsNullOrEmpty(folderPath))
            {
                // Files in the root folder
                query = $"UPDATE {DBTables.FileData} SET {DatabaseColumn.RelativePath} = {Sql.Quote(subfolderName)} " +
                        $"WHERE {DatabaseColumn.RelativePath} = '' OR {DatabaseColumn.RelativePath} IS NULL";
            }
            else
            {
                query = $"UPDATE {DBTables.FileData} SET {DatabaseColumn.RelativePath} = {DatabaseColumn.RelativePath} || {Sql.Quote("\\" + subfolderName)} " +
                        $"WHERE {DatabaseColumn.RelativePath} = {Sql.Quote(folderPath)} COLLATE NOCASE";
            }

            return ExecuteFilesFolderQuery(query, "move the files into the new folder in the data file");
        }

        /// <summary>
        /// Undo MoveFilesInFolderIntoSubfolder (Folder editor | Undo): move the files directly in the sub-folder back into the folder, in the database only.
        /// Each file's path keeps its capitalization, as only the sub-folder's name is taken off its end.
        /// Returns false if the database couldn't be updated (after offering to retry), in which case nothing was changed.
        /// </summary>
        public bool MoveFilesInSubfolderBackToFolder(string folderPath, string subfolderName)
        {
            string query;
            if (string.IsNullOrEmpty(folderPath))
            {
                // Back into the root folder
                query = $"UPDATE {DBTables.FileData} SET {DatabaseColumn.RelativePath} = '' " +
                        $"WHERE {DatabaseColumn.RelativePath} = {Sql.Quote(subfolderName)} COLLATE NOCASE";
            }
            else
            {
                string suffix = "\\" + subfolderName;
                query = $"UPDATE {DBTables.FileData} SET {DatabaseColumn.RelativePath} = " +
                        $"substr({DatabaseColumn.RelativePath}, 1, length({DatabaseColumn.RelativePath}) - length({Sql.Quote(suffix)})) " +
                        $"WHERE {DatabaseColumn.RelativePath} = {Sql.Quote(folderPath + suffix)} COLLATE NOCASE";
            }
            return ExecuteFilesFolderQuery(query, "move the files back in the data file");
        }

        // Run a query that changes the folder of some files, offering to retry if that fails, then refresh what depends on the files' folders.
        // Returns false if the database couldn't be updated, in which case nothing was changed.
        private bool ExecuteFilesFolderQuery(string query, string operationDescription)
        {
            SqlOperationResult updateResult = Database.ExecuteNonQueryWithRollback(query);
            while (!updateResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, operationDescription, updateResult, FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return false;
                }
                updateResult = Database.ExecuteNonQueryWithRollback(query);
            }

            // Field edits recorded by file ID stay undoable; steps that depend on files' folders or names are cleared
            UndoHistory.ClearIfAnyStepDependsOnFilePaths("Files were moved to another folder");
            ResetAfterPossibleRelativePathChanges();
            InvalidateAllFoldersCache();
            return true;
        }

        /// <summary>
        /// The folder level at which renaming oldPath to newPath would give two sets of folder data the same path, or 0 if none would.
        /// That happens when the folder being renamed (or one of its sub-folders) has data at a level, and that level also has data
        /// for a folder of the new name that isn't being renamed: data left behind, e.g., when all of a folder's files were removed.
        /// </summary>
        public int RenameFolderPathDataConflictLevel(string oldPath, string newPath)
        {
            if (MetadataTablesByLevel == null)
            {
                return 0;
            }
            foreach ((int level, DataTableBackedList<MetadataRow> rows) in MetadataTablesByLevel)
            {
                if (rows == null)
                {
                    continue;
                }
                List<string> renamedPaths = [];
                HashSet<string> otherPaths = new(StringComparer.OrdinalIgnoreCase);
                foreach (MetadataRow row in rows)
                {
                    string path = row[DatabaseColumn.FolderDataPath];
                    if (IsSameOrUnderFolder(path, oldPath))
                    {
                        renamedPaths.Add(newPath + path[oldPath.Length..]);
                    }
                    else if (path != null)
                    {
                        otherPaths.Add(path);
                    }
                }
                if (renamedPaths.Any(otherPaths.Contains))
                {
                    return level;
                }
            }
            return 0;
        }

        /// <summary>
        /// The folder data rows (level, path) in or under a folder, at every level below the root's, regardless of capitalization
        /// </summary>
        public List<(int Level, string Path)> GetFolderDataInOrUnderFolder(string folder)
        {
            List<(int Level, string Path)> found = [];
            if (MetadataTablesByLevel == null)
            {
                return found;
            }
            foreach ((int level, DataTableBackedList<MetadataRow> rows) in MetadataTablesByLevel)
            {
                if (level <= 1 || rows == null)
                {
                    continue;
                }
                foreach (MetadataRow row in rows)
                {
                    string path = row[DatabaseColumn.FolderDataPath];
                    if (IsSameOrUnderFolder(path, folder))
                    {
                        found.Add((level, path));
                    }
                }
            }
            return found;
        }

        /// <summary>
        /// True if a folder's data row at a level has nothing filled in: all of its fields are blank
        /// </summary>
        public bool IsFolderDataBlank(int level, string path)
        {
            if (MetadataTablesByLevel == null || false == MetadataTablesByLevel.TryGetValue(level, out DataTableBackedList<MetadataRow> rows) || rows == null)
            {
                return true;
            }
            MetadataRow row = rows.FirstOrDefault(r => string.Equals(r[DatabaseColumn.FolderDataPath], path, StringComparison.OrdinalIgnoreCase));
            if (row == null)
            {
                return true;
            }
            return rows.ColumnNames
                .Where(column => column != DatabaseColumn.ID && column != DatabaseColumn.FolderDataPath)
                .All(column => string.IsNullOrWhiteSpace(row[column]));
        }

        // A short label for a folder's data, so people can recognize it: its first filled-in value (in template order), shortened if long.
        // Null if there is no such row or nothing is filled in
        public string GetFolderDataLabel(int level, string path)
        {
            const int maximumLength = 30;
            if (MetadataTablesByLevel == null || false == MetadataTablesByLevel.TryGetValue(level, out DataTableBackedList<MetadataRow> rows) || rows == null)
            {
                return null;
            }
            MetadataRow row = rows.FirstOrDefault(r => string.Equals(r[DatabaseColumn.FolderDataPath], path, StringComparison.OrdinalIgnoreCase));
            string value = row == null
                ? null
                : rows.ColumnNames
                    .Where(column => column != DatabaseColumn.ID && column != DatabaseColumn.FolderDataPath)
                    .Select(column => row[column]?.Trim())
                    .FirstOrDefault(cell => false == string.IsNullOrEmpty(cell));
            if (value == null)
            {
                return null;
            }
            value = value.Replace("\r", " ").Replace("\n", " ");
            return value.Length > maximumLength ? value[..(maximumLength - 1)] + "…" : value;
        }

        // True if path is the folder or one of its sub-folders, regardless of capitalization
        public static bool IsSameOrUnderFolder(string path, string folder)
        {
            return path != null
                   && (path.Equals(folder, StringComparison.OrdinalIgnoreCase)
                       || path.StartsWith(folder + '\\', StringComparison.OrdinalIgnoreCase));
        }

        // Form: UPDATE table SET column = 'new' || substr(column, length('old') + 1)
        //       WHERE column = 'old' COLLATE NOCASE OR substr(column, 1, length('old\')) = 'old\' COLLATE NOCASE
        // i.e., replace the folder's path at the start of each path that is the folder or under it. Lengths are computed by SQLite
        // so they count characters as it does. (LIKE isn't used, as _ and % are common in folder names.)
        private static string CreateRenameFolderPathQuery(string tableName, string column, string oldPath, string newPath)
        {
            return $"UPDATE {tableName} SET {column} = {Sql.Quote(newPath)} || substr({column}, length({Sql.Quote(oldPath)}) + 1) " +
                   $"WHERE {CreateSameOrUnderFolderCondition(column, oldPath)}";
        }

        // Form: column = 'folder' COLLATE NOCASE OR substr(column, 1, length('folder\')) = 'folder\' COLLATE NOCASE
        // i.e., the path in column is the folder or one of its sub-folders, regardless of capitalization
        private static string CreateSameOrUnderFolderCondition(string column, string folder)
        {
            string folderQuoted = Sql.Quote(folder);
            string folderWithSeparatorQuoted = Sql.Quote(folder + '\\');
            return $"({column} = {folderQuoted} COLLATE NOCASE " +
                   $"OR substr({column}, 1, length({folderWithSeparatorQuoted})) = {folderWithSeparatorQuoted} COLLATE NOCASE)";
        }

        /// <summary>
        /// The number of files Timelapse has in a folder and its sub-folders, regardless of capitalization
        /// </summary>
        public int CountFilesInOrUnderFolder(string folder)
        {
            return Database.ScalarGetScalarFromSelectAsInt(
                $"SELECT COUNT(*) FROM {DBTables.FileData} WHERE {CreateSameOrUnderFolderCondition(DatabaseColumn.RelativePath, folder)}");
        }

        /// <summary>
        /// The length of the longest relative path of a file (its folder's relative path, a \, and its name) in or under a folder, or 0 if there are none.
        /// Used to check that moving or renaming the folder won't make a file's full path longer than Windows allows.
        /// </summary>
        public int LongestRelativeFilePathInOrUnderFolder(string folder)
        {
            return Database.ScalarGetScalarFromSelectAsInt(
                $"SELECT COALESCE(MAX(LENGTH({DatabaseColumn.RelativePath}) + 1 + LENGTH({DatabaseColumn.File})), 0) FROM {DBTables.FileData} " +
                $"WHERE {CreateSameOrUnderFolderCondition(DatabaseColumn.RelativePath, folder)}");
        }

        /// <summary>
        /// The length of the longest name of a file directly in a folder (not its sub-folders), or 0 if there are none
        /// </summary>
        public int LongestFileNameInFolder(string folder)
        {
            return Database.ScalarGetScalarFromSelectAsInt(
                $"SELECT COALESCE(MAX(LENGTH({DatabaseColumn.File})), 0) FROM {DBTables.FileData} " +
                $"WHERE {DatabaseColumn.RelativePath} = {Sql.Quote(folder ?? string.Empty)} COLLATE NOCASE");
        }

        /// <summary>
        /// One file in or under a folder (directlyInFolder: only directly in it), as its ID and relative path, or (-1, null) if there is none.
        /// The folder editor's crash journal uses it to tell, later, whether a change to the files' folders reached the database.
        /// </summary>
        public (long Id, string RelativePath) GetOneFileInFolder(string folder, bool directlyInFolder)
        {
            string condition = directlyInFolder
                ? $"{DatabaseColumn.RelativePath} = {Sql.Quote(folder ?? string.Empty)} COLLATE NOCASE"
                : CreateSameOrUnderFolderCondition(DatabaseColumn.RelativePath, folder);
            DataTable table = Database.GetDataTableFromSelect(
                $"SELECT {DatabaseColumn.ID}, {DatabaseColumn.RelativePath} FROM {DBTables.FileData} WHERE {condition} LIMIT 1");
            return table == null || table.Rows.Count == 0
                ? (-1, null)
                : (Convert.ToInt64(table.Rows[0][0]), table.Rows[0][1].ToString());
        }

        /// <summary>
        /// A file's relative path, read from the database file (not the cache), or null if there is no file with that ID
        /// </summary>
        public string GetFileRelativePath(long id)
        {
            DataTable table = Database.GetDataTableFromSelect(
                $"SELECT {DatabaseColumn.RelativePath} FROM {DBTables.FileData} WHERE {DatabaseColumn.ID} = {id}");
            return table == null || table.Rows.Count == 0 ? null : table.Rows[0][0].ToString();
        }

        /// <summary>
        /// Whether the database file has folder data at a level for exactly this folder path, with exactly this capitalization
        /// (so a change of capitalization alone counts as a change)
        /// </summary>
        public bool FolderDataRowExists(int level, string folder)
        {
            string tableName = MetadataComposeTableNameFromLevel(level);
            return Database.TableExists(tableName) && Database.ScalarGetScalarFromSelectAsInt(
                $"SELECT COUNT(*) FROM {tableName} WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(folder ?? string.Empty)}") > 0;
        }

        /// <summary>
        /// Give a folder the same folder data at a level as another one has: copy the other folder's row in that level's table,
        /// with the folder's path. Only for a deliberate copy chosen by the user (folder edits never copy folder data).
        /// Returns false if there was nothing to copy or the copy failed.
        /// </summary>
        public bool MetadataCopyFolderData(int level, string fromPath, string toPath)
        {
            string tableName = MetadataComposeTableNameFromLevel(level);
            if (false == Database.TableExists(tableName) || null == MetadataTablesByLevel || false == MetadataTablesByLevel.TryGetValue(level, out DataTableBackedList<MetadataRow> rows))
            {
                return false;
            }
            List<string> dataColumns = [.. rows.ColumnNames.Where(column => column != DatabaseColumn.ID && column != DatabaseColumn.FolderDataPath)];
            string columns = string.Join(", ", dataColumns.Prepend(DatabaseColumn.FolderDataPath));
            string values = string.Join(", ", dataColumns.Prepend(Sql.Quote(toPath)));
            string query = $"INSERT INTO {tableName} ({columns}) SELECT {values} FROM {tableName} " +
                           $"WHERE {DatabaseColumn.FolderDataPath} = {Sql.Quote(fromPath)} COLLATE NOCASE LIMIT 1";
            SqlOperationResult result = Database.ExecuteNonQueryWithRollback(query);
            if (false == result.Success)
            {
                TracePrint.PrintMessage($"MetadataCopyFolderData: could not copy {tableName} '{fromPath}' to '{toPath}': {result}");
                return false;
            }
            return true;
        }
        #endregion
    }
}
