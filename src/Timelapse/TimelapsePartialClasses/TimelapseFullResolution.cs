using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Timelapse.DebuggingSupport;
using Timelapse.Enums;
using Timelapse.Images;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Limit image resolution (Preferences, see ImageResolutionLimit): when an image was read at a reduced size, read it at
    // full size when it's needed for detail, and show it.
    // - After a pause on an image (FullResolutionPauseMilliseconds) while zoomed in, with the magnifier on, or when it was reduced
    //   to less than the window shows, so someone flicking or tapping through images doesn't start reads they won't use.
    // - At once when zooming in on the current image, or when the magnifier has been showing over it for a moment (MagnifierRestMilliseconds),
    //   as both show the user is looking for detail.
    // The full-size image replaces the reduced one in the magnifying glass and, while zoomed in, in the main view (where a brief sharpening
    // may be seen). The read runs in the background, so data entry and navigation are never held up; showing another image makes it moot.
    // Differencing uses the full-size images when switching into a difference view if that option is on (they're read then, in parallel),
    // otherwise the reduced images, which are all the same size.
    public partial class TimelapseWindow
    {
        #region Private variables
        private DispatcherTimer fullResolutionPauseTimer;
        private DispatcherTimer fullResolutionMagnifierTimer;
        private DispatcherTimer fullResolutionResizeTimer;
        #endregion

        #region Initialize
        // Called once the main window's controls exist
        private void FullResolutionInitialize()
        {
            fullResolutionPauseTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ImageResolutionLimit.FullResolutionPauseMilliseconds) };
            fullResolutionPauseTimer.Tick += (_, _) =>
            {
                fullResolutionPauseTimer.Stop();
                if (MarkableCanvas.IsImageZoomedIn || DataHandler?.ImageCache?.IsCurrentReadBelowDisplayedSize() == true)
                {
                    // Zoomed in, or the image was read narrower than it's shown (it was reduced to less than the screen shows): sharpen the main view
                    FullResolutionRequest(true);
                }
                else if (MarkableCanvas.MagnifiersEnabled)
                {
                    FullResolutionRequest(false);
                }
            };

            fullResolutionMagnifierTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ImageResolutionLimit.MagnifierRestMilliseconds) };
            fullResolutionMagnifierTimer.Tick += (_, _) =>
            {
                fullResolutionMagnifierTimer.Stop();
                if (MarkableCanvas.IsMagnifierShowing)
                {
                    FullResolutionRequest(MarkableCanvas.IsImageZoomedIn);
                }
            };

            // A window resized larger may need the current image read at a larger size; wait until the resizing stops
            fullResolutionResizeTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
            fullResolutionResizeTimer.Tick += (_, _) =>
            {
                fullResolutionResizeTimer.Stop();
                FullResolutionReloadIfReadTooSmall();
            };

            MarkableCanvas.ImageZoomChanged += (_, _) =>
            {
                if (MarkableCanvas.IsImageZoomedIn)
                {
                    FullResolutionRequest(true);
                }
            };
            MarkableCanvas.MagnifierShown += (_, _) =>
            {
                if (false == fullResolutionMagnifierTimer.IsEnabled && DataHandler?.ImageCache is { IsCurrentReduced: true, CurrentFullResolution: null })
                {
                    fullResolutionMagnifierTimer.Start();
                }
            };
            MarkableCanvas.SizeChanged += (_, _) =>
            {
                FullResolutionUpdateDisplaySize();
                fullResolutionResizeTimer.Stop();
                fullResolutionResizeTimer.Start();
            };
            FullResolutionUpdateDisplaySize();
        }
        #endregion

        #region Called when a file is shown, and when the setting changes
        // Called by FileShow once a new file is shown: size the magnifier's copy of the image, and wait for a pause if the
        // full-size image may be wanted
        private void FullResolutionOnFileShown()
        {
            fullResolutionPauseTimer?.Stop();
            fullResolutionMagnifierTimer?.Stop();
            ImageReadInfo info = DataHandler?.ImageCache?.CurrentReadInfo;
            bool isReduced = info is { IsReduced: true };
            MarkableCanvas.SetMagnifiedImageNaturalSize(isReduced ? new Size(info.NaturalWidth, info.NaturalHeight) : null);
            if (isReduced && DataHandler.ImageCache.CurrentFullResolution != null)
            {
                // Shown recently and sharpened then (see ImageCache.RecentFullResolutionCount): show it sharp at once if it would be sharpened again
                FullResolutionShow(MarkableCanvas.IsImageZoomedIn || DataHandler.ImageCache.IsCurrentReadBelowDisplayedSize());
                return;
            }
            if (isReduced &&(MarkableCanvas.IsImageZoomedIn || MarkableCanvas.MagnifiersEnabled || DataHandler.ImageCache.IsCurrentReadBelowDisplayedSize()))
            {
                fullResolutionPauseTimer?.Start();
            }
        }

        // Called when Limit image resolution is turned on or off, or its choices change: show the current image read the new way.
        // Other cached images are read again as they're next shown (see ImageCache.IsCachedReadCurrent).
        public void FullResolutionSettingChanged()
        {
            if (DataHandler?.ImageCache?.Current != null && IsDisplayingSingleImage())
            {
                FileShow(DataHandler.ImageCache.CurrentRow, true);
            }
        }
        #endregion

        #region Reading and showing the full-size image
        // Read the current image at full size, if it was read at a reduced size, and show it: in the magnifying glass,
        // and in the main view too if inMainView (or zoomed in by the time it's read)
        private async void FullResolutionRequest(bool inMainView)
        {
            try
            {
                ImageCache imageCache = DataHandler?.ImageCache;
                if (imageCache?.Current == null || false == imageCache.IsCurrentReduced
                    || MarkableCanvas.IsThumbnailGridVirtualizedVisible || false == IsDisplayingSingleImage())
                {
                    return;
                }
                long id = imageCache.Current.ID;
                BitmapSource fullResolution = await imageCache.GetCurrentFullResolutionAsync();

                // Let any input waiting to be handled (typing, a click, the next image) go first
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (DataHandler?.ImageCache != imageCache || false == imageCache.TryKeepFullResolution(id, fullResolution))
                {
                    // Another image is shown now, or the read failed
                    return;
                }
                FullResolutionShow(inMainView || MarkableCanvas.IsImageZoomedIn);
            }
            catch (Exception exception)
            {
                TracePrint.CatchException(exception.Message);
            }
        }

        // Show the full-size image if it has been read: in the magnifying glass, and in the main view if inMainView,
        // as long as it shows the unaltered image (not a difference image)
        private void FullResolutionShow(bool inMainView)
        {
            ImageCache imageCache = DataHandler?.ImageCache;
            if (imageCache?.CurrentFullResolution == null)
            {
                return;
            }
            BitmapSource reducedShown = imageCache.CurrentDifferenceState == ImageDifferenceEnum.Unaltered ? imageCache.GetCurrentImage : null;
            MarkableCanvas.ShowFullResolution(imageCache.CurrentFullResolution, reducedShown, inMainView);
        }

        // Called after differencing shows the unaltered image again: show the full-size one in its place if it has been read and is wanted,
        // or, if it hasn't been read yet, wait for a pause as when an image is first shown
        private void FullResolutionShowAfterDifferencing()
        {
            ImageCache imageCache = DataHandler?.ImageCache;
            if (imageCache?.CurrentDifferenceState != ImageDifferenceEnum.Unaltered || false == imageCache.IsCurrentReduced)
            {
                return;
            }
            bool inMainView = MarkableCanvas.IsImageZoomedIn || imageCache.IsCurrentReadBelowDisplayedSize();
            if (imageCache.CurrentFullResolution != null)
            {
                FullResolutionShow(inMainView);
            }
            else if (inMainView || MarkableCanvas.MagnifiersEnabled)
            {
                fullResolutionPauseTimer?.Stop();
                fullResolutionPauseTimer?.Start();
            }
        }

        // Calculate a difference image, showing a wait cursor if it's calculated from full-size images (see ImageCache), which takes longer.
        // Afterwards, the magnifier (which shows the unaltered image while differencing) shows the full-size image if it was read.
        private ImageDifferenceResultEnum FullResolutionCalculateDifference(Func<ImageDifferenceResultEnum> calculate)
        {
            if (DataHandler?.ImageCache?.IsFullSizeDifferencingWanted() != true)
            {
                return calculate();
            }
            Cursor previousCursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                return calculate();
            }
            finally
            {
                Mouse.OverrideCursor = previousCursor;
                FullResolutionShow(false);
            }
        }
        #endregion

        #region Window size
        // Tell ImageResolutionLimit the main view's size in screen pixels, which decides how large images are read
        private void FullResolutionUpdateDisplaySize()
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(MarkableCanvas);
            ImageResolutionLimit.SetDisplayPixelSize(MarkableCanvas.ActualWidth * dpi.DpiScaleX, MarkableCanvas.ActualHeight * dpi.DpiScaleY);
        }

        // After the window is resized: if the current image was read smaller than the view now needs, read it again.
        // Only the current image is read again; other cached images too small for the view are read again as they're shown.
        private void FullResolutionReloadIfReadTooSmall()
        {
            if (DataHandler?.ImageCache?.Current != null && IsDisplayingSingleImage() && false == MarkableCanvas.IsThumbnailGridVirtualizedVisible
                && DataHandler.ImageCache.IsCurrentReadTooSmall())
            {
                DataHandler.ImageCache.ForceUpdateCurrentOnly = true;
                FileShow(DataHandler.ImageCache.CurrentRow, true);
                DataHandler.ImageCache.ForceUpdateCurrentOnly = false;
            }
        }
        #endregion
    }
}
