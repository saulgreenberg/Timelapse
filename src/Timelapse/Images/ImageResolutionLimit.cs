using System;
using System.Threading;
using Timelapse.DataStructures;

namespace Timelapse.Images
{
    /// <summary>
    /// Preferences > Limit image resolution: how large the main view reads its images.
    /// Reading a very large (e.g., 4K) image at full resolution is slow and takes a lot of memory, so when this is on, images larger than
    /// the chosen size are read at a half, quarter or eighth of their width (the chosen reduction), or smaller still if the main view's
    /// image area (in screen pixels) needs less.
    /// - Only those fractions are used, as the JPEG decoder can shrink by them while decoding, which is much faster than a full decode
    ///   (e.g., 29 ms at a quarter and 51 ms at a half, rather than 117 ms, for a 3840-wide image).
    /// - Each image is judged by its own size, so image sets with a mix of resolutions are handled: smaller images are read at full size.
    /// The full-size image is read when needed for detail (a pause, zooming in, or the magnifier): see TimelapseWindow's FullResolution partial class.
    /// It's on by default (IsEnabledDefault). When it's off, images are read at full size, as before.
    /// </summary>
    public static class ImageResolutionLimit
    {
        #region Constants
        // On by default: large images look much the same at the default reduction, and are read faster with less memory
        public const bool IsEnabledDefault = true;

        // The reductions offered in Preferences, as the amount the width is divided by: a half, a quarter or an eighth (the fast cases)
        public static readonly int[] ReductionChoices = [2, 4, 8];
        public const int ReductionDefault = 2;

        // The image sizes offered in Preferences: only images larger than this (in their longer dimension) are reduced.
        // HD, Full HD, QHD and 4K. By default Full HD, so QHD and 4K images are reduced but Full HD ones aren't.
        public static readonly int[] LargerThanChoices = [1280, 1920, 2560, 3840];
        public const int LargerThanDefault = 1920;

        // How long to wait on an image before reading it at full size (when it would look sharper, or for the magnifier).
        // Long enough that someone tapping through images (typically 0.3-0.8 s each) doesn't start reads they won't use.
        public const int FullResolutionPauseMilliseconds = 600;

        // How long the magnifier must be showing over the image before the full-size image is read for it
        public const int MagnifierRestMilliseconds = 300;

        // How many full-size images read for images shown before the current one are kept (about 33 MB each for 4K), so that flipping
        // back and forth between the current, previous and next images shows each sharp at once once it has been sharpened
        public const int RecentFullResolutionCount = 2;
        #endregion

        #region Settings and the display size
        public static bool IsEnabled => GlobalReferences.TimelapseState?.LimitImageResolution == true;

        // Whether differences are calculated from full-size images (when the current image was read at a reduced size),
        // so that minute changes aren't lost. Done only when the user switches into a difference view.
        public static bool IsFullSizeDifferencing => IsEnabled && GlobalReferences.TimelapseState?.LimitImageResolutionFullSizeDifferencing != false;

        public static int Reduction => ValidReduction(GlobalReferences.TimelapseState?.LimitImageResolutionReduction ?? ReductionDefault);

        public static int LargerThan => ValidLargerThan(GlobalReferences.TimelapseState?.LimitImageResolutionLargerThan ?? LargerThanDefault);

        // A reduction from the registry, or the default if it isn't one of the choices
        public static int ValidReduction(int reduction)
        {
            return ReductionChoices.Contains(reduction) ? reduction : ReductionDefault;
        }

        // An image size from the registry, or the default if it isn't one of the choices
        public static int ValidLargerThan(int size)
        {
            return LargerThanChoices.Contains(size) ? size : LargerThanDefault;
        }

        // The main view's image area in screen (device) pixels, set by the main window as it changes size.
        // Read by the background threads that load images, so it's kept as one 64-bit value updated atomically.
        private static long displayPixelSize;

        public static void SetDisplayPixelSize(double widthInPixels, double heightInPixels)
        {
            int width = (int)Math.Max(0, Math.Round(widthInPixels));
            int height = (int)Math.Max(0, Math.Round(heightInPixels));
            Interlocked.Exchange(ref displayPixelSize, ((long)width << 32) | (uint)height);
        }

        private static (int Width, int Height) DisplayPixelSize
        {
            get
            {
                long size = Interlocked.Read(ref displayPixelSize);
                return ((int)(size >> 32), (int)(size & 0xFFFFFFFF));
            }
        }
        #endregion

        #region The width to read an image at
        /// <summary>
        /// The width (in pixels, as displayed, i.e., after any rotation) to read an image of this size at, or 0 to read it at full size.
        /// Always 0 when the limit is off, or the image isn't larger than the chosen size.
        /// </summary>
        public static int GetReadWidth(int imageWidth, int imageHeight)
        {
            if (false == IsEnabled || imageWidth <= 0 || imageHeight <= 0 || Math.Max(imageWidth, imageHeight) <= LargerThan)
            {
                return 0;
            }

            // The chosen reduction, or a smaller fast one (down to an eighth) if it's still as wide as the image is shown:
            // it's stretched to fit the image area, keeping its shape, so it fills either the area's width or its height.
            // Before the window is laid out, use the chosen reduction.
            int reduction = Reduction;
            (int areaWidth, int areaHeight) = DisplayPixelSize;
            if (areaWidth > 0 && areaHeight > 0)
            {
                double needed = Math.Min(areaWidth, areaHeight * (double)imageWidth / imageHeight);
                foreach (int divisor in new[] { 8, 4, 2 })
                {
                    int width = (int)Math.Ceiling(imageWidth / (double)divisor);
                    if (divisor >= reduction && width >= needed)
                    {
                        return width;
                    }
                }
            }
            return (int)Math.Ceiling(imageWidth / (double)reduction);
        }

        /// <summary>
        /// The width an image of this size is shown at in the main view (in screen pixels, at most its own width),
        /// or 0 if the view's size isn't known yet. When an image was read narrower than this, it's read at full size after a pause on it.
        /// </summary>
        public static int GetDisplayedWidth(int imageWidth, int imageHeight)
        {
            (int areaWidth, int areaHeight) = DisplayPixelSize;
            if (imageWidth <= 0 || imageHeight <= 0 || areaWidth <= 0 || areaHeight <= 0)
            {
                return 0;
            }
            return (int)Math.Min(imageWidth, Math.Ceiling(Math.Min(areaWidth, areaHeight * (double)imageWidth / imageHeight)));
        }
        #endregion
    }

    /// <summary>
    /// How an image shown in the main view was read: its full size (as displayed, i.e., after any rotation) and natural size in
    /// device-independent units, the width it was read at, and the file's bytes, so that the full-size image can be decoded
    /// without reading the file again.
    /// </summary>
    public sealed class ImageReadInfo(int fullWidth, int fullHeight, double naturalWidth, double naturalHeight, int readWidth, byte[] fileBytes)
    {
        public int FullWidth { get; } = fullWidth;
        public int FullHeight { get; } = fullHeight;
        public double NaturalWidth { get; } = naturalWidth;
        public double NaturalHeight { get; } = naturalHeight;
        public int ReadWidth { get; } = readWidth;
        public bool IsReduced => ReadWidth < FullWidth;
        public byte[] FileBytes { get; } = fileBytes;
    }
}
