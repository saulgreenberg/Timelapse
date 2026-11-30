using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.Standards;
using Timelapse.Util;
using TimelapseTemplateEditor.EditorCode;
using ConstantFile = Timelapse.Constant.File;
using File = System.IO.File;
using TextBox = System.Windows.Controls.TextBox;
// ReSharper disable UnusedMember.Global
#pragma warning disable IDE1006

namespace TimelapseTemplateEditor.Dialog
{
    /// <summary>
    /// The taxon editor: edit a taxon list (a list of taxonomic definitions), which can be imported from and saved to a json file.
    /// </summary>
    public partial class TaxonEditor
    {
        #region Properties and Variables: JsonTaxonomicList, TaxonomicList, and Fields
        // The json list will eventally contain a serialized taxonomic object
        public string JsonTaxonomicList { get; set; }

        // The main list of taxonomic fields. It is
        // - initially populated by the initial jsonTaxonomicList
        // - updated by changes to the EditList (including adding and deleting rows)
        // - used to populate the dataGrid
        // - its contents is available as a json string when done.
        // - VernacualNames is itself a list of keyvalue pairs that has to be handled separately
        public ObservableCollection<taxonomic> TaxonomicList { get; set; }

        // Fields are used to bind a field label and tooltip info in the xaml
        public Fields CommonNameField { get; set; } =
            new("Common name*",
                $"Common (vernacular) name of the taxon, in English.{Environment.NewLine}" +
                "• e.g., \"wolf\"");

        public Fields ScientificNameField { get; set; } =
            new("Scientific name*",
                $"Scientific name of the taxon.{Environment.NewLine}" +
                $"see http://rs.tdwg.org/dwc/terms/scientificName.{Environment.NewLine}" +
                "• e.g., \"Canis lupus\"");

        public Fields TaxonIDField { get; set; } =
            new("Taxon id",
                "Unique identifier of the taxon. " +
                $"Preferably a global unique identifier issued by an authoritative checklist.{Environment.NewLine}" +
                 "• e.g., \"https://www.checklistbank.org/dataset/COL2023/taxon/QLXL\"");

        public Fields TaxonRankField { get; set; } =
            new("Taxonomic rank",
                $"Taxonomic rank of the scientific name.{Environment.NewLine}" +
                $"See http://rs.tdwg.org/dwc/terms/taxonRank {Environment.NewLine}" +
                 "• e.g., \"species\"");

        public Fields KingdomField { get; set; } =
            new("Kingdom",
                $"Kingdom in which the taxon is classified.{Environment.NewLine}" +
                $"See http://rs.tdwg.org/dwc/terms/kingdom {Environment.NewLine}" +
                "• e.g., \"Animalia\"");

        public Fields PhylumField { get; set; } =
            new("Phylum",
                $"Phylum or division in which the taxon is classified.{Environment.NewLine}" +
                $"See http://rs.tdwg.org/dwc/terms/phylum {Environment.NewLine}" +
                "• e.g., \"Chordata\"");

        public Fields ClassField { get; set; } =
            new("Class",
                $"Class in which the taxon is classified.{Environment.NewLine}" +
                $"See http://rs.tdwg.org/dwc/terms/class {Environment.NewLine}" +
                "• e.g., \"Mammalia\"");

        public Fields OrderField { get; set; } =
            new("Order",
                $"Order in which the taxon is classified.{Environment.NewLine}" +
                $"See http://rs.tdwg.org/dwc/terms/order {Environment.NewLine}" +
                "• e.g., \"Carnivora\"");

        public Fields FamilyField { get; set; } =
            new("Family",
                $"Family in which the taxon is classified.{Environment.NewLine}" +
                $"See http://rs.tdwg.org/dwc/terms/family {Environment.NewLine}" +
                "• e.g., \"Canidae\"");

        public Fields GenusField { get; set; } =
            new("Genus",
                $"Genus in which the taxon is classified.{Environment.NewLine}" +
                $"See http://rs.tdwg.org/dwc/terms/genus {Environment.NewLine}" +
                "• e.g., \"Canis\"");
        #endregion

        #region Private variables
        // Common names are stored as vernacular names under this ISO 639-3 language code
        private const string CommonNameLanguageCode = "eng";
        private const string JsonFileFilter = "Json files (*.json)|*.json";
        private DataGridColumn sortColumn;
        private ListSortDirection sortDirection = ListSortDirection.Ascending;
        private bool DontUpdate;
        private bool SetFocus = true;
        private int dataGridSelectedRow = -1;

        // The list's contents when it was opened or last saved, for detecting unsaved changes
        private string savedContents;

        // The file last saved to since Timelapse started, which is what the next save initially suggests
        private const string DefaultFileName = "taxon_list.json";
        private static string lastSavedFilePath;
        #endregion 

        #region Constructor / Loaded
        public TaxonEditor(Window owner, string jsonTaxonomicList) : base(owner)
        {
            InitializeComponent();
            DataContext = this;
            JsonTaxonomicList = jsonTaxonomicList;
        }

        private void TaxonEditor_OnLoaded(object sender, RoutedEventArgs e)
        {
            InitializeGbifLookups(BusyCancelIndicator);
            // The owner was only needed to position this window over the template editor (done in the base class's Loaded).
            // Without it, this is an independent window, e.g., the template editor can be brought in front of it.
            Owner = null;
            DataContext = this;
            if (string.IsNullOrWhiteSpace(JsonTaxonomicList))
            {
                // Make sure its a valid json array
                JsonTaxonomicList = "[]";
            }

            try
            {
                TaxonomicList = new(JsonConvert.DeserializeObject<List<taxonomic>>(JsonTaxonomicList));
            }
            catch (Exception)
            {
                // Maybe show an error dialog?
                Dispatcher.BeginInvoke(Close);
                return;
            }
            savedContents = ListContents();
            sortColumn = dataGrid.Columns[0];
            SortTaxonomicList();
            DataGrid_Refresh();
            if (dataGrid.Items.Count == 0)
            {
                NewRow_OnClick(null, null);
            }
            if (dataGrid.Items.Count > 0)
            {
                dataGrid.SelectedIndex = 0;
                dataGridSelectedRow = dataGrid.SelectedIndex;
            }
            // The rows have to be shown before their height is known
            Dispatcher.BeginInvoke(SetMinimumListHeight, DispatcherPriority.ContextIdle);
        }

        // The list is always tall enough to show at least this many rows, and the window can't be made too short for that
        private const int MinimumVisibleRows = 4;

        private void SetMinimumListHeight()
        {
            DataGridRow firstRow = dataGrid.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow;
            double rowHeight = firstRow?.ActualHeight > 0 ? firstRow.ActualHeight : Math.Ceiling(dataGrid.FontSize * dataGrid.FontFamily.LineSpacing) + 4;
            double headerHeight = FindVisualChild<System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter>(dataGrid)?.ActualHeight ?? rowHeight;
            // Room for the horizontal scroll bar, which appears when the columns are wider than the list
            dataGrid.MinHeight = headerHeight + MinimumVisibleRows * rowHeight + SystemParameters.HorizontalScrollBarHeight
                                 + dataGrid.BorderThickness.Top + dataGrid.BorderThickness.Bottom + 2;

            // Everything else in the window keeps its height, so the window's minimum is what it would be with the list at its minimum
            MinHeight = ActualHeight - dataGrid.ActualHeight + dataGrid.MinHeight;
        }

        private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T found)
                {
                    return found;
                }
                T descendant = FindVisualChild<T>(child);
                if (descendant != null)
                {
                    return descendant;
                }
            }
            return null;
        }

        // Bring the definition's row into view, once the list has been laid out after any change to it
        private void ScrollIntoView(taxonomic item)
        {
            dataGrid.UpdateLayout();
            dataGrid.ScrollIntoView(item);
        }
        #endregion

        #region Callbacks and helpers: DataGrid
        // Refresh the data grid to show the current itmes in the sources list
        private void DataGrid_Refresh()
        {
            DontUpdate = true;
            dataGrid.ItemsSource = null;
            dataGrid.ItemsSource = TaxonomicList;
            if (sortColumn != null)
            {
                // Setting the ItemsSource clears the column header's sort arrow
                sortColumn.SortDirection = sortDirection;
            }
            DontUpdate = false;
            dataGrid.SelectedIndex = dataGridSelectedRow < dataGrid.Items.Count ? dataGridSelectedRow : -1;
            EditGrid.IsEnabled = dataGrid.Items.Count > 0;
            UpdateBottomButtons();
        }

        // Sort by the clicked column, or reverse the order if it is already the sorted column.
        // This sorts the list itself rather than the grid's view of it, as the code relies on the grid's rows matching the list's order.
        private void DataGrid_OnSorting(object sender, DataGridSortingEventArgs e)
        {
            e.Handled = true;
            sortDirection = e.Column == sortColumn && sortDirection == ListSortDirection.Ascending
                ? ListSortDirection.Descending
                : ListSortDirection.Ascending;
            if (sortColumn != null)
            {
                sortColumn.SortDirection = null;
            }
            sortColumn = e.Column;

            taxonomic selectedItem = dataGrid.SelectedIndex >= 0 && dataGrid.SelectedIndex < TaxonomicList.Count ? TaxonomicList[dataGrid.SelectedIndex] : null;
            SortTaxonomicList();
            dataGridSelectedRow = TaxonomicList.IndexOf(selectedItem);
            SetFocus = false;
            DataGrid_Refresh();
            SetFocus = true;
        }

        // Sort the list by the sort column
        private void SortTaxonomicList()
        {
            TaxonomicList = new(Sorted(TaxonomicList, sortDirection));
        }

        // The definitions sorted by the column whose header shows the sort direction, or by common name if none does.
        // Empty values are always last.
        private IEnumerable<taxonomic> Sorted(IEnumerable<taxonomic> definitions, ListSortDirection direction)
        {
            IOrderedEnumerable<taxonomic> emptyValuesLast = definitions.OrderBy(item => string.IsNullOrWhiteSpace(SortValue(item)) ? 1 : 0);
            return direction == ListSortDirection.Ascending
                ? emptyValuesLast.ThenBy(SortValue, StringComparer.CurrentCultureIgnoreCase)
                : emptyValuesLast.ThenByDescending(SortValue, StringComparer.CurrentCultureIgnoreCase);
        }

        private string SortValue(taxonomic item)
        {
            return sortColumn?.SortMemberPath switch
            {
                nameof(taxonomic.scientificName) => item.scientificName,
                nameof(taxonomic.taxonID) => item.taxonID,
                nameof(taxonomic.taxonRank) => item.taxonRank,
                nameof(taxonomic.kingdom) => item.kingdom,
                nameof(taxonomic.phylum) => item.phylum,
                nameof(taxonomic.class_) => item.class_,
                nameof(taxonomic.order) => item.order,
                nameof(taxonomic.family) => item.family,
                nameof(taxonomic.genus) => item.genus,
                "Species" => TaxonNameConverter.SpeciesName(item),
                _ => GetCommonName(item)
            };
        }

        // Show these definitions in place of the current list, in the current sort order
        private void ReplaceTaxonomicList(List<taxonomic> definitions)
        {
            TaxonomicList = new(definitions);
            UpdateQualifiers();
            SortTaxonomicList();
            dataGridSelectedRow = TaxonomicList.Count > 0 ? 0 : -1;
            DataGrid_Refresh();
            if (TaxonomicList.Count == 0)
            {
                NewRow_OnClick(null, null);
            }
        }

        // When a data grid row is selected, populate the data fields with that row's contents
        // The enable state of the Delete button should also reflect whether there is a row to delete
        private void DataGrid_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DontUpdate)
            {
                return;
            }
            dataGridSelectedRow = dataGrid.SelectedIndex;
            RememberSelectedDefinition(dataGrid.SelectedIndex >= 0 && dataGrid.SelectedIndex < TaxonomicList.Count ? TaxonomicList[dataGrid.SelectedIndex] : null);
            EditGrid.IsEnabled = dataGrid.Items.Count > 0;
            DontUpdate = true;
            if (dataGrid.SelectedIndex >= 0 && dataGrid.SelectedIndex < TaxonomicList.Count)
            {
                DeleteRow.IsEnabled = true;
                taxonomic taxonomic = TaxonomicList[dataGrid.SelectedIndex];
                DataFieldCommonName.Text = GetCommonName(taxonomic);
                DataFieldScientificName.Text = taxonomic.scientificName;
                DataFieldTaxonID.Text = taxonomic.taxonID;
                DataFieldTaxonRank.Text = taxonomic.taxonRank;
                DataFieldKingdom.Text = taxonomic.kingdom;
                DataFieldPhylum.Text = taxonomic.phylum;
                DataFieldClass.Text = taxonomic.class_;
                DataFieldOrder.Text = taxonomic.order;
                DataFieldFamily.Text = taxonomic.family;
                DataFieldGenus.Text = taxonomic.genus;
            }
            else
            {
                DeleteRow.IsEnabled = false;
                DataFieldCommonName.Text = string.Empty;
                DataFieldScientificName.Text = string.Empty;
                DataFieldTaxonID.Text = string.Empty;
                DataFieldTaxonRank.Text = string.Empty;
                DataFieldKingdom.Text = string.Empty;
                DataFieldPhylum.Text = string.Empty;
                DataFieldClass.Text = string.Empty;
                DataFieldOrder.Text = string.Empty;
                DataFieldFamily.Text = string.Empty;
                DataFieldGenus.Text = string.Empty;
            }
            DontUpdate = false;
            if (SetFocus)
            {
                DataFieldCommonName.Focus();
            }
        }
        #endregion

        #region Callbacks: Buttons 
        private void NewRow_OnClick(object sender, RoutedEventArgs e)
        {
            TaxonomicList.Add(new());
            dataGrid.SelectedIndex = dataGrid.Items.Count - 1;
            dataGridSelectedRow = dataGrid.SelectedIndex;
            EditGrid.IsEnabled = dataGrid.Items.Count > 0;
            UpdateBottomButtons();
            ScrollIntoView(TaxonomicList[^1]);
            DataFieldCommonName.Focus();
        }

        // Select a blank definition, adding one if there isn't one already, and return it.
        // After a lookup, this keeps the next name the user types from going into the definition just looked up.
        private taxonomic SelectBlankDefinition()
        {
            int blankIndex = TaxonomicList.ToList().FindIndex(definition => false == RecognitionFileTaxonomy.HasContent(definition));
            if (blankIndex < 0)
            {
                NewRow_OnClick(null, null);
                return TaxonomicList[^1];
            }
            dataGrid.SelectedIndex = blankIndex;
            dataGridSelectedRow = blankIndex;
            ScrollIntoView(TaxonomicList[blankIndex]);
            DataFieldCommonName.Focus();
            return TaxonomicList[blankIndex];
        }

        private void DeleteRow_OnClick(object sender, RoutedEventArgs e)
        {
            if (dataGrid.SelectedIndex >= 0 && dataGrid.SelectedIndex < TaxonomicList.Count)
            {
                DontUpdate = true;
                TaxonomicList.RemoveAt(dataGrid.SelectedIndex);
                DontUpdate = false;
                // When a row is deleted, select the last row if there is one.
                dataGrid.SelectedIndex = dataGrid.Items.Count > 0 ? dataGrid.Items.Count - 1 : -1;
                EditGrid.IsEnabled = dataGrid.Items.Count > 0;
                if (dataGrid.SelectedIndex == -1)
                {
                    // This will clear the edit fields if nothing is selected
                    SetFocus = false;
                    DataGrid_OnSelectionChanged(null, null);
                    SetFocus = true;
                }
                UpdateBottomButtons();
            }
        }

        // Add to or replace the current list with the taxonomic information in a file chosen by the user
        private void ImportFromFile_OnClick(object sender, RoutedEventArgs e)
        {
            ImportFromFileWizard wizard = new(this, [.. TaxonomicList.Where(RecognitionFileTaxonomy.HasContent)], true == AppendQualifiers.IsChecked);
            if (true == wizard.ShowDialog())
            {
                ReplaceTaxonomicList(wizard.ResultingList());
            }
        }

        // Save the current list to a json file chosen or created by the user.
        private void SaveToFile_OnClick(object sender, RoutedEventArgs e)
        {
            if (false == Dialogs.TryGetFileFromUserUsingSaveFileDialog(
                    "Save the taxon list to a json file",
                    lastSavedFilePath ?? Path.Combine(DefaultSaveFolder(), DefaultFileName),
                    JsonFileFilter,
                    ConstantFile.JsonFileExtension,
                    out string filePath,
                    this))
            {
                return;
            }

            try
            {
                // WriteAllText writes UTF-8 without a BOM
                File.WriteAllText(filePath, SerializeTaxonomicList(Formatting.Indented));
                lastSavedFilePath = filePath;
                savedContents = ListContents();
                UpdateBottomButtons();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Dialogs.EditorTaxonListCouldNotSaveDialog(this, filePath, ex.Message);
            }
        }

        // Until the user saves a file in this session, saves start in the open template's folder, or in Documents if no template is open
        private static string DefaultSaveFolder()
        {
            string templateFolder = Path.GetDirectoryName(Globals.TemplateDatabase?.FilePath ?? string.Empty);
            return false == string.IsNullOrEmpty(templateFolder) && Directory.Exists(templateFolder)
                ? templateFolder
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        // There is something to save if the list has definitions, or if all of them were removed since it was last saved.
        // The exit button's label says what exiting means for the user's changes.
        private void UpdateBottomButtons()
        {
            UpdateNewRowButton();
            SaveToFile.IsEnabled = HasUnsavedChanges() || TaxonomicListForSaving().Count > 0;
            ExitButton.Content = HasChangesToLose()
                ? "Exit without saving changes"
                : TaxonomicListForSaving().Count > 0
                    ? "Exit (all changes saved)"
                    : "Exit";
        }

        // A new definition is only needed if there isn't an empty one already, which the user can select and fill in instead
        private void UpdateNewRowButton()
        {
            bool hasEmptyDefinition = TaxonomicList?.Any(definition => false == RecognitionFileTaxonomy.HasContent(definition)) == true;
            NewRow.IsEnabled = false == hasEmptyDefinition;
            NewRow.ToolTip = hasEmptyDefinition
                ? "The list already has an empty definition, which you can select and fill in."
                : "Add an empty definition to the list, which you can then fill in.";
        }

        private bool HasUnsavedChanges()
        {
            return savedContents != null && savedContents != ListContents();
        }

        // An empty list has nothing worth warning about, even if it was emptied since it was last saved
        private bool HasChangesToLose()
        {
            return HasUnsavedChanges() && TaxonomicListForSaving().Count > 0;
        }

        // Warn about changes that would be lost however the user exits, unless the window can't close at the moment anyway
        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (false == e.Cancel && HasChangesToLose() && true != Dialogs.EditorTaxonListUnsavedChangesDialog(this))
            {
                e.Cancel = true;
            }
        }

        // Fill in the selected definition's fields from GBIF, using its scientific name
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifLookup_OnClick(object sender, RoutedEventArgs e)
        {
            string scientificName = GbifTaxonLookup.WithoutQualifier(DataFieldScientificName.Text.Trim());
            await FillFieldsFromGbifAsync(scientificName, nameof(taxonomic.scientificName), "scientific name",
                token => GbifTaxonLookup.LookupAsync(scientificName, token),
                match => match.CommonName);
        }

        // Fill in the selected definition's fields from GBIF, using its common name, which is kept as entered
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifCommonNameLookup_OnClick(object sender, RoutedEventArgs e)
        {
            string commonName = DataFieldCommonName.Text.Trim();
            await FillFieldsFromGbifAsync(commonName, nameof(taxonomic.vernacularNames), "common name",
                token => GbifTaxonLookup.LookupByCommonNameAsync(commonName, token),
                _ => commonName);
        }

        // Fill in the selected definition's fields from GBIF, using its genus
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifGenusLookup_OnClick(object sender, RoutedEventArgs e)
        {
            await FillFieldsFromGbifAtRankAsync(DataFieldGenus.Text.Trim(), GbifTaxonLookup.GenusRank, nameof(taxonomic.genus));
        }

        // Fill in the selected definition's fields from GBIF, using its family
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifFamilyLookup_OnClick(object sender, RoutedEventArgs e)
        {
            await FillFieldsFromGbifAtRankAsync(DataFieldFamily.Text.Trim(), GbifTaxonLookup.FamilyRank, nameof(taxonomic.family));
        }

        // Fill in the selected definition's fields from GBIF, using its kingdom
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifKingdomLookup_OnClick(object sender, RoutedEventArgs e)
        {
            await FillFieldsFromGbifAtRankAsync(DataFieldKingdom.Text.Trim(), GbifTaxonLookup.KingdomRank, nameof(taxonomic.kingdom));
        }

        // Fill in the selected definition's fields from GBIF, using its phylum
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifPhylumLookup_OnClick(object sender, RoutedEventArgs e)
        {
            await FillFieldsFromGbifAtRankAsync(DataFieldPhylum.Text.Trim(), GbifTaxonLookup.PhylumRank, nameof(taxonomic.phylum));
        }

        // Fill in the selected definition's fields from GBIF, using its class
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifClassLookup_OnClick(object sender, RoutedEventArgs e)
        {
            await FillFieldsFromGbifAtRankAsync(DataFieldClass.Text.Trim(), GbifTaxonLookup.ClassRank, nameof(taxonomic.class_));
        }

        // Fill in the selected definition's fields from GBIF, using its order
        // ReSharper disable once AsyncVoidEventHandlerMethod
        private async void GbifOrderLookup_OnClick(object sender, RoutedEventArgs e)
        {
            await FillFieldsFromGbifAtRankAsync(DataFieldOrder.Text.Trim(), GbifTaxonLookup.OrderRank, nameof(taxonomic.order));
        }

        // GBIF may not list a common name, in which case use the taxon's name
        private Task FillFieldsFromGbifAtRankAsync(string name, string rank, string lookupField)
        {
            return FillFieldsFromGbifAsync(name, lookupField, rank.ToLowerInvariant(),
                token => GbifTaxonLookup.LookupAtRankAsync(name, rank, token),
                match => match.CommonName ?? QualifiedIfRequested(match.ScientificName, match.TaxonRank));
        }

        // Put GBIF's match in the selected definition or, if the user chooses that when it has other information, in a new definition.
        // The user is asked before the lookup, so a new definition is only created if there is a match to put in it.
        private async Task FillFieldsFromGbifAsync(string name, string lookupField, string fieldLabel,
            Func<CancellationToken, Task<GbifLookupResult>> lookup, Func<GbifSpeciesMatch, string> commonNameOfMatch)
        {
            if (dataGrid.SelectedIndex < 0 || dataGrid.SelectedIndex >= TaxonomicList.Count)
            {
                return;
            }
            taxonomic item = TaxonomicList[dataGrid.SelectedIndex];
            GbifMatchDestinationEnum destination = GbifMatchDestination(item, lookupField, fieldLabel, name);
            if (destination == GbifMatchDestinationEnum.Cancel)
            {
                return;
            }

            GbifSpeciesMatch match = await ResolveGbifMatchAsync(name, lookup);
            if (match == null)
            {
                return;
            }

            if (destination == GbifMatchDestinationEnum.NewDefinition)
            {
                // What was typed to look up is for the new definition, not this one
                RestoreOriginalValue(item, lookupField);
                item = SelectBlankDefinition();
            }
            ReplaceFieldsWithGbifMatch(item, match, commonNameOfMatch(match));
            RememberDefinitionAsItIsNow(item);
            SelectBlankDefinition();
            // The definition just looked up is shown rather than the blank one, if they can't both be in view
            ScrollIntoView(item);
        }

        // The definition is now for the matched taxon, so nothing from the previous contents is kept.
        // Fields GBIF doesn't return for this taxon end up empty, e.g., a family has no genus.
        private void ReplaceFieldsWithGbifMatch(taxonomic item, GbifSpeciesMatch match, string commonName)
        {
            item.scientificName = QualifiedIfRequested(match.ScientificName, match.TaxonRank);
            item.taxonID = match.TaxonID;
            item.taxonRank = match.TaxonRank;
            item.kingdom = match.Kingdom;
            item.phylum = match.Phylum;
            item.class_ = match.Class;
            item.order = match.Order;
            item.family = match.Family;
            item.genus = match.Genus;
            item.vernacularNames = null;
            SetCommonName(item, commonName);

            SetFocus = false;
            DataGrid_Refresh();
            SetFocus = true;
        }

        private string QualifiedIfRequested(string name, string rank)
        {
            return true == AppendQualifiers.IsChecked ? GbifTaxonLookup.QualifiedName(name, rank) : name;
        }

        // Add or remove the qualifier in every scientific name, as the checkbox and each definition's rank require.
        // Returns whether any name changed.
        private bool UpdateQualifiers()
        {
            bool isChanged = false;
            foreach (taxonomic item in TaxonomicList.Where(item => false == string.IsNullOrWhiteSpace(item.scientificName)))
            {
                string name = QualifiedIfRequested(GbifTaxonLookup.WithoutQualifier(item.scientificName.Trim()), item.taxonRank?.Trim().ToLowerInvariant());
                if (name != item.scientificName)
                {
                    item.scientificName = name;
                    isChanged = true;
                }
            }
            return isChanged;
        }

        private void AppendQualifiers_OnClick(object sender, RoutedEventArgs e)
        {
            UpdateQualifiers();
            SetFocus = false;
            DataGrid_Refresh();
            SetFocus = true;
        }

        // The name is only finished once the user leaves the field, as a qualifier can't be added while they are typing.
        // Refreshing the grid has to wait, as this may be in the middle of a click on one of the grid's rows.
        private void DataFieldScientificName_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (UpdateQualifiers())
            {
                Dispatcher.BeginInvoke(() =>
                {
                    SetFocus = false;
                    DataGrid_Refresh();
                    SetFocus = true;
                });
            }
        }

        // If there are changes to lose, closing the window shows the warning, which lets the user change their mind
        private void Exit_OnClick(object sender, RoutedEventArgs e)
        {
            if (false == HasChangesToLose())
            {
                JsonTaxonomicList = SerializeTaxonomicList(Formatting.None);
            }
            Close();
        }
        #endregion

        #region Callbacks: DataField edits
        // When a data field is edited, update the taxonomic list to reflect that change
        // and refresh the datagrid to reflect those changes
        private void DataField_OnTextChanged(object sender, TextChangedEventArgs e)
        {
            GbifCommonNameLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldCommonName.Text);
            GbifLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldScientificName.Text);
            GbifGenusLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldGenus.Text);
            GbifFamilyLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldFamily.Text);
            GbifKingdomLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldKingdom.Text);
            GbifPhylumLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldPhylum.Text);
            GbifClassLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldClass.Text);
            GbifOrderLookup.IsEnabled = false == string.IsNullOrWhiteSpace(DataFieldOrder.Text);
            if (DontUpdate)
            {
                return;
            }
            if (sender is TextBox tb && dataGridSelectedRow >= 0 && dataGrid.SelectedIndex < TaxonomicList.Count)
            {
                switch (tb.Name)
                {
                    case "DataFieldCommonName":
                        SetCommonName(TaxonomicList[dataGrid.SelectedIndex], tb.Text);
                        break;
                    case "DataFieldScientificName":
                        TaxonomicList[dataGrid.SelectedIndex].scientificName = tb.Text;
                        break;
                    case "DataFieldTaxonID":
                        TaxonomicList[dataGrid.SelectedIndex].taxonID = tb.Text;
                        break;
                    case "DataFieldKingdom":
                        TaxonomicList[dataGrid.SelectedIndex].kingdom = tb.Text;
                        break;
                    case "DataFieldPhylum":
                        TaxonomicList[dataGrid.SelectedIndex].phylum = tb.Text;
                        break; 
                    case "DataFieldClass":
                        TaxonomicList[dataGrid.SelectedIndex].class_ = tb.Text;
                        break; 
                    case "DataFieldOrder":
                        TaxonomicList[dataGrid.SelectedIndex].order = tb.Text;
                        break; 
                    case "DataFieldFamily":
                        TaxonomicList[dataGrid.SelectedIndex].family = tb.Text;
                        break; 
                    case "DataFieldGenus":
                        TaxonomicList[dataGrid.SelectedIndex].genus = tb.Text;
                        break;
                }
            }
            SetFocus = false;
            DataGrid_Refresh();
            SetFocus = true;
        }

        // Rank updates are via combobox changes
        private void DataFieldTaxonRank_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DontUpdate)
            {
                return;
            }
            if (sender is ComboBox cb && dataGrid.SelectedIndex >= 0 && dataGrid.SelectedIndex < TaxonomicList.Count && cb.SelectedValue != null)
            {
                TaxonomicList[dataGrid.SelectedIndex].taxonRank = (string)((ComboBoxItem)cb.SelectedValue).Content;
                UpdateQualifiers();
            }
            DataGrid_Refresh();
        }
        #endregion

        #region Json Serializer
        // The list's sort column only says which field to sort on, as a saved list is always A to Z.
        // It is sorted here, as definitions added or edited since the list was last sorted stay where they are in it.
        private string SerializeTaxonomicList(Formatting formatting)
        {
            return JsonConvert.SerializeObject(Sorted(TaxonomicListForSaving(), ListSortDirection.Ascending).ToList(), NewSerializerSettings(formatting));
        }

        // The definitions regardless of their order, as sorting the list isn't a change to its contents
        private string ListContents()
        {
            JsonSerializerSettings settings = NewSerializerSettings(Formatting.None);
            return string.Join(Environment.NewLine, TaxonomicListForSaving()
                .Select(definition => JsonConvert.SerializeObject(definition, settings))
                .OrderBy(definition => definition, StringComparer.Ordinal));
        }

        private List<taxonomic> TaxonomicListForSaving()
        {
            // Empty strings and empty vernacular lists are set to null (to make for a cleaner json)
            // If a taxonomic object is all empty, skip it
            List<taxonomic> taxonomicListForSaving = [];
            foreach (taxonomic item in TaxonomicList)
            {
                taxonomic newTaxonomic = new()
                {
                    scientificName = NullIfWhiteSpace(item.scientificName),
                    taxonID = NullIfWhiteSpace(item.taxonID),
                    taxonRank = NullIfWhiteSpace(item.taxonRank),
                    kingdom = NullIfWhiteSpace(item.kingdom),
                    phylum = NullIfWhiteSpace(item.phylum),
                    class_ = NullIfWhiteSpace(item.class_),
                    order = NullIfWhiteSpace(item.order),
                    family = NullIfWhiteSpace(item.family),
                    genus = NullIfWhiteSpace(item.genus),
                    vernacularNames = item.vernacularNames?.Count > 0 ? item.vernacularNames : null
                };
                if (newTaxonomic.scientificName != null || newTaxonomic.taxonID != null || newTaxonomic.taxonRank != null
                    || newTaxonomic.kingdom != null || newTaxonomic.phylum != null || newTaxonomic.class_ != null
                    || newTaxonomic.order != null || newTaxonomic.family != null || newTaxonomic.genus != null
                    || newTaxonomic.vernacularNames != null)
                {
                    taxonomicListForSaving.Add(newTaxonomic);
                }
            }
            return taxonomicListForSaving;
        }

        private static JsonSerializerSettings NewSerializerSettings(Formatting formatting)
        {
            JsonSerializerSettings settings = new()
            {
                NullValueHandling = NullValueHandling.Ignore,
                Formatting = formatting
            };
            settings.Converters.Add(new JsonConverters.WhiteSpaceToNullConverter());
            return settings;
        }

        private static string NullIfWhiteSpace(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        #endregion

        #region Class: Fields 
        //The EditFields
        public class Fields(string label, string tooltip)
        {
            public string Label { get; set; } = label;
            public string Tooltip { get; set; } = tooltip;
        }

        #region Common name helpers
        private static string GetCommonName(taxonomic item)
        {
            return item.vernacularNames != null && item.vernacularNames.TryGetValue(CommonNameLanguageCode, out string commonName)
                ? commonName
                : string.Empty;
        }

        // Only the common name is changed. Any names in other languages (e.g., from an imported file) are retained.
        private static void SetCommonName(taxonomic item, string commonName)
        {
            if (string.IsNullOrWhiteSpace(commonName))
            {
                item.vernacularNames?.Remove(CommonNameLanguageCode);
                return;
            }
            item.vernacularNames ??= [];
            item.vernacularNames[CommonNameLanguageCode] = commonName;
        }
        #endregion
    }
    #endregion
}