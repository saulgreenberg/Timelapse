using System.Windows;
using Timelapse.Dialog;
using ConstantFile = Timelapse.Constant.File;

namespace Timelapse.Standards
{
    /// <summary>
    /// Explains what a taxon list file is and how to create one, and asks the user to locate one.
    /// A file with a problem is reported here, so the user can select another one.
    /// </summary>
    public partial class CamtrapDPPopulateFromTaxonList
    {
        public CamtrapDPTaxonList TaxonList { get; private set; }
        public bool ReplaceExistingDefinitions => true == ReplaceDefinitions.IsChecked;

        public CamtrapDPPopulateFromTaxonList(Window owner, int existingDefinitionsCount)
        {
            InitializeComponent();
            Owner = owner;
            if (existingDefinitionsCount > 0)
            {
                ExistingDefinitionsMessage.Text = $"The datapackage taxonomic information list already has {existingDefinitionsCount} definition(s):";
                ExistingDefinitionsPanel.Visibility = Visibility.Visible;
            }
        }

        private void SelectFile_OnClick(object sender, RoutedEventArgs e)
        {
            if (Dialogs.TryGetFileFromUserUsingOpenFileDialog(
                    "Select a taxon list file (json)",
                    string.Empty,
                    "Json files (*.json)|*.json",
                    ConstantFile.JsonFileExtension,
                    out string filePath,
                    this))
            {
                UseFile(filePath);
            }
        }

        private void UseFile(string filePath)
        {
            CamtrapDPTaxonList taxonList = CamtrapDPTaxonList.Read(filePath);
            if (taxonList.Problem != null)
            {
                Dialogs.CamtrapDPTaxonListProblemDialog(this, filePath, taxonList.Problem);
                return;
            }
            TaxonList = taxonList;
            DialogResult = true;
        }
    }
}
