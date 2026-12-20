using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using FontStyle = System.Windows.FontStyle;
using TabControl = System.Windows.Controls.TabControl;

namespace Timelapse.ControlsMetadata
{
    /// <summary>
    /// Interaction logic for MetadataUI.xaml
    /// </summary>
    public partial class MetadataUI
    {
        #region Public properties

        public string RelativePathToCurrentImage
        {
            get => relativePathToCurrentImage;
            set
            {
                if (null == relativePathToCurrentImage || relativePathToCurrentImage != value)
                {
                    relativePathToCurrentImage = value;
                    foldersOfFilesShown = null;
                    SetPanelsRelativePathToCurrentFolder(TabControl.Items, value);
                }
            }
        }
        private string relativePathToCurrentImage;

        // The files' folders last shown by ShowFoldersOfFiles when they were in more than one folder, or null
        private string foldersOfFilesShown;

        public bool IsActive
        {
            set => IsEnabled = value;
        }

        #endregion

        #region Private variables
        private static FileDatabase FileDatabase => GlobalReferences.MainWindow?.DataHandler?.FileDatabase;
        #endregion

        #region Constructor
        public MetadataUI()
        {
            InitializeComponent();
        }
        #endregion

        #region Public InitializeFolderMetadataTabs
        public void InitalizeFolderMetadataTabs()
        {
            // The new tabs show no folder yet
            foldersOfFilesShown = null;
            // clear any existing metadata tabs (except the instructions)
            ClearMetadataTabsExceptInstructions(TabControl);

            if (null == FileDatabase?.FileTable)
            {
                // No image set is open
                NoteNoMetadataTemplate.Visibility = Visibility.Collapsed;
                NoteNoImageSetOpen.Visibility = Visibility.Visible;
                return;
            }

            if (null == FileDatabase?.MetadataControlsByLevel || FileDatabase.MetadataControlsByLevel.Count == 0)
            {
                // No metadata controls defined, just abort.
                NoteNoMetadataTemplate.Visibility = Visibility.Visible;
                NoteNoImageSetOpen.Visibility = Visibility.Collapsed;
                return;
            }
            // Good to go... Hide the warning as we no longer need it
            NoteNoMetadataTemplate.Visibility = Visibility.Collapsed;
            NoteNoImageSetOpen.Visibility = Visibility.Collapsed;

            int i = 1;
            // Create a tab for each level
            foreach (MetadataInfoRow row in GlobalReferences.MainWindow.DataHandler.FileDatabase.MetadataInfo)
            {
                // Set the fonts and color for the header. Panels that are not defined in the template show their headers in gray and italicized.
                bool levelPresent = FileDatabase.MetadataTablesIsLevelPresent(i);
                
                FontStyle fontStyle = levelPresent 
                ? FontStyles.Normal
                : FontStyles.Italic;
                
                Brush fontColor = levelPresent
                    ? Brushes.Black
                    : Brushes.Gray;

                string tabHeader = CreateTemporaryAliasIfNeeded(row.Level, row.Alias);

                TabItem tabItem = new()
                {
                    Header = new TextBlock
                    {
                        Padding = new(5),
                        Text = tabHeader,
                        FontStyle = fontStyle,
                        Foreground = fontColor
                    },
                    IsTabStop = false,
                };

                TabControl.Items.Insert(i++, tabItem);

                // Add a MetadataDataEntryPanel to each tab
                MetadataDataEntryPanel folderMetadataDataEntryPanel = new(row.Level, tabItem, tabHeader);
                tabItem.Content = folderMetadataDataEntryPanel;
            }
            if (TabControl.Items.Count > 1)
            {
                // Set the initial tab to the first level tab, if one exists
                TabControl.SelectedIndex = 1;
            }
        }
        #endregion

        /// <summary>
        /// Show the folder data of the files the Image data shows (in the Overview, the checked thumbnails, or the home file if none are checked),
        /// given their relative paths. Each level's panel shows the folder they share at that level, or if they're in different folders there,
        /// says so (see MetadataDataEntryPanel.ShowFilesInDifferentFolders). With no files, the panels are left as they are.
        /// If the folders shown change, beforeFoldersChange is invoked first (e.g., so typing in a folder field is saved to its folder).
        /// </summary>
        public void ShowFoldersOfFiles(IEnumerable<string> relativePaths, Action beforeFoldersChange)
        {
            List<string> distinctPaths = [.. relativePaths.Distinct()];
            if (distinctPaths.Count == 0)
            {
                return;
            }
            if (distinctPaths.Count == 1)
            {
                if (relativePathToCurrentImage != null && relativePathToCurrentImage == distinctPaths[0])
                {
                    return;
                }
                beforeFoldersChange?.Invoke();
                RelativePathToCurrentImage = distinctPaths[0];
                return;
            }
            distinctPaths.Sort(StringComparer.Ordinal);
            string foldersOfFiles = string.Join("\n", distinctPaths);
            if (foldersOfFiles == foldersOfFilesShown)
            {
                return;
            }
            beforeFoldersChange?.Invoke();

            // Forget the single path, so setting any path afterwards (even the same one as before) shows it again
            relativePathToCurrentImage = null;
            foldersOfFilesShown = foldersOfFiles;
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel)
                {
                    string subPath = MetadataDataEntryPanel.GetSubPathByLevel(panel.Level, distinctPaths[0]);
                    if (distinctPaths.All(path => MetadataDataEntryPanel.GetSubPathByLevel(panel.Level, path) == subPath))
                    {
                        // They share this level's folder (e.g., the same site, but different cameras), so show it
                        panel.RelativePathToCurrentFolder = distinctPaths[0];
                    }
                    else
                    {
                        panel.ShowFilesInDifferentFolders();
                    }
                }
            }
        }

        // CamtrapDP needs a data package, which is the top level's metadata, so create it if it hasn't been
        public void CreateDataPackageIfNeeded()
        {
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel { Level: 1 } panel)
                {
                    panel.TryCreateMetadata();
                }
            }
        }

        // The folder (its folder data path) whose data this level's panel shows, i.e., the current image's folder at that level; null if none
        public string GetFolderOfLevel(int level)
        {
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel && panel.Level == level)
                {
                    return panel.SubPath;
                }
            }
            return null;
        }

        // Flash these fields in this level's panel (e.g., those an undo just changed)
        public void FlashFields(int level, IEnumerable<string> dataLabels)
        {
            // Read once, as it may be used for more than one panel
            List<string> labels = [.. dataLabels];
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel && panel.Level == level)
                {
                    panel.FlashFields(labels);
                }
            }
        }

        // Show the tab of this level (e.g., so the folder data an undo changed can be seen)
        public void SelectLevelTab(int level)
        {
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel && panel.Level == level)
                {
                    TabControl.SelectedItem = tabItem;
                    return;
                }
            }
        }

        // Show this level's folder data as it now is, after an undo or redo (see MetadataDataEntryPanel.RefreshAfterUndo)
        public void RefreshAfterUndo(int level)
        {
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel && panel.Level == level)
                {
                    panel.RefreshAfterUndo();
                }
            }
        }

        // Show every level's folder data as it now is (e.g., after the folder editor changed it), for the current image's folders
        public void RefreshAllPanels()
        {
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel)
                {
                    panel.RefreshAfterUndo();
                }
            }
        }

        // Show the metadata table's current value for this control in the panel at this level
        public void RefreshContent(int level, string dataLabel)
        {
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel && panel.Level == level)
                {
                    panel.RefreshContent(dataLabel);
                }
            }
        }

        public void ResetNavigationButtonsForMetadataTabs()
        {
            foreach (TabItem tabItem in TabControl.Items)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel)
                {
                    panel.NavigationButtonsShowHide();
                }
            }
        }

        #region Public SetEnableState
        // Clear any existing metadata tabs (except the instructions, which should always be the first tab)
        public void SetEnableState(bool isEnabled)
        {
            TabControl.IsEnabled = isEnabled;
        }
        #endregion

        #region Callbacks: OnSelectionChanged to set Tab Appearance
        // Bold the header of the currently selected tab
        private void MetadataTabs_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is TabControl { SelectedItem: TabItem } tabControl)
            {
                // Bold only the elected tab's header
                foreach (TabItem tb in TabControl.Items)
                {
                    if (tb.Header is TextBlock tblock)
                    {
                        tblock.FontWeight = tb == tabControl.SelectedItem
                            ? tblock.FontWeight = FontWeights.Bold
                            : tblock.FontWeight = FontWeights.Normal;
                    }
                }
            }
        }
        #endregion

        #region Private utilities: SetPanelsRelativePathToCurrentFolder, ClearMetadataTabsExceptInstructions
        // Set the relative path for all panels to the current image
        private static void SetPanelsRelativePathToCurrentFolder(ItemCollection tabControlItems, string relativePathToCurrentImage)
        {
            foreach (TabItem tabItem in tabControlItems)
            {
                if (tabItem.Content is MetadataDataEntryPanel panel)
                {
                    panel.RelativePathToCurrentFolder = relativePathToCurrentImage;
                }
            }
        }

        // Clear any existing metadata tabs (except the instructions, which should always be the first tab)
        private static void ClearMetadataTabsExceptInstructions(TabControl tabControl)
        {
            if (null == tabControl?.Items || tabControl.Items.Count == 1)
            {
                return;
            }

            for (int i = tabControl.Items.Count - 1; i > 0; i--)
            {
                tabControl.Items.RemoveAt(i);
            }
        }
        #endregion

        #region Utilities
        public static string CreateTemporaryAliasIfNeeded(int level, string alias)
        {
            return string.IsNullOrEmpty(alias)
                ? $"Level-{level}"
                : alias;
        }
        #endregion
    }
}
