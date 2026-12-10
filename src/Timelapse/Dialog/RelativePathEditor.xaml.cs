using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using Timelapse.Util;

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
            // With folder levels, say briefly how the editor treats folder data (this replaces a warning shown before the editor opened)
            if (FileDatabase?.MetadataInfo is { RowCount: > 0 })
            {
                this.Message.What += "[li] #Crimson[[e]Folder levels:[/e]] each folder's level is shown after its name, in red if the folder doesn't fit your levels. " +
                                     "Renaming and moving folders keep their folder data where possible.";
                this.Message.Solution += "[li] #Crimson[[e]When moving a folder,[/e]] read any warnings about the move, e.g., about folder data that would be deleted.";

                // Add the red bar to the Hint's list of what the folder icons show
                const string iconListEnd = "in your sub-folder structure.";
                const string redBarItem = "[li] has folder data associated with that folder, shown as a red bar on the left of its icon.";
                this.Message.Hint = this.Message.Hint.Contains(iconListEnd)
                    ? this.Message.Hint.Replace(iconListEnd, "in your sub-folder structure," + redBarItem)
                    : this.Message.Hint + "[li] A red bar on the left of a folder's icon means that folder has folder data associated with it.";
            }
            this.Message.Solution += "[li] Use [i]Undo[/i] to reverse your changes, one at a time, until you click [i]Done[/i].";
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
