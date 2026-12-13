using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Timelapse.ControlsMetadata;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using Timelapse.Util;
using TimelapseWpf.Toolkit;

namespace Timelapse.Dialog
{
    /// <summary>
    /// Interaction logic for RelativePathEditor.xaml
    /// </summary>
    public partial class RelativePathEditor 
    {
        private readonly FileDatabase FileDatabase;
        public RelativePathEditor(Window owner, FileDatabase fileDatabase) : base(owner)
        {
            InitializeComponent();
            FormattedDialogHelper.SetupStaticReferenceResolver(Message);
            Owner = owner;
            FileDatabase = fileDatabase;
            RelativePathControl.UndoStateChanged += RelativePathControl_UndoStateChanged;
            RelativePathControl.CanRepairChanged += RelativePathControl_CanRepairChanged;
        }

        // The Solution as written in the XAML, and the line about Preview and repair... added before its Undo line while that button is shown
        private string baseSolution;
        private const string UndoLine = "[li] Use [i]Undo[/i]";
        private const string RepairLine = "[li] click [i]Preview and repair...[/i] to see and then fix folders that don't fit your folder levels.";

        // The title as written in the XAML, and what is appended to it while folders diverge from the folder levels
        private string baseDialogTitle;
        private const string DivergeTitleSuffix = " - folders diverge from the expected folder structure";

        // CanRepair is true exactly when some folders don't fit the folder levels. Then the message shows the warning icon,
        // says so in its title, and explains the problem (a concise merge of the Problem and Reason in Edit | Analyze folder structure)
        private void RelativePathControl_CanRepairChanged(object sender, EventArgs e)
        {
            baseSolution ??= this.Message.Solution;
            baseDialogTitle ??= this.Message.DialogTitle;
            bool diverges = RelativePathControl.CanRepair;
            int undoIndex = baseSolution.IndexOf(UndoLine, StringComparison.Ordinal);
            this.Message.Solution = false == diverges
                ? baseSolution
                : undoIndex >= 0
                    ? baseSolution.Insert(undoIndex, RepairLine + " ")
                    : baseSolution + RepairLine;
            this.Message.Icon = diverges ? DialogIconType.Warning : DialogIconType.Information;
            this.Message.DialogTitle = diverges ? baseDialogTitle + DivergeTitleSuffix : baseDialogTitle;
            this.Message.Problem = diverges ? DivergenceProblem() : string.Empty;
            this.Message.BuildContentFromProperties();
        }

        private string DivergenceProblem()
        {
            string lowestLevelName = "lowest-level";
            if (FileDatabase?.MetadataInfo is { RowCount: > 0 } metadataInfo)
            {
                int lowestLevel = metadataInfo.RowCount;
                lowestLevelName = MetadataUI.CreateTemporaryAliasIfNeeded(lowestLevel, metadataInfo.FirstOrDefault(row => row.Level == lowestLevel)?.Alias);
            }
            return "Some folders (shown in red) diverge from the expected folder structure defined in your template: " +
                   $"they don't sit at the right folder levels, and/or they hold images or videos outside {lowestLevelName} folders." +
                   "[br]Divergence, while allowed, can result in inconsistent folder-level data.";
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await Window_LoadedAsync();
            }
            catch (Exception ex)
            {
                TracePrint.CatchException(ex.Message);
            }
        }

        private async Task Window_LoadedAsync()
        {
            // With folder levels: say what they are, and add the red bar to the Hint's list of what the folder icons show.
            // (The tree shows each folder's level, the line above it whether all fit, and every change explains its effect on folder data.)
            if (FileDatabase?.MetadataInfo is { RowCount: > 0 } metadataInfo)
            {
                int lowestLevel = metadataInfo.RowCount;
                string LevelName(int level) => MetadataUI.CreateTemporaryAliasIfNeeded(level, metadataInfo.FirstOrDefault(row => row.Level == level)?.Alias);
                this.Message.What += $"[li][e]Folder levels:[/e] {string.Join(" › ", Enumerable.Range(1, lowestLevel).Select(LevelName))}. " +
                                     $"Files belong only in {LevelName(lowestLevel)} folders.";
                const string mergeItem = "[li][i]Merge[/i]";
                const string namesItem = "[li]Folder names don't matter, only where folders and files sit in the levels.";
                this.Message.Hint = this.Message.Hint.Contains(mergeItem)
                    ? this.Message.Hint.Replace(mergeItem, namesItem + mergeItem)
                    : this.Message.Hint + namesItem;

                const string iconListEnd = "to locate it).";
                const string redBarItem = "[li][img:/Icons/FolderPhotos_Data.png] a folder with folder data (the red bar on the left of its icon).";
                this.Message.Hint = this.Message.Hint.Contains(iconListEnd)
                    ? this.Message.Hint.Replace(iconListEnd, iconListEnd + redBarItem)
                    : this.Message.Hint + "[li][img:/Icons/FolderPhotos_Data.png] A red bar on the left of a folder's icon means that folder has folder data.";
            }
            this.Message.BuildContentFromProperties();
            Dialogs.TryPositionAndFitDialogIntoWindow(this);

            // Set up a progress handler for long-running atomic operation
            InitalizeProgressHandler(BusyCancelIndicator);
            Mouse.OverrideCursor = Cursors.Wait;
            BusyCancelIndicator.Reset(true);

            bool result = await RelativePathControl.AsyncInitialize(this, FileDatabase, ProgressHandler, GlobalReferences.CancelTokenSource);

            BusyCancelIndicator.Reset(false);
            Mouse.OverrideCursor = null;
            if (result == false)
            {
                // Abort this, likely due to a user's progress cancel event
                DialogResult = false;
            }
        }

        private void UndoButton_Click(object sender, RoutedEventArgs e)
        {
            RelativePathControl.UndoLastChange();
        }

        // Enable the Undo button when there is something to undo, with its tooltip naming the change
        private void RelativePathControl_UndoStateChanged(object sender, EventArgs e)
        {
            UndoButton.IsEnabled = RelativePathControl.CanUndo;
            UndoButton.ToolTip = RelativePathControl.CanUndo ? $"Undo: {RelativePathControl.UndoDescription}" : "Nothing to undo";
        }

        private void DoneButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = RelativePathControl.WereEditsMade;
        }

        // Whether every change made in the editor was undone (or none was made). The main window then keeps its Edit | Undo history.
        public bool AreAllChangesUndone => RelativePathControl.AreAllChangesUndone;

        private void SortButton_Click(object sender, RoutedEventArgs e)
        {
            RelativePathControl.RebuildTreeAndNodes(true);
        }

        private void ExpandAll_Click(object sender, RoutedEventArgs e)
        {
            RelativePathControl.ExpandTreeView(true);
        }
        private void ContractAll_Click(object sender, RoutedEventArgs e)
        {
            RelativePathControl.ExpandTreeView(false);
        }

        // Used for debugging
        //private void RefreshCompletelyButton_Click(object sender, RoutedEventArgs e)
        //{
        //    this.RelativePathControl.Initialize(this, this.FileDatabase);
        //}

    }
}
