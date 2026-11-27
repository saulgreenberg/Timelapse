using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Timelapse.Database;
using Timelapse.Undo;

namespace Timelapse.Dialog
{
    /// <summary>
    /// The Undo/Redo operations window (Edit > Show Undo/Redo window...): a table of the open image set's undo history, one row per edit,
    /// showing its operation, the field(s) it changed, the values changed from and to, and the file(s) it changed,
    /// with Undo and Redo buttons that step down and up the stack, a Clear button that empties it, and a Close button.
    /// A panel below the table shows the selected edit's details. Right-clicking an edit offers to undo (or redo) every edit up to it.
    /// The Undo and Redo buttons call the same undo and redo as the Edit menu and Ctrl+Z / Ctrl+Y.
    /// </summary>
    public partial class UndoStackWindow
    {
        #region Row shown in the table
        // One row of the table, and the step it shows. The 'current state' line is a row too, with only its Operation text.
        public sealed record StepRow(string Operation, string Fields, string From, string To, string Files, string Details,
                                     bool IsRedo, bool IsNext, bool IsCurrentStateLine, UndoStep Step = null);
        #endregion

        #region Private variables
        // How many file names are listed in the Files column for an edit that changed several files
        private const int FileNamesShown = 3;

        // How many individual changes are listed in a step's details
        private const int ChangesInDetails = 10;

        // Longer values are shortened around the part that was edited: in the table, in a table cell listing several fields, and in the details panel
        private const int ValueLengthShown = 40;
        private const int ValueLengthShownPerField = 20;
        private const int ValueLengthShownInDetails = 150;

        // When a long value is shortened, how much unchanged text is kept on each side of the edited part
        private const int ContextLength = 8;

        // Provides the open image set's database (or null), and performs an undo (true) or redo (false)
        private readonly Func<FileDatabase> getFileDatabase;
        private readonly Func<bool, Task> undoOrRedo;

        // The history changes many times in a row (e.g., once per keystroke), so refreshes are batched
        private readonly DispatcherTimer refreshTimer;

        // Notices when another image set is opened, whose history doesn't raise a change until it is first edited
        private readonly DispatcherTimer imageSetTimer;
        private FileDatabase shownFileDatabase;

        // Undo to here / Redo to here: the row right-clicked, whether its steps are being undone or redone one at a time,
        // and the pause after each step, so the stack can be seen changing
        private StepRow contextRow;
        private bool isStepping;
        private const int StepPauseMilliseconds = 400;

        // Each step is summarized once (it can have many cells), and again only if it has since changed (merged a later step)
        private readonly ConditionalWeakTable<UndoStep, StepSummary> summaries = new();

        // A field's change across a step: the old and new value, or null when the files had different values
        private sealed record FieldChange(string DataLabel, string OldValue, bool IsOldVarious, string NewValue, bool IsNewVarious);
        private sealed record StepSummary(int Version, int FileCount, List<long> SampleIds, List<FieldChange> FieldChanges, List<CellChange> SampleChanges);
        #endregion

        #region Constructor, Loaded, Closed
        public UndoStackWindow(Func<FileDatabase> getFileDatabase, Func<bool, Task> undoOrRedo)
        {
            InitializeComponent();
            this.getFileDatabase = getFileDatabase;
            this.undoOrRedo = undoOrRedo;
            refreshTimer = new(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (sender, _) => { (sender as DispatcherTimer)?.Stop(); RefreshList(); }, Dispatcher);
            refreshTimer.Stop();
            imageSetTimer = new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
            {
                if (!ReferenceEquals(shownFileDatabase, getFileDatabase()))
                {
                    RefreshList();
                }
            }, Dispatcher);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Message.BuildContentFromProperties();
            UndoHistory.Changed += UndoHistory_Changed;
            WatchColumnWidths(true);
            RefreshList();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            UndoHistory.Changed -= UndoHistory_Changed;
            WatchColumnWidths(false);
            refreshTimer.Stop();
            imageSetTimer.Stop();
        }
        #endregion

        #region Refreshing
        // May be raised on a background thread, so the refresh is scheduled on this window's thread
        private void UndoHistory_Changed(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                refreshTimer.Stop();
                refreshTimer.Start();
            }));
        }

        /// <summary>
        /// Show the current history: the steps that can be redone (greyed, furthest first), a line marking the current state,
        /// then the steps that can be undone (most recent first). Also sets whether the Undo and Redo buttons can be used.
        /// </summary>
        public void RefreshList()
        {
            FileDatabase fileDatabase = getFileDatabase();
            shownFileDatabase = fileDatabase;
            UndoHistory history = fileDatabase?.UndoHistory;
            if (history == null)
            {
                StepList.ItemsSource = null;
                ShowDetails();
                SetButtonsAndStatus(null, "No image set is open.");
                return;
            }

            (List<UndoStep> undoSteps, List<UndoStep> redoSteps) = history.GetSteps();
            List<StepSummary> undoSummaries = [.. undoSteps.Select(GetSummary)];
            List<StepSummary> redoSummaries = [.. redoSteps.Select(GetSummary)];

            // Look up the paths of all the files named in the table and the details at once
            List<long> ids = [.. undoSummaries.Concat(redoSummaries)
                .SelectMany(s => s.SampleIds.Concat(s.SampleChanges.Select(c => c.Id)))
                .Distinct()];
            Dictionary<long, string> paths = ids.Count > 0 ? fileDatabase.UndoGetFilePaths(ids) : [];

            List<StepRow> rows = [];
            // Redo steps: the furthest from the current state at the top, so the next one to redo sits just above the line
            for (int i = redoSteps.Count - 1; i >= 0; i--)
            {
                rows.Add(CreateRow(fileDatabase, redoSteps[i], redoSummaries[i], paths, isRedo: true, isNext: i == 0));
            }
            if (redoSteps.Count > 0 || undoSteps.Count > 0)
            {
                rows.Add(new("▲ can be redone      current state      can be undone ▼", string.Empty, string.Empty, string.Empty, string.Empty, null, false, false, true));
            }
            for (int i = 0; i < undoSteps.Count; i++)
            {
                rows.Add(CreateRow(fileDatabase, undoSteps[i], undoSummaries[i], paths, isRedo: false, isNext: i == 0));
            }
            StepList.ItemsSource = rows;

            // The details panel shows the step just below the 'current state' line (the next to undo), or else the one just above it (the next to redo)
            StepList.SelectedItem = rows.FirstOrDefault(r => r.IsNext && !r.IsRedo) ?? rows.FirstOrDefault(r => r.IsNext);
            ShowDetails();

            string status = undoSteps.Count == 0 && redoSteps.Count == 0
                ? history.LastClearReason != null
                    ? $"Nothing to undo. The history was last cleared because: {history.LastClearReason}."
                    : "Nothing to undo yet."
                : null;
            SetButtonsAndStatus(history, status);
        }

        private void SetButtonsAndStatus(UndoHistory history, string status)
        {
            UndoButton.IsEnabled = history?.CanUndo == true && !isStepping;
            RedoButton.IsEnabled = history?.CanRedo == true && !isStepping;
            ClearButton.IsEnabled = (history?.CanUndo == true || history?.CanRedo == true) && !isStepping;
            UndoButton.ToolTip = history?.UndoName != null ? $"Undo {history.UndoName}" : "Nothing to undo";
            RedoButton.ToolTip = history?.RedoName != null ? $"Redo {history.RedoName}" : "Nothing to redo";
            StatusText.Text = status ?? string.Empty;
            StatusText.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
        }
        #endregion

        #region Building the rows
        private StepSummary GetSummary(UndoStep step)
        {
            if (summaries.TryGetValue(step, out StepSummary summary) && summary?.Version == step.Version)
            {
                return summary;
            }
            HashSet<long> ids = [];
            List<long> sampleIds = [];
            List<CellChange> sampleChanges = [];
            // For each field, in the order first changed: its first old and new value, and whether any other file's differed
            Dictionary<string, (string Old, bool OldVarious, string New, bool NewVarious)> byField = [];
            List<string> fieldOrder = [];
            foreach (CellChange change in step.Changes)
            {
                if (ids.Add(change.Id) && sampleIds.Count < FileNamesShown)
                {
                    sampleIds.Add(change.Id);
                }
                if (sampleChanges.Count < ChangesInDetails)
                {
                    sampleChanges.Add(change);
                }
                if (!byField.TryGetValue(change.DataLabel, out var field))
                {
                    fieldOrder.Add(change.DataLabel);
                    byField[change.DataLabel] = (change.OldValue, false, change.NewValue, false);
                }
                else if (field is not { OldVarious: true, NewVarious: true })
                {
                    byField[change.DataLabel] = (field.Old, field.OldVarious || !IsSame(field.Old, change.OldValue),
                                                 field.New, field.NewVarious || !IsSame(field.New, change.NewValue));
                }
            }
            List<FieldChange> fieldChanges = [.. fieldOrder.Select(label => new FieldChange(label, byField[label].Old, byField[label].OldVarious, byField[label].New, byField[label].NewVarious))];
            summary = new(step.Version, ids.Count, sampleIds, fieldChanges, sampleChanges);
            summaries.AddOrUpdate(step, summary);
            return summary;
        }

        private static StepRow CreateRow(FileDatabase fileDatabase, UndoStep step, StepSummary summary, Dictionary<long, string> paths, bool isRedo, bool isNext)
        {
            // Field: the field's label, or all of them (e.g., for a QuickPaste)
            string fields = string.Join(", ", summary.FieldChanges.Select(f => fileDatabase.UndoFieldLabel(f.DataLabel)));

            // From and To: for one field just the values; for several, each prefixed by its field
            string from;
            string to;
            if (summary.FieldChanges.Count == 1)
            {
                (from, to) = FromTo(summary.FieldChanges[0], ValueLengthShown);
            }
            else
            {
                List<(string Label, string From, string To)> parts = [.. summary.FieldChanges.Select(f =>
                {
                    (string fieldFrom, string fieldTo) = FromTo(f, ValueLengthShownPerField);
                    return (fileDatabase.UndoFieldLabel(f.DataLabel), fieldFrom, fieldTo);
                })];
                from = string.Join("; ", parts.Select(p => $"{p.Label}: {p.From}"));
                to = string.Join("; ", parts.Select(p => $"{p.Label}: {p.To}"));
            }

            // Files: the file's name for one file, otherwise the count and the first few names
            List<string> names = [.. summary.SampleIds.Select(id => FileName(paths, id))];
            string files = summary.FileCount == 1
                ? names.FirstOrDefault() ?? string.Empty
                : $"{summary.FileCount:N0} files: {string.Join(", ", names)}{(summary.FileCount > names.Count ? ", …" : string.Empty)}";

            // A folder data edit changes a field of a folder's row rather than of files: show that field, its values, and the folder
            List<string> folderLines = [];
            if (summary.FieldChanges.Count == 0
                && step.RowChanges.FirstOrDefault(c => FileDatabase.UndoTryGetFolderLevel(c.Table, out _) && c.Before != null && c.After != null) is { } folderChange)
            {
                string dataLabel = folderChange.After.Keys.First();
                int labelStart = step.Name.IndexOf(": ", StringComparison.Ordinal);
                fields = labelStart >= 0 ? step.Name[(labelStart + 2)..] : dataLabel;
                (from, to) = Shown(folderChange.Before.GetValueOrDefault(dataLabel), folderChange.After[dataLabel], ValueLengthShown);
                // e.g., "📁 Station:Station4", with the folder's full path in the details
                files = fileDatabase.UndoFolderDisplayName(folderChange.Table, folderChange.Key);
                (string folderFrom, string folderTo) = Shown(folderChange.Before.GetValueOrDefault(dataLabel), folderChange.After[dataLabel], ValueLengthShownInDetails);
                folderLines = [string.Empty, $"{files}    ({folderChange.Key})", $"    Field:  {fields}", $"    From:   {folderFrom}", $"    To:      {folderTo}"];
            }

            // A folder's data created (or removed): show the folder
            if (summary.FieldChanges.Count == 0 && folderLines.Count == 0
                && step.RowChanges.FirstOrDefault(c => FileDatabase.UndoTryGetFolderLevel(c.Table, out _) && (c.IsInsert || c.IsRemove)) is { } folderRow)
            {
                files = fileDatabase.UndoFolderDisplayName(folderRow.Table, folderRow.Key);
                folderLines = [string.Empty, $"{files}    ({folderRow.Key})", folderRow.IsInsert ? "    Folder data created" : "    Folder data removed"];
            }

            // A step that adds or removes files' records (e.g., Duplicate record, Delete data): the files' names are in its recorded rows,
            // as the files may not be in the database (e.g., their data was removed)
            List<IReadOnlyDictionary<string, string>> fileRows = summary.FieldChanges.Count == 0 && folderLines.Count == 0
                ? [.. step.RowChanges.Where(c => c.Table == Constant.DBTables.FileData).Select(c => c.After ?? c.Before)]
                : [];
            if (fileRows.Count > 0)
            {
                List<string> rowNames = [.. fileRows.Take(FileNamesShown).Select(r => r.GetValueOrDefault(Constant.DatabaseColumn.File) ?? string.Empty)];
                files = fileRows.Count == 1
                    ? rowNames[0]
                    : $"{fileRows.Count:N0} files: {string.Join(", ", rowNames)}{(fileRows.Count > rowNames.Count ? ", …" : string.Empty)}";
                bool isAdded = step.RowChanges.First(c => c.Table == Constant.DBTables.FileData).IsInsert;
                folderLines = [string.Empty, isAdded ? "Records added:" : "Records removed:"];
                foreach (IReadOnlyDictionary<string, string> fileRow in fileRows.Take(ChangesInDetails))
                {
                    folderLines.Add($"    {System.IO.Path.Combine(fileRow.GetValueOrDefault(Constant.DatabaseColumn.RelativePath) ?? string.Empty, fileRow.GetValueOrDefault(Constant.DatabaseColumn.File) ?? string.Empty)}");
                }
                if (fileRows.Count > ChangesInDetails)
                {
                    folderLines.Add($"    … and {fileRows.Count - ChangesInDetails:N0} more");
                }
            }

            // A step that moved files into the DeletedFiles folder: name the files (deleting only a file, not its data, may change no field, e.g.,
            // when the file wasn't marked for deletion), and list them in the details
            if (step.DeletedFiles?.Count > 0)
            {
                if (fileRows.Count == 0)
                {
                    List<string> deletedNames = [.. step.DeletedFiles.Take(FileNamesShown).Select(f => System.IO.Path.GetFileName(f.Path))];
                    files = step.DeletedFiles.Count == 1
                        ? deletedNames[0]
                        : $"{step.DeletedFiles.Count:N0} files: {string.Join(", ", deletedNames)}{(step.DeletedFiles.Count > deletedNames.Count ? ", …" : string.Empty)}";
                }
                folderLines.Add(string.Empty);
                folderLines.Add($"Files moved to the {Constant.File.DeletedFilesFolder} folder:");
                foreach (FileSetAside deletedFile in step.DeletedFiles.Take(ChangesInDetails))
                {
                    folderLines.Add($"    {deletedFile.Path}");
                }
                if (step.DeletedFiles.Count > ChangesInDetails)
                {
                    folderLines.Add($"    … and {step.DeletedFiles.Count - ChangesInDetails:N0} more");
                }
            }

            // A check-in: undone or redone by restoring a copy of the whole database. Shows the databases checked in, relative to the root folder.
            if (step.DatabaseSnapshot != null)
            {
                IReadOnlyList<string> checkedIn = step.DatabaseSnapshot.CheckedInPaths ?? [];
                files = checkedIn.Count == 0 ? "(whole database)" : string.Join(", ", checkedIn);
                folderLines = checkedIn.Count == 0 ? [] : [string.Empty, checkedIn.Count == 1 ? "Database checked in:" : "Databases checked in:", .. checkedIn.Select(p => $"    {p}")];
                folderLines.Add(string.Empty);
                folderLines.Add(isRedo
                    ? "Redo restores the database as it was just after the check-in, then reopens the image set."
                    : "Undo restores the database as it was just before the check-in, then reopens the image set.");
            }

            // Details: the operation, then the first individual changes, each as its file's full path followed by
            // the field, and the values it changed from and to, on separate lines
            List<string> lines = [step.Name, .. folderLines];
            foreach (CellChange c in summary.SampleChanges)
            {
                (string changeFrom, string changeTo) = Shown(c.OldValue, c.NewValue, ValueLengthShownInDetails);
                lines.Add(string.Empty);
                lines.Add(paths.TryGetValue(c.Id, out string path) ? path : $"File ID {c.Id} (name unavailable: the database has changed since this step, e.g., by a check-in)");
                lines.Add($"    Field:  {fileDatabase.UndoFieldLabel(c.DataLabel)}");
                lines.Add($"    From:   {changeFrom}");
                lines.Add($"    To:      {changeTo}");
            }
            if (step.Changes.Count > summary.SampleChanges.Count)
            {
                lines.Add(string.Empty);
                lines.Add($"… and {step.Changes.Count - summary.SampleChanges.Count:N0} more changes");
            }

            return new(step.Name, fields, from, to, files, string.Join(Environment.NewLine, lines), isRedo, isNext, false, step);
        }

        // A field's change as From and To texts. '(various)' stands for values that differed between the files.
        private static (string From, string To) FromTo(FieldChange field, int maxLength)
        {
            (string from, string to) = Shown(field.IsOldVarious ? string.Empty : field.OldValue, field.IsNewVarious ? string.Empty : field.NewValue, maxLength);
            return (field.IsOldVarious ? "(various)" : from, field.IsNewVarious ? "(various)" : to);
        }

        /// <summary>
        /// An old and new value as shown: '(empty)' for an empty value. A value longer than maxLength is shortened around the
        /// part that was edited (the text between what the two values have in common at their start and at their end), keeping
        /// a little unchanged text on each side, with '…' marking what was left out. E.g., a long note where one word changed
        /// shows as '…quick brown fox…' and '…quick red fox…'.
        /// </summary>
        private static (string From, string To) Shown(string oldValue, string newValue, int maxLength)
        {
            string a = oldValue ?? string.Empty;
            string b = newValue ?? string.Empty;
            int prefix = 0;
            while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
            {
                prefix++;
            }
            int suffix = 0;
            while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
            {
                suffix++;
            }
            return (Excerpt(a, prefix, suffix, maxLength), Excerpt(b, prefix, suffix, maxLength));
        }

        // The part of a value around its edited part (which starts after 'prefix' characters and ends 'suffix' characters before the end)
        private static string Excerpt(string value, int prefix, int suffix, int maxLength)
        {
            if (value.Length == 0)
            {
                return "(empty)";
            }
            if (value.Length <= maxLength)
            {
                return value;
            }
            int start = Math.Max(0, prefix - ContextLength);
            int end = Math.Min(value.Length, value.Length - suffix + ContextLength);
            if (end - start > maxLength)
            {
                // The edited part itself is too long: show its beginning
                end = start + maxLength;
            }
            return (start > 0 ? "…" : string.Empty) + value[start..end] + (end < value.Length ? "…" : string.Empty);
        }

        private static string FileName(Dictionary<long, string> paths, long id)
        {
            return paths.TryGetValue(id, out string path) ? System.IO.Path.GetFileName(path) : "(name unavailable)";
        }

        private static bool IsSame(string a, string b)
        {
            return string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);
        }
        #endregion

        #region Column widths
        // Each column's share of the table's width: Operation, Field, From, To, Files
        private static readonly double[] ColumnProportions = [0.22, 0.13, 0.20, 0.20, 0.25];
        private const double MinimumColumnWidth = 30;

        // Columns the user has resized by dragging their header's edge. They keep that width; only the others are fitted.
        private readonly HashSet<GridViewColumn> userSizedColumns = [];
        private readonly DependencyPropertyDescriptor columnWidthDescriptor = DependencyPropertyDescriptor.FromProperty(GridViewColumn.WidthProperty, typeof(GridViewColumn));

        // True while the columns are being fitted, so those width changes aren't taken as the user's
        private bool isFittingColumns;

        private void WatchColumnWidths(bool isWatching)
        {
            foreach (GridViewColumn column in StepGridView.Columns)
            {
                if (isWatching)
                {
                    columnWidthDescriptor.AddValueChanged(column, Column_WidthChanged);
                }
                else
                {
                    columnWidthDescriptor.RemoveValueChanged(column, Column_WidthChanged);
                }
            }
        }

        private void Column_WidthChanged(object sender, EventArgs e)
        {
            if (!isFittingColumns && sender is GridViewColumn column)
            {
                userSizedColumns.Add(column);
            }
        }

        // Fit the columns to the table's width whenever it changes, so they fill it with no empty column at the end.
        // Columns the user has resized keep their width; the others share the remaining width in their usual proportions.
        private void StepList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Leave room for the vertical scroll bar and the table's border, so no horizontal scroll bar appears
            double available = StepList.ActualWidth - SystemParameters.VerticalScrollBarWidth - 10;
            int count = Math.Min(StepGridView.Columns.Count, ColumnProportions.Length);
            double remaining = available;
            double proportionsToFit = 0;
            for (int i = 0; i < count; i++)
            {
                if (userSizedColumns.Contains(StepGridView.Columns[i]))
                {
                    remaining -= StepGridView.Columns[i].ActualWidth;
                }
                else
                {
                    proportionsToFit += ColumnProportions[i];
                }
            }
            if (available <= 0 || proportionsToFit == 0)
            {
                return;
            }

            isFittingColumns = true;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (!userSizedColumns.Contains(StepGridView.Columns[i]))
                    {
                        StepGridView.Columns[i].Width = Math.Max(MinimumColumnWidth, Math.Floor(remaining * ColumnProportions[i] / proportionsToFit));
                    }
                }
            }
            finally
            {
                isFittingColumns = false;
            }
        }
        #endregion

        #region Details panel and Undo / Redo to here
        // Show the selected step's details in the panel below the table
        private void ShowDetails()
        {
            DetailsText.Text = (StepList.SelectedItem as StepRow)?.Details ?? string.Empty;
            DetailsText.ScrollToHome();
        }

        private void StepList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ShowDetails();
        }

        // The rows can't take the focus, so a click selects its row here (a right-click too, so the panel shows the step the menu acts on)
        private void StepItem_PreviewMouseButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is ListViewItem { DataContext: StepRow { IsCurrentStateLine: false } row })
            {
                StepList.SelectedItem = row;
            }
        }

        // Offer 'Undo to here' for a step that can be undone, or 'Redo to here' for one that can be redone; nothing elsewhere
        private void StepList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            contextRow = e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(StepList, source) is ListViewItem { DataContext: StepRow row }
                ? row
                : null;
            if (contextRow?.Step == null || isStepping)
            {
                e.Handled = true;
                return;
            }
            UndoOrRedoToHereMenuItem.Header = contextRow.IsRedo ? "Redo to here" : "Undo to here";
        }

        /// <summary>
        /// Undo (or redo) every step down (or up) to and including the one right-clicked, one step at a time, refreshing the table after each,
        /// so the stack can be seen changing. Each step is undone exactly as by the Undo button, so any dialog it shows appears with the stack
        /// as it would be had the steps been undone by hand. Stops early if a step isn't undone (e.g., its dialog was cancelled).
        /// </summary>
        private async void UndoOrRedoToHereMenuItem_Click(object sender, RoutedEventArgs e)
        {
            // Everything is caught, as an exception in an async void method would otherwise end Timelapse
            try
            {
                UndoStep target = contextRow?.Step;
                bool isUndo = contextRow?.IsRedo == false;
                if (target == null || isStepping)
                {
                    return;
                }
                isStepping = true;
                try
                {
                    RefreshList();
                    while (true)
                    {
                        List<UndoStep> steps = NextSteps(isUndo);
                        if (steps == null || !steps.Any(s => ReferenceEquals(s, target)))
                        {
                            // Done, or the step is no longer there (e.g., the history was cleared)
                            break;
                        }
                        UndoStep next = steps[0];
                        await undoOrRedo(isUndo);
                        RefreshList();
                        List<UndoStep> stepsAfter = NextSteps(isUndo);
                        if (ReferenceEquals(next, target) || stepsAfter == null || (stepsAfter.Count > 0 && ReferenceEquals(stepsAfter[0], next)))
                        {
                            // The last one is done, or the step wasn't undone (e.g., cancelled), so stop
                            break;
                        }
                        await Task.Delay(StepPauseMilliseconds);
                    }
                }
                finally
                {
                    isStepping = false;
                    RefreshList();
                }
            }
            catch (Exception exception)
            {
                Trace.WriteLine(exception);
            }
        }

        // The steps that can be undone (most recent first), or redone (next first), or null if no image set is open.
        // Fetched each time, as undoing a check-in reopens the image set (which carries on with the same history).
        private List<UndoStep> NextSteps(bool isUndo)
        {
            UndoHistory history = getFileDatabase()?.UndoHistory;
            if (history == null)
            {
                return null;
            }
            (List<UndoStep> undoSteps, List<UndoStep> redoSteps) = history.GetSteps();
            return isUndo ? undoSteps : redoSteps;
        }
        #endregion

        #region Buttons
        private void UndoButton_Click(object sender, RoutedEventArgs e)
        {
            UndoOrRedo(true);
        }

        private void RedoButton_Click(object sender, RoutedEventArgs e)
        {
            UndoOrRedo(false);
        }

        private void UndoOrRedo(bool isUndo)
        {
            undoOrRedo(isUndo).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    Trace.WriteLine(t.Exception);
                }
                // The history raises Changed when a step is undone or redone; this also covers a refused or empty undo
                Dispatcher.BeginInvoke(new Action(RefreshList));
            }, TaskScheduler.Default);
        }

        // Empty the undo and redo stacks. The data itself is unchanged; its edits just can no longer be undone or redone.
        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            getFileDatabase()?.UndoHistory.Clear("You cleared it in the Undo/Redo operations window");
            RefreshList();
        }

        // Closing unchecks Edit > Show Undo/Redo window... (see the Closed handler in TimelapseUndo.cs)
        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
        #endregion
    }
}
