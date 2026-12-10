using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Timelapse.Constant;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Util;

namespace Timelapse.Dialog
{
    /// <summary>
    /// Renames the image and video files in one folder (not its sub-folders) using a name pattern, updating the database
    /// to match. Opened from the Folder editor's 'Rename files...' menu item. The work is done by FileRenamer.
    /// </summary>
    public partial class RenameFilesInFolder
    {
        #region Variables
        private readonly FileDatabase FileDatabase;
        private readonly string RelativePath;
        private readonly string FolderPath;
        private List<FileRenamer.FileToRename> Files = [];
        private List<FileRenamer.PlannedRename> Plan = [];
        private bool ExifDatesRead;
        private bool IsReady;   // set once the files are loaded, so option changes before then don't plan

        // Rebuilds the preview shortly after the user stops typing, rather than on every keystroke
        private readonly DispatcherTimer PreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

        // The date sources in the combo box: (label shown, data label; null for the file's metadata)
        private readonly List<(string Label, string DataLabel)> DateSources = [];

        // The data labels in the 'Data field...' insert list, in its order (after its first, prompt, item)
        private readonly List<string> InsertableFields = [];

        // Whether any files were renamed (so the Folder editor knows its data changed)
        public int RenamedCount { get; private set; }

        // The files renamed by this dialog (its ID, old and new name), so the folder editor can undo it
        public List<(long Id, string OldName, string NewName)> RenamedFiles { get; } = [];

        // Whether the main window let go of its files for a rename, so it must show them again afterwards
        public bool WereFilesReleased { get; private set; }
        #endregion

        #region Constructor and loading
        public RenameFilesInFolder(Window owner, FileDatabase fileDatabase, string relativePath) : base(owner)
        {
            InitializeComponent();
            FormattedDialogHelper.SetupStaticReferenceResolver(Message);
            Owner = owner;
            FileDatabase = fileDatabase;
            RelativePath = relativePath ?? string.Empty;
            FolderPath = System.IO.Path.Combine(fileDatabase.RootPathToImages, RelativePath);
            PreviewTimer.Tick += (_, _) =>
            {
                PreviewTimer.Stop();
                UpdatePreview();
            };
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                Message.BuildContentFromProperties();
                Dialogs.TryPositionAndFitDialogIntoWindow(this);
                InitalizeProgressHandler(BusyCancelIndicator);
                TextBlockFolder.Text = string.IsNullOrEmpty(RelativePath) ? $"{FileDatabase.RootPathToImages} (the root folder)" : FolderPath;

                // Date sources: the file's metadata, Timelapse's DateTime, then any custom Date or DateTime fields
                DateSources.Add(("File metadata (EXIF date taken)", null));
                DateSources.Add(("Timelapse field: DateTime", DatabaseColumn.DateTime));
                foreach (ControlRow control in FileDatabase.Controls)
                {
                    if (control.Type is Timelapse.Constant.Control.DateTime_ or Timelapse.Constant.Control.Date_)
                    {
                        DateSources.Add(($"Timelapse field: {control.Label} ({control.DataLabel})", control.DataLabel));
                    }
                }
                foreach ((string label, _) in DateSources)
                {
                    ComboBoxDateSource.Items.Add(label);
                }

                // The data fields that can be inserted as {Field:DataLabel}: all except the file's own name, folder and
                // delete flag, which aren't useful in a name
                ComboBoxInsertField.Items.Add("Data field...");
                foreach (ControlRow control in FileDatabase.Controls)
                {
                    if (control.DataLabel is DatabaseColumn.File or DatabaseColumn.RelativePath or DatabaseColumn.DeleteFlag) continue;
                    InsertableFields.Add(control.DataLabel);
                    ComboBoxInsertField.Items.Add(string.Equals(control.Label, control.DataLabel, StringComparison.Ordinal)
                        ? control.DataLabel
                        : $"{control.Label} ({control.DataLabel})");
                }
                ComboBoxInsertField.SelectedIndex = 0;

                // Start with the pattern used last time, if it suits this image set (e.g., any {Field:...} it uses exists here)
                string savedPattern = GlobalReferences.TimelapseState?.RenameFilesPattern;
                if (!string.IsNullOrWhiteSpace(savedPattern))
                {
                    string savedPatternProblem = FileRenamer.CheckPattern(savedPattern, FileDatabase);
                    if (savedPatternProblem == null)
                    {
                        TextBoxPattern.Text = savedPattern;
                    }
                    else
                    {
                        TextBoxPattern.Text = FileRenamer.DefaultPattern;
                        TextBlockPatternNote.Text = $"The pattern you used last time ({savedPattern}) can't be used here ({savedPatternProblem.TrimEnd('.')}), so the default pattern is shown instead.";
                        TextBlockPatternNote.Visibility = Visibility.Visible;
                    }
                }
                // ... and the other settings used last time
                RestoreOtherSettings();

                Mouse.OverrideCursor = Cursors.Wait;
                Files = await Task.Run(() => FileRenamer.GetFilesInFolder(FileDatabase, RelativePath));
                Mouse.OverrideCursor = null;
                IsReady = true;

                // The date source used last time, if this image set has it; otherwise Timelapse's DateTime. (Choosing file
                // metadata reads every image's date, with progress, as it's slower)
                string savedDateSource = GlobalReferences.TimelapseState?.RenameFilesDateSource ?? DatabaseColumn.DateTime;
                int dateSourceIndex = DateSources.FindIndex(source => string.Equals(source.DataLabel ?? FileRenamer.DateSourceMetadata, savedDateSource, StringComparison.Ordinal));
                ComboBoxDateSource.SelectedIndex = dateSourceIndex >= 0 ? dateSourceIndex : 1;
            }
            catch (Exception exception)
            {
                Mouse.OverrideCursor = null;
                TracePrint.CatchException(exception.Message);
                TextBlockSummary.Text = $"Couldn't read this folder's files: {exception.Message}";
            }
        }
        #endregion

        #region Inserting placeholders
        // An Insert button: puts its placeholder (its Tag) into the pattern at the cursor
        private void InsertPlaceholder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string placeholder })
            {
                InsertIntoPattern(placeholder);
            }
        }

        // The 'Data field...' list: inserts {Field:DataLabel} for the chosen field, then goes back to its prompt
        private void InsertField_Changed(object sender, SelectionChangedEventArgs e)
        {
            int index = ComboBoxInsertField.SelectedIndex;
            if (index <= 0 || index > InsertableFields.Count) return;
            InsertIntoPattern("{Field:" + InsertableFields[index - 1] + "}");
            ComboBoxInsertField.SelectedIndex = 0;
        }

        // Inserts text at the pattern's cursor, replacing any selected text, and leaves the cursor just after it
        private void InsertIntoPattern(string text)
        {
            int start = TextBoxPattern.SelectionStart;
            TextBoxPattern.SelectedText = text;   // replaces the selection (or inserts at the cursor if there is none)
            TextBoxPattern.SelectionLength = 0;
            TextBoxPattern.CaretIndex = start + text.Length;
            TextBoxPattern.Focus();
        }
        #endregion

        #region Placeholders as single units
        // In the pattern box, each complete placeholder (e.g. {Date:yyyy-MM-dd}) behaves as one unit: the cursor never rests
        // inside one, so it can't be typed into or have another placeholder inserted into it; clicking in one selects it all
        // (so typing or inserting replaces it, and Delete removes it); the arrow keys step over it; Backspace or Delete
        // next to it removes it whole; and a selection that partly covers one is widened to cover all of it.
        private bool AdjustingSelection;   // set while this code changes the selection, so its own change isn't re-adjusted

        private void TextBoxPattern_SelectionChanged(object sender, RoutedEventArgs e)
        {
            if (AdjustingSelection) return;
            int start = TextBoxPattern.SelectionStart;
            int end = start + TextBoxPattern.SelectionLength;
            int newStart = start;
            int newEnd = end;
            foreach ((int spanStart, int spanEnd) in FileRenamer.GetPlaceholderSpans(TextBoxPattern.Text))
            {
                if (start == end)
                {
                    // Just a cursor: inside a placeholder selects all of it
                    if (spanStart < start && start < spanEnd)
                    {
                        newStart = spanStart;
                        newEnd = spanEnd;
                    }
                }
                else
                {
                    // A selection: widen either end that falls inside a placeholder
                    if (spanStart < start && start < spanEnd) newStart = spanStart;
                    if (spanStart < end && end < spanEnd) newEnd = spanEnd;
                }
            }
            if (newStart == start && newEnd == end) return;

            // Changing the selection from within its own event is deferred until WPF has finished with the click or key
            // (and skipped if the text has changed in the meantime, as the positions would no longer apply)
            string textWhenChecked = TextBoxPattern.Text;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!string.Equals(TextBoxPattern.Text, textWhenChecked, StringComparison.Ordinal)) return;
                AdjustingSelection = true;
                try
                {
                    TextBoxPattern.Select(newStart, newEnd - newStart);
                }
                finally
                {
                    AdjustingSelection = false;
                }
            }), DispatcherPriority.Input);
        }

        private void TextBoxPattern_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            ModifierKeys modifiers = Keyboard.Modifiers;
            bool plain = (modifiers & (ModifierKeys.Shift | ModifierKeys.Control | ModifierKeys.Alt)) == 0;
            int selectionStart = TextBoxPattern.SelectionStart;
            int selectionLength = TextBoxPattern.SelectionLength;
            int caret = TextBoxPattern.CaretIndex;
            List<(int Start, int End)> spans = FileRenamer.GetPlaceholderSpans(TextBoxPattern.Text);

            switch (e.Key)
            {
                case Key.Back when selectionLength == 0:
                    // Just after a placeholder: remove it whole
                    foreach ((int start, int end) in spans)
                    {
                        if (end == caret)
                        {
                            RemoveFromPattern(start, end);
                            e.Handled = true;
                            return;
                        }
                    }
                    break;

                case Key.Delete when selectionLength == 0:
                    // Just before a placeholder: remove it whole
                    foreach ((int start, int end) in spans)
                    {
                        if (start == caret)
                        {
                            RemoveFromPattern(start, end);
                            e.Handled = true;
                            return;
                        }
                    }
                    break;

                case Key.Left when plain:
                    if (selectionLength > 0)
                    {
                        SetPatternCaret(selectionStart);   // collapse a selection (e.g. a selected placeholder) to its start
                        e.Handled = true;
                        return;
                    }
                    foreach ((int start, int end) in spans)
                    {
                        if (end == caret)
                        {
                            SetPatternCaret(start);   // step over the placeholder
                            e.Handled = true;
                            return;
                        }
                    }
                    break;

                case Key.Right when plain:
                    if (selectionLength > 0)
                    {
                        SetPatternCaret(selectionStart + selectionLength);
                        e.Handled = true;
                        return;
                    }
                    foreach ((int start, int end) in spans)
                    {
                        if (start == caret)
                        {
                            SetPatternCaret(end);
                            e.Handled = true;
                            return;
                        }
                    }
                    break;
            }
            // Anything else (typing, Shift or Ctrl with arrows, Home, End...) works as usual; if it leaves the cursor or
            // selection partly inside a placeholder, SelectionChanged widens it to the whole placeholder
        }

        private void SetPatternCaret(int index)
        {
            AdjustingSelection = true;
            try
            {
                TextBoxPattern.Select(index, 0);
            }
            finally
            {
                AdjustingSelection = false;
            }
        }

        private void RemoveFromPattern(int start, int end)
        {
            AdjustingSelection = true;
            try
            {
                TextBoxPattern.Select(start, end - start);
                TextBoxPattern.SelectedText = string.Empty;
                TextBoxPattern.Select(start, 0);
            }
            finally
            {
                AdjustingSelection = false;
            }
        }
        #endregion

        #region Options and preview
        private void Option_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsReady) return;
            PreviewTimer.Stop();
            PreviewTimer.Start();
        }

        private async void DateSource_Changed(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                if (!IsReady) return;
                if (ComboBoxDateSource.SelectedIndex == 0 && !ExifDatesRead)
                {
                    // Read each image's metadata date once, with progress, as it can take a while for many files
                    bool read = await ReadExifDatesAsync();
                    if (!read)
                    {
                        // Cancelled: go back to Timelapse's DateTime
                        ComboBoxDateSource.SelectedIndex = 1;
                        return;
                    }
                }
                UpdatePreview();
            }
            catch (Exception exception)
            {
                TracePrint.CatchException(exception.Message);
            }
        }

        private async Task<bool> ReadExifDatesAsync()
        {
            BusyCancelIndicator.Reset(true);
            TokenReset();
            try
            {
                await Task.Run(() => FileRenamer.ReadExifDates(FolderPath, Files, percent =>
                {
                    if (ReadyToRefresh())
                    {
                        Progress.Report(new(percent, $"Reading the date taken from {Files.Count} files...", true, false));
                    }
                }, Token));
                ExifDatesRead = true;
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                BusyCancelIndicator.Reset(false);
            }
        }

        // Works out the new names with the current options, and shows them
        private void UpdatePreview()
        {
            if (!IsReady) return;
            FileRenamer.RenameOptions options = GetOptions(out string optionError);
            Plan = optionError == null
                ? FileRenamer.Plan(FileDatabase, RelativePath, Files, options, out optionError)
                : [];

            if (optionError != null)
            {
                TextBlockPatternError.Text = optionError;
                TextBlockPatternError.Visibility = Visibility.Visible;
                DataGridPreview.ItemsSource = null;
                TextBlockSummary.Text = string.Empty;
                RenameButton.IsEnabled = false;
                return;
            }
            TextBlockPatternError.Visibility = Visibility.Collapsed;
            DataGridPreview.ItemsSource = Plan;

            int willRename = Plan.Count(p => p.WillRename);
            int problems = Plan.Count(p => p.IsProblem);
            int skipped = Plan.Count(p => p.IsSkipped);
            int unchanged = Plan.Count - willRename - problems - skipped;
            List<string> parts = [$"{Plan.Count} files: {willRename} to rename"];
            if (unchanged > 0) parts.Add($"{unchanged} unchanged");
            if (skipped > 0) parts.Add($"{skipped} missing (left as they are)");
            if (problems > 0) parts.Add($"{problems} with problems (shown in red) - fix them to rename");
            TextBlockSummary.Text = string.Join(", ", parts);
            RenameButton.IsEnabled = problems == 0 && willRename > 0;
        }

        private FileRenamer.RenameOptions GetOptions(out string error)
        {
            error = null;
            if (!int.TryParse(TextBoxCounterStart.Text, out int start))
            {
                error = "The counter's start must be a whole number.";
                return null;
            }
            if (!int.TryParse(TextBoxCounterStep.Text, out int step) || step == 0)
            {
                error = "The counter's step must be a whole number other than 0.";
                return null;
            }
            if (!int.TryParse(TextBoxCounterDigits.Text, out int digits) || digits < 1 || digits > 12)
            {
                error = "The counter's digits must be a number from 1 to 12.";
                return null;
            }

            int sourceIndex = Math.Max(0, ComboBoxDateSource.SelectedIndex);
            string dataLabel = sourceIndex < DateSources.Count ? DateSources[sourceIndex].DataLabel : DatabaseColumn.DateTime;
            return new()
            {
                Pattern = TextBoxPattern.Text,
                UseExifDates = dataLabel == null,
                DateDataLabel = dataLabel ?? DatabaseColumn.DateTime,
                OrderByDate = ComboBoxOrder.SelectedIndex != 1,
                CounterStart = start,
                CounterStep = step,
                CounterDigits = digits,
                DateTimeSeparator = GetDateTimeSeparator()
            };
        }

        // The separator chosen for plain {Date} and {Time} ("" for none)
        private string GetDateTimeSeparator()
        {
            return ComboBoxDateTimeSeparator.SelectedItem is ComboBoxItem { Tag: string separator }
                ? separator
                : FileRenamer.DefaultDateTimeSeparator;
        }
        #endregion

        #region Remembering the settings
        // Puts back the separator, counter and order used last time (the pattern and date source are restored in Window_Loaded)
        private void RestoreOtherSettings()
        {
            if (GlobalReferences.TimelapseState is not { } state) return;
            ComboBoxDateTimeSeparator.SelectedItem = ComboBoxDateTimeSeparator.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, state.RenameFilesDateTimeSeparator, StringComparison.Ordinal))
                ?? ComboBoxDateTimeSeparator.Items[0];
            TextBoxCounterStart.Text = state.RenameFilesCounterStart.ToString();
            TextBoxCounterStep.Text = state.RenameFilesCounterStep == 0 ? "1" : state.RenameFilesCounterStep.ToString();
            TextBoxCounterDigits.Text = state.RenameFilesCounterDigits is >= 1 and <= 12 ? state.RenameFilesCounterDigits.ToString() : "4";
            ComboBoxOrder.SelectedIndex = state.RenameFilesOrderByDate ? 0 : 1;
        }

        // Saves all the settings in the registry, so the dialog starts with them next time. Done when a rename is applied,
        // with the settings it used.
        private void SaveSettings(FileRenamer.RenameOptions options)
        {
            try
            {
                if (GlobalReferences.TimelapseState is not { } state || options == null) return;
                state.RenameFilesPattern = options.Pattern;
                state.RenameFilesDateTimeSeparator = options.DateTimeSeparator;
                state.RenameFilesDateSource = options.UseExifDates ? FileRenamer.DateSourceMetadata : options.DateDataLabel;
                state.RenameFilesCounterStart = options.CounterStart;
                state.RenameFilesCounterStep = options.CounterStep;
                state.RenameFilesCounterDigits = options.CounterDigits;
                state.RenameFilesOrderByDate = options.OrderByDate;
                state.WriteRenameFilesSettingsToRegistry();
            }
            catch (Exception exception)
            {
                TracePrint.CatchException(exception.Message);
            }
        }
        #endregion

        #region Buttons
        private void RenameButton_Click(object sender, RoutedEventArgs e)
        {
            // Plan again just before renaming, so the check for name clashes reflects the folder as it is now
            UpdatePreview();
            if (!RenameButton.IsEnabled) return;

            int count = Plan.Count(p => p.WillRename);
            if (MessageBox.Show(this, $"Rename {count} files in this folder?", "Rename files", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            {
                return;
            }
            SaveSettings(GetOptions(out _));

            Mouse.OverrideCursor = Cursors.Wait;
            FileRenamer.RenameResult result;
            List<(long Id, string OldName, string NewName)> willRename;
            try
            {
                // The main window may hold the shown image or video (or thumbnails) open, which would stop them being renamed
                if (GlobalReferences.MainWindow != null)
                {
                    GlobalReferences.MainWindow.ReleaseFilesForRenaming(Plan.Where(p => p.WillRename).Select(p => p.Id));
                    WereFilesReleased = true;
                }
                willRename = [.. Plan.Where(p => p.WillRename).Select(p => (p.Id, p.OldName, p.NewName))];
                result = FileRenamer.Rename(FileDatabase, RelativePath, Plan);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            RenamedCount += result.RenamedCount;
            if (result.Success)
            {
                // Renaming is all or nothing, so on success every planned file was renamed
                RenamedFiles.AddRange(willRename);
                MessageBox.Show(this, result.Message, "Rename files", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = RenamedCount > 0;
            }
            else
            {
                MessageBox.Show(this, result.Message, "Files were not renamed", MessageBoxButton.OK, MessageBoxImage.Warning);
                // Stay open, showing the folder as it now is
                Files = FileRenamer.GetFilesInFolder(FileDatabase, RelativePath);
                ExifDatesRead = false;
                if (ComboBoxDateSource.SelectedIndex == 0)
                {
                    ComboBoxDateSource.SelectedIndex = 1;
                }
                UpdatePreview();
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = RenamedCount > 0;
        }
        #endregion
    }
}
