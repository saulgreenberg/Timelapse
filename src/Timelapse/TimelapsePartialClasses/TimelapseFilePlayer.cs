using System;
using Timelapse.Enums;
using Timelapse.EventArguments;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // FilePlayer and FilePlayerTimer
    public partial class TimelapseWindow
    {
        #region Callbacks
        // FilePlayerChange: The user has clicked on the file player. Take action on what was requested
        private void FilePlayer_FilePlayerChange(object sender, FilePlayerEventArgs args)
        {
            switch (args.Selection)
            {
                case FilePlayerSelectionEnum.First:
                    FilePlayer_Stop();
                    FileNavigatorSlider.Value = 1;
                    break;
                case FilePlayerSelectionEnum.Page:
                    FilePlayer_ScrollPage();
                    break;
                case FilePlayerSelectionEnum.Row:
                    FilePlayer_ScrollRow();
                    break;
                case FilePlayerSelectionEnum.Last:
                    FilePlayer_Stop();
                    FileNavigatorSlider.Value = DataHandler.FileDatabase.CountAllCurrentlySelectedFiles;
                    break;
                case FilePlayerSelectionEnum.Step:
                    FilePlayer_Stop();
                    FilePlayerTimer_Tick(null, null);
                    break;
                case FilePlayerSelectionEnum.PlayFast:
                    FilePlayer_Play(TimeSpan.FromSeconds(State.FilePlayerFastValue), true);
                    break;
                case FilePlayerSelectionEnum.PlaySlow:
                    FilePlayer_Play(TimeSpan.FromSeconds(State.FilePlayerSlowValue), false);
                    break;
                case FilePlayerSelectionEnum.Stop:
                default:
                    FilePlayer_Stop();
                    break;
            }
        }

        // TimerTick: On every tick, try to show the next/previous file as indicated by the direction
        private void FilePlayerTimer_Tick(object sender, EventArgs e)
        {
            // Keep images coming at an even rhythm when they're slow to read (see TimelapseNavigationPacing)
            if (PacingIsTooSoon())
            {
                return;
            }
            PacingShow(() => TryFileShowWithoutSliderCallback(FilePlayer.Direction));

            // Stop at the boundary. For the virtual grid use IsAtScrollEnd/Start (scroll-position
            // facts immune to the currentFirstRow miscalculation caused by WPF scroll clamping).
            bool atBoundary;
            if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                var vg = MarkableCanvas.ThumbnailGridVirtualized;
                atBoundary = vg.IsAtScrollEnd || vg.IsAtScrollStart;
            }
            else
            {
                int row = DataHandler.ImageCache.CurrentRow;
                int total = DataHandler.FileDatabase.CountAllCurrentlySelectedFiles;
                atBoundary = row >= total - 1 || row <= 0;
            }
            if (atBoundary) FilePlayer_Stop();
        }
        #endregion

        #region Private methods to actually do FilePlayer actions

        // Play. Stop the timer, reset the timer interval, and then restart the timer.
        // When playing fast, several images ahead are read at once, so playback isn't limited to one image decoding at a time.
        private void FilePlayer_Play(TimeSpan timespan, bool isFast)
        {
            FilePlayerTimer.Stop();
            FilePlayerTimer.Interval = timespan;
            PacingReset();
            filePlayerPlaybackNumber++; // a new playback (see OverviewSelectionKeptNotice)
            // During playback suppress the opposite-direction prefetch to avoid wasting background
            // I/O on images the player is moving away from.
            if (DataHandler?.ImageCache != null)
            {
                DataHandler.ImageCache.PrefetchForwardEnabled = FilePlayer.Direction == DirectionEnum.Next;
                DataHandler.ImageCache.PrefetchBackwardEnabled = FilePlayer.Direction == DirectionEnum.Previous;
                DataHandler.ImageCache.PrefetchAheadCount = isFast ? Constant.ImageValues.FastPlaybackPrefetchCount : 1;
            }
            FilePlayerTimer.Start();
        }

        // Stop: both the file player and the timer
        private void FilePlayer_Stop()
        {
            FilePlayerTimer.Stop();
            FilePlayer.Stop();
            PacingReset();
            // Re-enable both prefetch directions now that playback has stopped —
            // we can't predict which way the user will navigate next.
            if (DataHandler?.ImageCache != null)
            {
                DataHandler.ImageCache.PrefetchForwardEnabled = true;
                DataHandler.ImageCache.PrefetchBackwardEnabled = true;
                DataHandler.ImageCache.PrefetchAheadCount = 1;
            }
            // During playback only the changed data entry fields were updated, so refresh them all (see RapidNavigationFieldsShow)
            RapidNavigationFieldsShowPending();
        }

        // Scroll Row - a row of images in the active thumbnail grid
        private void FilePlayer_ScrollRow()
        {
            int cols = MarkableCanvas.ThumbnailGridVirtualized.AvailableColumns;
            TryFileShowWithoutSliderCallback(FilePlayer.Direction, cols);
        }

        // ScrollPage: a page of images in the active thumbnail grid
        private void FilePlayer_ScrollPage()
        {
            int cols = MarkableCanvas.ThumbnailGridVirtualized.AvailableColumns;
            int rows = MarkableCanvas.ThumbnailGridVirtualized.AvailableRows;
            TryFileShowWithoutSliderCallback(FilePlayer.Direction, cols * Math.Max(1, rows));
        }
        #endregion
    }
}
