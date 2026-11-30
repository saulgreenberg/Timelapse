using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Timelapse.Dialog;

namespace TimelapseTemplateEditor.Dialog
{
    /// <summary>
    /// Lets the user choose one of the taxa GBIF offers when there is no clear single match for a name.
    /// </summary>
    public partial class SelectGbifCandidate
    {
        public GbifCandidate SelectedCandidate { get; private set; }

        // True if the user chose Skip, which leaves this name out. Cancel instead stops looking up the remaining names.
        public bool IsSkipped { get; private set; }

        // canSkip is for when this is one of several names being looked up, where Skip leaves this one out and goes on to the next
        public SelectGbifCandidate(Window owner, string scientificName, List<GbifCandidate> candidates, bool canSkip = false)
        {
            InitializeComponent();
            Owner = owner;
            Message.Text = canSkip
                ? $"GBIF lists these possibilities for '{scientificName}'. Select one to add it to the table, " +
                  "Skip to leave this name out and go on to the next one, or Cancel to stop looking up the remaining names."
                : $"GBIF lists these possibilities for '{scientificName}'. Select one to fill in the definition's fields with it.";
            SkipButton.Visibility = canSkip ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.ToolTip = canSkip ? "Stop looking up the remaining names, leaving the table unchanged" : "Leave the definition unchanged";
            CandidatesGrid.ItemsSource = candidates;
        }

        private void SelectGbifCandidate_OnLoaded(object sender, RoutedEventArgs e)
        {
            Dialogs.TryPositionAndFitDialogIntoWindow(this);
        }

        private void CandidatesGrid_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            OkButton.IsEnabled = CandidatesGrid.SelectedItem != null;
        }

        private void CandidatesGrid_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // Ignore double clicks that aren't on a row, e.g., on a column header
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(CandidatesGrid, source) is DataGridRow)
            {
                OkButton_OnClick(sender, e);
            }
        }

        private void SkipButton_OnClick(object sender, RoutedEventArgs e)
        {
            IsSkipped = true;
            DialogResult = false;
        }

        private void OkButton_OnClick(object sender, RoutedEventArgs e)
        {
            SelectedCandidate = CandidatesGrid.SelectedItem as GbifCandidate;
            DialogResult = SelectedCandidate != null;
        }
    }
}
