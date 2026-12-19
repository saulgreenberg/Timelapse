using System.Diagnostics;
using Timelapse.Enums;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Feedback in the Overview that the data entry fields show the data for the checked (selected) thumbnails only:
    // - the Image data title has a highlighted '✓ N checked thumbnails' added while in the Overview (the title layout in TimelapseWindow.xaml
    //   shows the Image data pane content's Tag, highlighted, when it's set)
    // - when navigation (arrow keys, the FilePlayer) leaves the selection where it is, a brief notice by the cursor says so: whenever
    //   navigation starts after a pause of OverviewNavigationGapMilliseconds or more (so slow reviews are reminded too), but not on
    //   each step while the FilePlayer keeps playing (at a slow speed its steps can be further apart than that)
    public partial class TimelapseWindow
    {
        #region Private variables
        // Navigation counts as a new one (so the notice is shown again) after this long without a navigation step
        private const int OverviewNavigationGapMilliseconds = 1500;

        private readonly Stopwatch overviewSinceLastNavigation = new();

        // Counts FilePlayer starts (see FilePlayer_Play), so steps of the same playback aren't taken as new navigations
        private int filePlayerPlaybackNumber;

        // The FilePlayer playback the last navigation step was part of, or -1 if it wasn't from the FilePlayer playing
        private int overviewLastNavigationPlayback = -1;
        #endregion

        #region Title and notice
        // Show how many thumbnails are checked in the Image data title while in the Overview, and nothing extra otherwise
        private void OverviewSelectionTitleUpdate(ControlsEnableStateEnum view, int imagesSelected)
        {
            DataEntryScrollViewer.Tag = view == ControlsEnableStateEnum.MultipleImageView
                ? imagesSelected switch
                {
                    <= 0 => "\u2713 none checked",
                    1 => "\u2713 1 checked thumbnail",
                    _ => $"\u2713 {imagesSelected:N0} checked thumbnails"
                }
                : null;
        }

        // Called for each navigation step in the Overview: at the start of a navigation, if the selection stays where it is
        // (it isn't a cursor that follows navigation), say so by the cursor
        private void OverviewSelectionKeptNotice()
        {
            int playback = FilePlayerTimer.IsEnabled ? filePlayerPlaybackNumber : -1;
            bool isContinuingPlayback = playback >= 0 && playback == overviewLastNavigationPlayback;
            bool isNewNavigation = false == isContinuingPlayback
                                   && (false == overviewSinceLastNavigation.IsRunning
                                       || overviewSinceLastNavigation.ElapsedMilliseconds >= OverviewNavigationGapMilliseconds);
            overviewSinceLastNavigation.Restart();
            overviewLastNavigationPlayback = playback;
            int selected = MarkableCanvas.ThumbnailGridVirtualized.SelectedCount();
            if (false == isNewNavigation || selected == 0 || MarkableCanvas.ThumbnailGridVirtualized.IsSelectionFollowingTopLeft)
            {
                return;
            }
            ToastNotifier?.ShowInformationByCursor(selected == 1
                ? "Kept selection: 1 checked thumbnail"
                : $"Kept selection: {selected:N0} checked thumbnails", 2000);
        }
        #endregion
    }
}
