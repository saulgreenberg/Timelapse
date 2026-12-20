using System;
using System.Windows;
using System.Windows.Controls;
using Timelapse.Constant;
using Timelapse.DataStructures;
using Timelapse.Enums;
using Timelapse.Images;
using Timelapse.State;
using Timelapse.Util;
using MarkableCanvas = Timelapse.Images.MarkableCanvas;

namespace Timelapse.Dialog
{
    public partial class AdvancedTimelapseOptions
    {
        #region Private Variables
        private readonly MarkableCanvas markableCanvas;
        private readonly TimelapseState timelapseState;
        #endregion

        #region Constructor and Loaded
        public AdvancedTimelapseOptions(TimelapseState timelapseState, MarkableCanvas markableCanvas, Window owner)
        {
            InitializeComponent();
            // Set up static reference resolver for FormattedMessageContent
            FormattedDialogHelper.SetupStaticReferenceResolver(Message);
            Owner = owner;
            Message.BuildContentFromProperties();

            // Check the arguments for null 
            ThrowIf.IsNullArgument(timelapseState, nameof(timelapseState));
            ThrowIf.IsNullArgument(markableCanvas, nameof(markableCanvas));

            this.markableCanvas = markableCanvas;
            this.timelapseState = timelapseState;

            // Metadata Populate On Load
            CheckBoxEnablePopulateMetadataOnLoad.IsChecked = this.timelapseState.ImageMetadataAskOnLoad;

            // Tab Order - set to current state.
            CheckBoxTabOrderDateTime.IsChecked = this.timelapseState.TabOrderIncludeDateTime;
            CheckBoxTabOrderDeleteFlag.IsChecked = this.timelapseState.TabOrderIncludeDeleteFlag;

            // Deletion Management
            RadioButtonDeletionManagement_Set(this.timelapseState.DeleteFolderManagement);

            // CSV Include Folder column option
            switch (this.timelapseState.CSVDateTimeOptions)
            {
                // CSV DateTime options
                case CSVDateTimeOptionsEnum.DateAndTimeColumns:
                    RadioButtonCSVDateAndTimeColumns.IsChecked = true;
                    break;
                case CSVDateTimeOptionsEnum.DateTimeColumnWithTSeparator:
                    RadioButtonCSVLocalDateTimeColumn.IsChecked = true;
                    break;
                case CSVDateTimeOptionsEnum.DateTimeWithoutTSeparatorColumn:
                    RadioButtonCSVLocalDateTimeColumnWithoutT.IsChecked = true;
                    break;
            }

            CheckBoxCSVInsertSpaceBeforeDates.IsChecked = this.timelapseState.CSVInsertSpaceBeforeDates;
            CheckBoxCSVIncludeFolderColumn.IsChecked = this.timelapseState.CSVIncludeFolderColumn;
            CheckBoxSaveCSVAsAscii.IsChecked = this.timelapseState.CSVUseASCIIEncoding;

            // The EpisodeMaxRangeToSearch Threshold values 
            SliderSetEpisodeMaxRange.Value = this.timelapseState.EpisodeMaxRangeToSearch;
            SetSliderSetEpisodeMaxRangeFeedack(this.timelapseState.EpisodeMaxRangeToSearch);
            SliderSetEpisodeMaxRange.Maximum = EpisodeDefaults.MaximumRangeToSearch;
            SliderSetEpisodeMaxRange.Minimum = 50;

            // The Max Zoom Value
            MaxZoom.Value = this.markableCanvas.ZoomMaximum;
            MaxZoom.ToolTip = this.markableCanvas.ZoomMaximum;
            MaxZoom.Maximum = Constant.MarkableCanvas.ImageZoomMaximumRangeAllowed;
            MaxZoom.Minimum = 2;

            // Image Differencing Thresholds
            DifferenceThreshold.Value = this.timelapseState.DifferenceThreshold;
            DifferenceThreshold.ToolTip = this.timelapseState.DifferenceThreshold;
            DifferenceThreshold.Maximum = ImageValues.DifferenceThresholdMax;
            DifferenceThreshold.Minimum = ImageValues.DifferenceThresholdMin;

            // Limit image resolution
            foreach (int size in ImageResolutionLimit.LargerThanChoices)
            {
                ComboBoxLimitImageResolutionLargerThan.Items.Add(new ComboBoxItem { Content = LimitImageResolutionLargerThanLabel(size), Tag = size });
            }
            foreach (int reduction in ImageResolutionLimit.ReductionChoices)
            {
                ComboBoxLimitImageResolutionReduction.Items.Add(new ComboBoxItem { Content = LimitImageResolutionReductionLabel(reduction), Tag = reduction });
            }
            LimitImageResolutionShowSettings();
            // Once closed, show the current image read the new way, if the setting changed
            Closed += (_, _) =>
            {
                if (isLimitImageResolutionChanged)
                {
                    GlobalReferences.MainWindow?.FullResolutionSettingChanged();
                }
            };
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Dialogs.TryPositionAndFitDialogIntoWindow(this);
        }
        #endregion

        #region Callbacks - Populate Metadata on Load
        private void ResetPopulateMetadataDefaults_Click(object sender, RoutedEventArgs e)
        {
            CheckBoxEnablePopulateMetadataOnLoad.IsChecked = false;
            timelapseState.ImageMetadataAskOnLoad = false;
        }
        private void CheckBoxEnablePopulateMetadataOnLoad_Click(object sender, RoutedEventArgs e)
        {
            timelapseState.ImageMetadataAskOnLoad = CheckBoxEnablePopulateMetadataOnLoad.IsChecked == true;
        }
        #endregion

        #region Callbacks + Helper: Delete Folder Management
        // Check the appropriate radio button to match the state
        // Set the state to match the radio button selection
        private void DeletedFileManagement_Click(object sender, RoutedEventArgs e)
        {
            RadioButton rb = (RadioButton)sender;
            switch (rb.Name)
            {
                case "RadioButtonManualDelete":
                    timelapseState.DeleteFolderManagement = DeleteFolderManagementEnum.ManualDelete;
                    break;
                case "RadioButtonAskToDelete":
                    timelapseState.DeleteFolderManagement = DeleteFolderManagementEnum.AskToDeleteOnExit;
                    break;
                case "RadioButtonAutoDeleteOnExit":
                    timelapseState.DeleteFolderManagement = DeleteFolderManagementEnum.AutoDeleteOnExit;
                    break;
                case "RadioButtonImmediatelyDelete":
                    timelapseState.DeleteFolderManagement = DeleteFolderManagementEnum.ImmediatelyDelete;
                    break;
            }
        }

        // Reset to the Default, i.e. manual deletion
        private void ResetDeletedFileManagement_Click(object sender, RoutedEventArgs e)
        {
            RadioButtonManualDelete.IsChecked = true;
            timelapseState.DeleteFolderManagement = DeleteFolderManagementEnum.ManualDelete;
        }

        private void RadioButtonDeletionManagement_Set(DeleteFolderManagementEnum deleteFolderManagement)
        {
            switch (deleteFolderManagement)
            {
                case DeleteFolderManagementEnum.ManualDelete:
                    RadioButtonManualDelete.IsChecked = true;
                    break;
                case DeleteFolderManagementEnum.AskToDeleteOnExit:
                    RadioButtonAskToDelete.IsChecked = true;
                    break;
                case DeleteFolderManagementEnum.AutoDeleteOnExit:
                    RadioButtonAutoDeleteOnExit.IsChecked = true;
                    break;
                case DeleteFolderManagementEnum.ImmediatelyDelete:
                    RadioButtonImmediatelyDelete.IsChecked = true;
                    break;
            }
        }
        #endregion

        #region Callback - Reset CSV File Defaults
        private void ResetCSVDefaults_Click(object sender, RoutedEventArgs e)
        {
            RadioButtonCSVLocalDateTimeColumnWithoutT.IsChecked = true;
            CheckBoxCSVInsertSpaceBeforeDates.IsChecked = true;
            CheckBoxCSVIncludeFolderColumn.IsChecked = true;
            CheckBoxSaveCSVAsAscii.IsChecked = false;
            SetCSVOptions();
        }

        private void RadioButtonCSVOptions_Click(object sender, RoutedEventArgs e)
        {
            SetCSVOptions();
        }

        private void CheckBoxCSVInsertSpaceBeforeDate_Click(object sender, RoutedEventArgs e)
        {
            SetCSVOptions();
        }

        private void CheckBoxIncludeFolderColumn_Click(object sender, RoutedEventArgs e)
        {
            SetCSVOptions();
        }

        private void SetCSVOptions()
        {
            // Note that some of these are now defunct
            if (RadioButtonCSVDateAndTimeColumns.IsChecked == true)
            {
                timelapseState.CSVDateTimeOptions = CSVDateTimeOptionsEnum.DateAndTimeColumns;
            }
            else if (RadioButtonCSVLocalDateTimeColumn.IsChecked == true)
            {
                timelapseState.CSVDateTimeOptions = CSVDateTimeOptionsEnum.DateTimeColumnWithTSeparator;
            }
            else if (RadioButtonCSVLocalDateTimeColumnWithoutT.IsChecked == true)
            {
                timelapseState.CSVDateTimeOptions = CSVDateTimeOptionsEnum.DateTimeWithoutTSeparatorColumn;
            }
            else //if (this.RadioButtonCSVUTCWithOffsetDateTimeColumn.IsChecked IsChecked == true)
            {
                // This is now defunct and should not be activated
                timelapseState.CSVDateTimeOptions = CSVDateTimeOptionsEnum.DateTimeUTCWithOffset;
            }
            timelapseState.CSVInsertSpaceBeforeDates = CheckBoxCSVInsertSpaceBeforeDates.IsChecked == true;
            timelapseState.CSVIncludeFolderColumn = CheckBoxCSVIncludeFolderColumn.IsChecked == true;
            timelapseState.CSVUseASCIIEncoding = CheckBoxSaveCSVAsAscii.IsChecked == true;
        }
        #endregion

        #region Callbacks - Tab Controls to Include / Exclude
        private void CheckBoxTabOrder_Click(object sender, RoutedEventArgs e)
        {
            SetTabOrder();
        }

        private void ResetTabOrder_Click(object sender, RoutedEventArgs e)
        {
            CheckBoxTabOrderDateTime.IsChecked = false;
            CheckBoxTabOrderDeleteFlag.IsChecked = false;
            SetTabOrder();
        }

        private void SetTabOrder()
        {
            timelapseState.TabOrderIncludeDateTime = CheckBoxTabOrderDateTime.IsChecked == true;
            timelapseState.TabOrderIncludeDeleteFlag = CheckBoxTabOrderDeleteFlag.IsChecked == true;
        }
        #endregion

        #region Callbacks - Limit image resolution
        // Whether the setting was changed while the dialog was open (the current image is then shown read the new way when it closes)
        private bool isLimitImageResolutionChanged;
        private bool isShowingLimitImageResolutionSettings;

        // E.g., "1920 pixels (Full HD)"
        private static string LimitImageResolutionLargerThanLabel(int size)
        {
            string name = size switch { 1280 => "HD", 1920 => "Full HD", 2560 => "QHD", 3840 => "4K", _ => string.Empty };
            return $"{size} pixels" + (name.Length > 0 ? $" ({name})" : string.Empty);
        }

        // E.g., "Half size: a 3840-wide (4K) image is shown 1920 wide (recommended)"
        private static string LimitImageResolutionReductionLabel(int reduction)
        {
            string name = reduction switch { 2 => "Half size", 4 => "Quarter size", 8 => "Eighth size", _ => $"1/{reduction} size" };
            string label = $"{name}: a 3840-wide (4K) image is shown {3840 / reduction} wide";
            return reduction == ImageResolutionLimit.ReductionDefault ? label + " (recommended)" : label;
        }

        // Show the current settings: the checkbox, and the choices (which only matter when the limit is on)
        private void LimitImageResolutionShowSettings()
        {
            isShowingLimitImageResolutionSettings = true;
            CheckBoxLimitImageResolution.IsChecked = timelapseState.LimitImageResolution;
            SelectComboBoxItemByTag(ComboBoxLimitImageResolutionLargerThan, ImageResolutionLimit.ValidLargerThan(timelapseState.LimitImageResolutionLargerThan));
            SelectComboBoxItemByTag(ComboBoxLimitImageResolutionReduction, ImageResolutionLimit.ValidReduction(timelapseState.LimitImageResolutionReduction));
            CheckBoxLimitImageResolutionFullSizeDifferencing.IsChecked = timelapseState.LimitImageResolutionFullSizeDifferencing;
            LimitImageResolutionEnableControls();
            isShowingLimitImageResolutionSettings = false;
        }

        private static void SelectComboBoxItemByTag(ComboBox comboBox, int tag)
        {
            foreach (ComboBoxItem item in comboBox.Items)
            {
                if ((int)item.Tag == tag)
                {
                    comboBox.SelectedItem = item;
                }
            }
        }

        private void LimitImageResolutionEnableControls()
        {
            ComboBoxLimitImageResolutionLargerThan.IsEnabled = timelapseState.LimitImageResolution;
            ComboBoxLimitImageResolutionReduction.IsEnabled = timelapseState.LimitImageResolution;
            CheckBoxLimitImageResolutionFullSizeDifferencing.IsEnabled = timelapseState.LimitImageResolution;
        }

        private void CheckBoxLimitImageResolution_Click(object sender, RoutedEventArgs e)
        {
            timelapseState.LimitImageResolution = CheckBoxLimitImageResolution.IsChecked == true;
            LimitImageResolutionEnableControls();
            isLimitImageResolutionChanged = true;
        }

        // Takes effect the next time a difference is calculated, so the current image needn't be shown again
        private void CheckBoxLimitImageResolutionFullSizeDifferencing_Click(object sender, RoutedEventArgs e)
        {
            timelapseState.LimitImageResolutionFullSizeDifferencing = CheckBoxLimitImageResolutionFullSizeDifferencing.IsChecked == true;
        }

        private void ComboBoxLimitImageResolutionLargerThan_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isShowingLimitImageResolutionSettings || ComboBoxLimitImageResolutionLargerThan.SelectedItem is not ComboBoxItem { Tag: int size })
            {
                return;
            }
            timelapseState.LimitImageResolutionLargerThan = size;
            isLimitImageResolutionChanged = true;
        }

        private void ComboBoxLimitImageResolutionReduction_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isShowingLimitImageResolutionSettings || ComboBoxLimitImageResolutionReduction.SelectedItem is not ComboBoxItem { Tag: int reduction })
            {
                return;
            }
            timelapseState.LimitImageResolutionReduction = reduction;
            isLimitImageResolutionChanged = true;
        }

        private void ResetLimitImageResolution_Click(object sender, RoutedEventArgs e)
        {
            if (timelapseState.LimitImageResolution != ImageResolutionLimit.IsEnabledDefault
                || timelapseState.LimitImageResolutionLargerThan != ImageResolutionLimit.LargerThanDefault
                || timelapseState.LimitImageResolutionReduction != ImageResolutionLimit.ReductionDefault)
            {
                // The current image is shown again, read the default way
                isLimitImageResolutionChanged = true;
            }
            timelapseState.LimitImageResolution = ImageResolutionLimit.IsEnabledDefault;
            timelapseState.LimitImageResolutionLargerThan = ImageResolutionLimit.LargerThanDefault;
            timelapseState.LimitImageResolutionReduction = ImageResolutionLimit.ReductionDefault;
            timelapseState.LimitImageResolutionFullSizeDifferencing = true;
            LimitImageResolutionShowSettings();
        }
        #endregion

        #region Callbacks - Differencing
        private void ResetImageDifferencingButton_Click(object sender, RoutedEventArgs e)
        {
            timelapseState.DifferenceThreshold = ImageValues.DifferenceThresholdDefault;
            DifferenceThreshold.Value = timelapseState.DifferenceThreshold;
            DifferenceThreshold.ToolTip = timelapseState.DifferenceThreshold;
        }

        private void DifferenceThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            timelapseState.DifferenceThreshold = (byte)DifferenceThreshold.Value;
            DifferenceThreshold.ToolTip = timelapseState.DifferenceThreshold;
        }
        #endregion

        #region Callbacks - Episode searching threshold
        private void SliderSetEpisodeMaxRange_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            timelapseState.EpisodeMaxRangeToSearch = Convert.ToInt32(SliderSetEpisodeMaxRange.Value);
            SetSliderSetEpisodeMaxRangeFeedack(timelapseState.EpisodeMaxRangeToSearch);
            Episodes.Episodes.Reset();
        }

        // Reset theEpisode searching threshold to the amount specified below;
        private void ResetSliderSetEpisodeMaxRange_Click(object sender, RoutedEventArgs e)
        {
            // As a side effect, this will invoke the above ValueChanged method which sets the state and provides feedback
            SliderSetEpisodeMaxRange.Value = EpisodeDefaults.DefaultRangeToSearch;
            Episodes.Episodes.Reset();
        }

        private void SetSliderSetEpisodeMaxRangeFeedack(int episodeThreshold)
        {
            TextEpisodeFeedback.Text = $"Check up to {episodeThreshold} surrounding files to determine the episode range";
            SliderSetEpisodeMaxRange.ToolTip = episodeThreshold;
        }
        #endregion

        #region Callbacks - Maxium zoom
        // Callback: The user has changed the maximum zoom value
        private void MaxZoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            markableCanvas.ZoomMaximum = (int)MaxZoom.Value;
            MaxZoom.ToolTip = markableCanvas.ZoomMaximum;
        }

        // Reset the maximum zoom to the amount specified in Max Zoom;
        private void ResetMaxZoom_Click(object sender, RoutedEventArgs e)
        {
            markableCanvas.ResetMaximumZoom();
            MaxZoom.Value = markableCanvas.ZoomMaximum;
            MaxZoom.ToolTip = markableCanvas.ZoomMaximum;
        }
        #endregion

        #region Callback - Dialog Buttons

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }
        #endregion
    }
}
