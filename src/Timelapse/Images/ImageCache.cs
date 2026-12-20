using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Timelapse.Constant;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Enums;
using Timelapse.Extensions;

namespace Timelapse.Images
{
    // ImageCache holds the current image & differenced images in a cache, as well as the state as to which image is being displayed
    // It also retrieves the images, and moves to other files
    public class ImageCache : FileTableEnumerator
    {
        #region Public Properties
        public ImageDifferenceEnum CurrentDifferenceState { get; private set; }

        public BitmapSource GetCurrentImage => differenceBitmapCache[CurrentDifferenceState];

        // Controls which prefetch directions are active during navigation.
        // During forward navigation the backward prefetch is suppressed (and vice versa) to avoid
        // wasting background I/O on images the user is moving away from.
        // Both are re-enabled when navigation stops so the cache is warm in either direction.
        public bool PrefetchForwardEnabled { get; set; } = true;
        public bool PrefetchBackwardEnabled { get; set; } = true;

        // How many images ahead to prefetch in each enabled direction. Usually 1; raised while the FilePlayer plays fast
        // (see ImageValues.FastPlaybackPrefetchCount) so several images decode at once on separate cores. The prefetched images go into
        // the same cache (of ImageValues.BitmapCacheSize images), pushing out the oldest ones, so the cache doesn't use more memory.
        public int PrefetchAheadCount { get; set; } = 1;

        // Limit image resolution (see ImageResolutionLimit): how the current image was read, or null if it was read at full size as always
        public ImageReadInfo CurrentReadInfo => Current != null && TryGetReadInfo(Current.ID, out ImageReadInfo info) ? info : null;

        // Whether the current image was read at a reduced size, so the full-size image can be read when needed for detail
        public bool IsCurrentReduced => CurrentReadInfo?.IsReduced == true;

        // The current image at full size, once read (see GetCurrentFullResolutionAsync), or null.
        // Kept apart from the reduced image, which stays the one used for differencing, so all differenced images are the same size.
        public BitmapSource CurrentFullResolution { get; private set; }

        // Set before showing the current image again with forceUpdate when only it needs reading again (e.g., the window was enlarged):
        // only the current image is read again, rather than clearing the whole cache. Cleared once that's done.
        public bool ForceUpdateCurrentOnly { get; set; }
        #endregion

        #region Private Variables
        private readonly Dictionary<ImageDifferenceEnum, BitmapSource> differenceBitmapCache;
        private readonly RecencyOrderedList<long> mostRecentlyUsedIDs;
        private readonly ConcurrentDictionary<long, Task> prefetechesByID;
        private readonly ConcurrentDictionary<long, BitmapSource> unalteredBitmapsByID;

        // How each cached image was read when Limit image resolution is on; absent for images read at full size as always
        private readonly ConcurrentDictionary<long, ImageReadInfo> readInfoByID = new();

        // Full-size reads: at most one runs at a time (each waits for the one before), and one is skipped if
        // another image has been shown since it was asked for. Used on the UI thread only, apart from latestFullResolutionRequestID.
        private Task fullResolutionReads = Task.CompletedTask;
        private Task<BitmapSource> pendingFullResolution;
        private long pendingFullResolutionID = -1;
        private long currentFullResolutionID = -1;
        private long latestFullResolutionRequestID = -1;

        // Full-size images read for images shown just before the current one (oldest first), so flipping back and forth between
        // nearby images shows them sharp at once. At most ImageResolutionLimit.RecentFullResolutionCount are kept. Used on the UI thread only.
        private readonly List<(long ID, BitmapSource Bitmap)> recentFullResolutions = [];
        #endregion

        #region Constructor
        public ImageCache(FileDatabase fileDatabase) :
            base(fileDatabase)
        {
            TryMoveToFile(DatabaseValues.InvalidRow);
            CurrentDifferenceState = ImageDifferenceEnum.Unaltered;
            differenceBitmapCache = [];
            mostRecentlyUsedIDs = new(ImageValues.BitmapCacheSize);
            prefetechesByID = new();
            unalteredBitmapsByID = new();
        }
        #endregion


        #region Public Methods - Navigate between image / differenced images 
        public void MoveToNextStateInCombinedDifferenceCycle()
        {
            // if this method and MoveToNextStateInPreviousNextDifferenceCycle() returned bool they'd be consistent MoveNext() and MovePrevious()
            // however, there's no way for them to fail and there's not value in always returning true
            if (CurrentDifferenceState == ImageDifferenceEnum.Next ||
                CurrentDifferenceState == ImageDifferenceEnum.Previous ||
                CurrentDifferenceState == ImageDifferenceEnum.Combined)
            {
                CurrentDifferenceState = ImageDifferenceEnum.Unaltered;
            }
            else
            {
                CurrentDifferenceState = ImageDifferenceEnum.Combined;
            }
        }

        public void MoveToNextStateInPreviousNextDifferenceCycle()
        {
            // If we are looking at the combined differenced image, then always go to the unaltered image.
            if (CurrentDifferenceState == ImageDifferenceEnum.Combined)
            {
                CurrentDifferenceState = ImageDifferenceEnum.Unaltered;
                return;
            }


            // If the current image is marked as corrupted, we will only show the original (replacement) image
            if (Current == null || !Current.IsDisplayable(Database.RootPathToImages))
            {
                CurrentDifferenceState = ImageDifferenceEnum.Unaltered;
                return;
            }

            // We are going around in a cycle, so go back to the beginning if we are at the end of it.
            CurrentDifferenceState = (CurrentDifferenceState >= ImageDifferenceEnum.Next) ? ImageDifferenceEnum.Previous : ++CurrentDifferenceState;

            // Because we can always display the unaltered image, we don't have to do any more tests if that is the current one in the cyle
            if (CurrentDifferenceState == ImageDifferenceEnum.Unaltered)
            {
                return;
            }

            // We can't actually show the previous or next image differencing if we are on the first or last image in the set respectively
            // Nor can we do it if the next image in the sequence is a corrupted one.
            // If that is the case, skip to the next one in the sequence
            if (CurrentDifferenceState == ImageDifferenceEnum.Previous && CurrentRow == 0)
            {
                // Already at the beginning
                MoveToNextStateInPreviousNextDifferenceCycle();
            }
            else if (CurrentDifferenceState == ImageDifferenceEnum.Next && CurrentRow == Database.CountAllCurrentlySelectedFiles - 1)
            {
                // Already at the end
                MoveToNextStateInPreviousNextDifferenceCycle();
            }
            else if (CurrentDifferenceState == ImageDifferenceEnum.Next && !Database.IsFileDisplayable(CurrentRow + 1))
            {
                // Can't use the next image as its corrupted
                MoveToNextStateInPreviousNextDifferenceCycle();
            }
            else if (CurrentDifferenceState == ImageDifferenceEnum.Previous && !Database.IsFileDisplayable(CurrentRow - 1))
            {
                // Can't use the previous image as its corrupted
                MoveToNextStateInPreviousNextDifferenceCycle();
            }
        }
        #endregion

        #region Public Methods - Calculate difference and get difference availability
        public ImageDifferenceResultEnum TryCalculateDifference()
        {
            if (Current == null || Current.IsVideo || Current.IsDisplayable(Database.RootPathToImages) == false)
            {
                CurrentDifferenceState = ImageDifferenceEnum.Unaltered;
                return ImageDifferenceResultEnum.CurrentImageNotAvailable;
            }

            // determine which image to use for differencing
            WriteableBitmap comparisonBitmap;
            if (CurrentDifferenceState == ImageDifferenceEnum.Previous)
            {
                if (TryGetPreviousBitmapAsWriteable(out comparisonBitmap) == false)
                {
                    return ImageDifferenceResultEnum.PreviousImageNotAvailable;
                }
            }
            else if (CurrentDifferenceState == ImageDifferenceEnum.Next)
            {
                if (TryGetNextBitmapAsWriteable(out comparisonBitmap) == false)
                {
                    return ImageDifferenceResultEnum.NextImageNotAvailable;
                }
            }
            else
            {
                return ImageDifferenceResultEnum.NotCalculable;
            }

            // Images are only compared if they're the same size as stored (read at a reduced size, two images of different sizes could match)
            if (false == HaveSameStoredSize(CurrentDifferenceState == ImageDifferenceEnum.Previous ? CurrentRow - 1 : CurrentRow + 1))
            {
                return ImageDifferenceResultEnum.NotCalculable;
            }

            // Limit image resolution: calculate it from the full-size images so that minute changes aren't lost
            if (IsFullSizeDifferencingWanted()
                && TryGetFullSizeImagesForDifferencing(out WriteableBitmap[] fullSize, CurrentDifferenceState == ImageDifferenceEnum.Previous ? CurrentRow - 1 : CurrentRow + 1))
            {
                BitmapSource fullSizeDifference = fullSize[0].Subtract(fullSize[1]);
                if (fullSizeDifference != null)
                {
                    differenceBitmapCache[CurrentDifferenceState] = fullSizeDifference;
                    return ImageDifferenceResultEnum.Success;
                }
            }

            WriteableBitmap unalteredBitmap = differenceBitmapCache[ImageDifferenceEnum.Unaltered].AsWriteable();
            differenceBitmapCache[ImageDifferenceEnum.Unaltered] = unalteredBitmap;

            BitmapSource differenceBitmap = unalteredBitmap.Subtract(comparisonBitmap);
            differenceBitmapCache[CurrentDifferenceState] = differenceBitmap;
            return differenceBitmap != null ? ImageDifferenceResultEnum.Success : ImageDifferenceResultEnum.NotCalculable;
        }

        public ImageDifferenceResultEnum TryCalculateCombinedDifference(byte differenceThreshold)
        {
            if (CurrentDifferenceState != ImageDifferenceEnum.Combined)
            {
                return ImageDifferenceResultEnum.NotCalculable;
            }

            // We need three valid images: the current one, the previous one, and the next one.
            if (Current == null || Current.IsVideo || Current.IsDisplayable(Database.RootPathToImages) == false)
            {
                CurrentDifferenceState = ImageDifferenceEnum.Unaltered;
                return ImageDifferenceResultEnum.CurrentImageNotAvailable;
            }

            if (TryGetPreviousBitmapAsWriteable(out WriteableBitmap previousBitmap) == false)
            {
                return ImageDifferenceResultEnum.PreviousImageNotAvailable;
            }

            if (TryGetNextBitmapAsWriteable(out WriteableBitmap nextBitmap) == false)
            {
                return ImageDifferenceResultEnum.NextImageNotAvailable;
            }

            if (false == HaveSameStoredSize(CurrentRow - 1) || false == HaveSameStoredSize(CurrentRow + 1))
            {
                return ImageDifferenceResultEnum.NotCalculable;
            }

            // Limit image resolution: calculate it from the full-size images so that minute changes aren't lost
            if (IsFullSizeDifferencingWanted() && TryGetFullSizeImagesForDifferencing(out WriteableBitmap[] fullSize, CurrentRow - 1, CurrentRow + 1))
            {
                BitmapSource fullSizeDifference = fullSize[0].CombinedDifference(fullSize[1], fullSize[2], differenceThreshold);
                if (fullSizeDifference != null)
                {
                    differenceBitmapCache[ImageDifferenceEnum.Combined] = fullSizeDifference;
                    return ImageDifferenceResultEnum.Success;
                }
            }

            WriteableBitmap unalteredBitmap = differenceBitmapCache[ImageDifferenceEnum.Unaltered].AsWriteable();
            differenceBitmapCache[ImageDifferenceEnum.Unaltered] = unalteredBitmap;

            // all three images are available, so calculate and cache difference
            BitmapSource differenceBitmap = unalteredBitmap.CombinedDifference(previousBitmap, nextBitmap, differenceThreshold);
            differenceBitmapCache[ImageDifferenceEnum.Combined] = differenceBitmap;
            return differenceBitmap != null ? ImageDifferenceResultEnum.Success : ImageDifferenceResultEnum.NotCalculable;
        }
        #endregion

        #region Public Methods - Move to File
        public sealed override bool TryMoveToFile(int fileIndex)
        {
            return TryMoveToFile(fileIndex, false, out _);
        }

        public bool TryMoveToFile(int fileIndex, bool forceUpdate, out bool newFileToDisplay)
        {
            long oldFileID = -1;
            if (Current != null)
            {
                oldFileID = Current.ID;
            }

            newFileToDisplay = false;
            if (base.TryMoveToFile(fileIndex) == false)
            {
                return false;
            }

            if (Current == null)
            {
                // Shouldn't happen
                TracePrint.NullException(nameof(Current));
                return false;
            }

            if (Current.ID != oldFileID || forceUpdate)
            {
                // A full-size image read for the image shown before is kept for a while in case the user flips back to it
                // (unless the images are being read again); one still being read is no longer needed
                ReleaseFullResolution(keepForLater: false == forceUpdate || ForceUpdateCurrentOnly);

                // if this is an image load it from cache or disk
                BitmapSource unalteredImage = null;
                if (Current.IsVideo == false)
                {
                    if (TryGetBitmap(Current, forceUpdate, out unalteredImage) == false)
                    {
                        return false;
                    }
                }
                // all moves are to display of unaltered images and invalidate any cached differences
                // it is assumed images on disk are not altered while Timelapse is running and hence unaltered bitmaps can safely be cached by their IDs
                ResetDifferenceState(unalteredImage);
                TryRestoreRecentFullResolution();
                newFileToDisplay = true;
            }
            return true;
        }
        #endregion

        #region  Public Methods - Invalidate Image in cache / Reset
        public bool TryInvalidate(long id)
        {
            if (Current?.ID == id)
            {
                Reset();
            }

            lock (mostRecentlyUsedIDs)
            {
                unalteredBitmapsByID.TryRemove(id, out _);
                readInfoByID.TryRemove(id, out _);
                recentFullResolutions.RemoveAll(recent => recent.ID == id);
                return mostRecentlyUsedIDs.TryRemove(id);
            }
        }

        // reset enumerator state but don't clear caches
        public override void Reset()
        {
            base.Reset();
            ResetDifferenceState(null);
            ReleaseFullResolution(keepForLater: false);
        }
        #endregion

        #region Public Methods - Full-size image (Limit image resolution)
        /// <summary>
        /// The current image at full size, if it was read at a reduced size: read in the background (from the bytes kept when it was read,
        /// so the file isn't read again), or the one already read. Null if it wasn't reduced, or the read failed or was skipped because
        /// another image was shown first. Call on the UI thread, and keep the result with TryKeepFullResolution.
        /// </summary>
        public Task<BitmapSource> GetCurrentFullResolutionAsync()
        {
            ImageRow current = Current;
            ImageReadInfo info = CurrentReadInfo;
            if (current == null || info == null || false == info.IsReduced)
            {
                return Task.FromResult<BitmapSource>(null);
            }
            long id = current.ID;
            if (CurrentFullResolution != null && currentFullResolutionID == id)
            {
                return Task.FromResult(CurrentFullResolution);
            }
            if (pendingFullResolution != null && pendingFullResolutionID == id)
            {
                return pendingFullResolution;
            }
            Interlocked.Exchange(ref latestFullResolutionRequestID, id);
            byte[] fileBytes = info.FileBytes;
            string filePath = current.GetFilePath(Database.RootPathToImages);
            Task<BitmapSource> read = fullResolutionReads.ContinueWith(
                _ => Interlocked.Read(ref latestFullResolutionRequestID) == id ? BitmapUtilities.GetFullResolutionBitmap(fileBytes, filePath) : null,
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            // The next read waits for this one to finish, but the chain keeps only a marker task, not this read: holding the read
            // would keep its full-size image (tens of MB) in memory after it's released (see ReleaseFullResolution)
            fullResolutionReads = read.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            pendingFullResolution = read;
            pendingFullResolutionID = id;
            return read;
        }

        // Keep a full-size image read by GetCurrentFullResolutionAsync, if it's still for the current image. Call on the UI thread.
        public bool TryKeepFullResolution(long id, BitmapSource bitmap)
        {
            if (bitmap == null || Current?.ID != id)
            {
                return false;
            }
            CurrentFullResolution = bitmap;
            currentFullResolutionID = id;
            return true;
        }

        // Whether the current image was read smaller than the main view now needs (e.g., after the window was enlarged)
        public bool IsCurrentReadTooSmall()
        {
            ImageReadInfo info = CurrentReadInfo;
            if (info == null || false == info.IsReduced)
            {
                return false;
            }
            int readWidth = ImageResolutionLimit.GetReadWidth(info.FullWidth, info.FullHeight);
            return (readWidth <= 0 ? info.FullWidth : readWidth) > info.ReadWidth;
        }

        // Whether the current image was read narrower than it's shown (it was reduced to less than the screen shows),
        // so it looks less sharp than the screen allows until it's read at full size
        public bool IsCurrentReadBelowDisplayedSize()
        {
            ImageReadInfo info = CurrentReadInfo;
            return info is { IsReduced: true } && info.ReadWidth < ImageResolutionLimit.GetDisplayedWidth(info.FullWidth, info.FullHeight);
        }

        // If the image just moved to had its full-size image read when shown recently, use it again (it's no longer kept as a recent one)
        private void TryRestoreRecentFullResolution()
        {
            if (Current == null)
            {
                return;
            }
            int index = recentFullResolutions.FindIndex(recent => recent.ID == Current.ID);
            if (index < 0)
            {
                return;
            }
            BitmapSource bitmap = recentFullResolutions[index].Bitmap;
            recentFullResolutions.RemoveAt(index);
            if (IsCurrentReduced)
            {
                TryKeepFullResolution(Current.ID, bitmap);
            }
        }

        // Whether the next difference should be calculated from full-size images: the option is on and the current image was read at a reduced size
        public bool IsFullSizeDifferencingWanted()
        {
            return ImageResolutionLimit.IsFullSizeDifferencing && IsCurrentReduced;
        }

        // Full-size differencing: the current image (index 0) and the images at the other rows, all read at full size in one pixel format.
        // The reads run in parallel (from the bytes kept when each was read, or from its file). The current image's full-size read is kept,
        // so it's also used by the magnifier and when the unaltered image is shown again. False if any can't be read. Call on the UI thread.
        private bool TryGetFullSizeImagesForDifferencing(out WriteableBitmap[] images, params int[] otherRows)
        {
            images = null;
            try
            {
                ImageRow current = Current;
                ImageReadInfo currentInfo = CurrentReadInfo;
                if (current == null || currentInfo == null)
                {
                    return false;
                }

                // The current image: the full-size one already read, or read it now
                BitmapSource currentFullSize = CurrentFullResolution != null && currentFullResolutionID == current.ID ? CurrentFullResolution : null;
                byte[] currentBytes = currentInfo.FileBytes;
                string currentPath = current.GetFilePath(Database.RootPathToImages);
                List<Func<BitmapSource>> reads = [currentFullSize != null ? () => currentFullSize : () => BitmapUtilities.GetFullResolutionBitmap(currentBytes, currentPath)];

                // The other images
                foreach (int row in otherRows)
                {
                    if (false == TryGetImage(row, out ImageRow file) || file.IsVideo)
                    {
                        return false;
                    }
                    TryGetReadInfo(file.ID, out ImageReadInfo info);
                    byte[] bytes = info?.FileBytes;
                    string path = file.GetFilePath(Database.RootPathToImages);
                    reads.Add(() => BitmapUtilities.GetFullResolutionBitmap(bytes, path));
                }

                Task<BitmapSource>[] tasks = new Task<BitmapSource>[reads.Count];
                for (int i = 0; i < reads.Count; i++)
                {
                    Func<BitmapSource> read = reads[i];
                    tasks[i] = Task.Run(read);
                }
                Task.WaitAll(tasks);

                if (currentFullSize == null && tasks[0].Result != null)
                {
                    TryKeepFullResolution(current.ID, tasks[0].Result);
                }

                Task<WriteableBitmap>[] conversions = new Task<WriteableBitmap>[tasks.Length];
                for (int i = 0; i < tasks.Length; i++)
                {
                    BitmapSource bitmap = tasks[i].Result;
                    conversions[i] = Task.Run(() => ToDifferencingFormat(bitmap));
                }
                Task.WaitAll(conversions);

                images = new WriteableBitmap[conversions.Length];
                for (int i = 0; i < conversions.Length; i++)
                {
                    images[i] = conversions[i].Result;
                    if (images[i] == null)
                    {
                        images = null;
                        return false;
                    }
                }
                return true;
            }
            catch (Exception exception)
            {
                TracePrint.CatchException(exception.Message);
                images = null;
                return false;
            }
        }

        // An image as a frozen 32-bit writeable bitmap, so images decoded different ways can be compared (differencing requires one format)
        private static WriteableBitmap ToDifferencingFormat(BitmapSource bitmap)
        {
            if (bitmap == null)
            {
                return null;
            }
            BitmapSource source = bitmap.Format == PixelFormats.Bgr32 ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0);
            WriteableBitmap writeable = new(source);
            writeable.Freeze();
            return writeable;
        }

        // Stop using the current image's full-size image: keep it with the recent ones if keepForLater (dropping the oldest),
        // otherwise drop it and the recent ones too
        private void ReleaseFullResolution(bool keepForLater)
        {
            if (false == keepForLater)
            {
                recentFullResolutions.Clear();
            }
            else if (CurrentFullResolution != null && currentFullResolutionID >= 0)
            {
                long id = currentFullResolutionID;
                recentFullResolutions.RemoveAll(recent => recent.ID == id);
                recentFullResolutions.Add((id, CurrentFullResolution));
                while (recentFullResolutions.Count > ImageResolutionLimit.RecentFullResolutionCount)
                {
                    recentFullResolutions.RemoveAt(0);
                }
            }
            CurrentFullResolution = null;
            currentFullResolutionID = -1;
            pendingFullResolution = null;
            pendingFullResolutionID = -1;
            Interlocked.Exchange(ref latestFullResolutionRequestID, -1);
        }
        #endregion

        #region Private - Cache
        // ORIGINAL VERSION, WITH UPDATE BELOW AS RECOMMENDED BY CA2008 and generated by Claude
        // Remove this block if the updated version works well
        //private void CacheBitmap(long id, BitmapSource bitmap)
        //{
        //    lock (mostRecentlyUsedIDs)
        //    {
        //        // cache the bitmap, replacing any existing bitmap with the one passed
        //        unalteredBitmapsByID.AddOrUpdate(id,
        //            newID =>
        //            {
        //                // if the bitmap cache is full make room for the incoming bitmap
        //                if (mostRecentlyUsedIDs.IsFull())
        //                {
        //                    if (mostRecentlyUsedIDs.TryGetLeastRecent(out long fileIDToRemove))
        //                    {
        //                        unalteredBitmapsByID.TryRemove(fileIDToRemove, out _);
        //                    }
        //                }

        //                // indicate to add the bitmap
        //                return bitmap;
        //            },
        //            (_, newBitmap) => newBitmap);
        //        mostRecentlyUsedIDs.SetMostRecent(id);
        //    }
        //}

        // Cache a bitmap read for the main view, together with how it was read (null if read at full size as always, or a video),
        // both under the lock so the two always describe the same read
        private void CacheBitmap(long id, BitmapSource bitmap, ImageReadInfo readInfo)
        {
            lock (mostRecentlyUsedIDs)
            {
                CacheBitmap(id, bitmap);
                if (readInfo != null)
                {
                    readInfoByID[id] = readInfo;
                }
                else
                {
                    readInfoByID.TryRemove(id, out _);
                }
            }
        }

        // Cache a bitmap, keeping any record of how it was read (e.g., the same image made writeable)
        private void CacheBitmap(long id, BitmapSource bitmap)
        {
            lock (mostRecentlyUsedIDs)
            {
                // Handle eviction first, outside of AddOrUpdate
                if (!unalteredBitmapsByID.ContainsKey(id) && mostRecentlyUsedIDs.IsFull())
                {
                    if (mostRecentlyUsedIDs.TryGetLeastRecent(out long fileIDToRemove))
                    {
                        unalteredBitmapsByID.TryRemove(fileIDToRemove, out _);
                        readInfoByID.TryRemove(fileIDToRemove, out _);
                    }
                }

                // Then add/update
                unalteredBitmapsByID.AddOrUpdate(id, _ => bitmap, (_, newBitmap) => newBitmap);
                mostRecentlyUsedIDs.SetMostRecent(id);
            }
        }
        #endregion

        #region Private Methods - ResetDifferences
        private void ResetDifferenceState(BitmapSource unalteredImage)
        {
            CurrentDifferenceState = ImageDifferenceEnum.Unaltered;
            differenceBitmapCache[ImageDifferenceEnum.Unaltered] = unalteredImage;
            differenceBitmapCache[ImageDifferenceEnum.Previous] = null;
            differenceBitmapCache[ImageDifferenceEnum.Next] = null;
            differenceBitmapCache[ImageDifferenceEnum.Combined] = null;
        }
        #endregion

        #region Private Methods - Reading an image for the main view (Limit image resolution)
        // Read an image for the main view: at the size the view needs if Limit image resolution is on, otherwise at full size as always.
        // readInfo says how it was read (null if read at full size as always, or a video; a zero-size record if it couldn't be read, so its
        // placeholder counts as current, see IsCachedReadCurrent, and isn't read again on every move past it); cache the two together
        // with CacheBitmap(id, bitmap, readInfo). Called on the UI thread and, for prefetches, on background threads.
        private BitmapSource LoadForMainView(ImageRow fileRow, out bool isCorruptOrMissing, out ImageReadInfo readInfo)
        {
            readInfo = null;
            if (fileRow.IsVideo)
            {
                return fileRow.LoadBitmap(Database.RootPathToImages, out isCorruptOrMissing);
            }
            BitmapSource bitmap = BitmapUtilities.GetBitmapForMainView(fileRow.GetFilePath(Database.RootPathToImages), out isCorruptOrMissing, out ImageReadInfo info);
            readInfo = isCorruptOrMissing ? MissingOrCorruptReadInfo : info;
            return bitmap;
        }

        // How the cached image with this ID was read, if it's recorded. Read under the cache's lock, where the record is written (see CacheBitmap).
        private bool TryGetReadInfo(long id, out ImageReadInfo info)
        {
            lock (mostRecentlyUsedIDs)
            {
                return readInfoByID.TryGetValue(id, out info);
            }
        }

        // How a missing or corrupt image's placeholder was 'read': zero size, so it's never reduced, and is current at any view size
        private static readonly ImageReadInfo MissingOrCorruptReadInfo = new(0, 0, 0, 0, 0, null);

        // A cached image, if there is one that can be used as read (see IsCachedReadCurrent). The image and how it was read are checked
        // under the cache's lock, as they're cached together (see CacheBitmap), so a prefetch can't replace them between the two checks.
        private bool TryGetUsableCachedBitmap(ImageRow fileRow, out BitmapSource bitmap)
        {
            lock (mostRecentlyUsedIDs)
            {
                if (unalteredBitmapsByID.TryGetValue(fileRow.ID, out bitmap) && IsCachedReadCurrent(fileRow))
                {
                    return true;
                }
                bitmap = null;
                return false;
            }
        }

        // Whether a cached image can be used as read: at full size when the limit is off; otherwise at least as wide as the view now
        // needs (which changes with the window's size, so a smaller window can still use images read for a larger one).
        // Changing the setting clears the cache, so images read under an older setting aren't kept. Videos are always read the same way.
        private bool IsCachedReadCurrent(ImageRow fileRow)
        {
            if (fileRow.IsVideo)
            {
                return true;
            }
            readInfoByID.TryGetValue(fileRow.ID, out ImageReadInfo info);
            if (false == ImageResolutionLimit.IsEnabled)
            {
                return info == null || false == info.IsReduced;
            }
            if (info == null)
            {
                return false;
            }
            int readWidth = ImageResolutionLimit.GetReadWidth(info.FullWidth, info.FullHeight);
            return info.ReadWidth >= (readWidth <= 0 ? info.FullWidth : readWidth);
        }


        // Whether the image at this row has the same size as stored as the current one. Images read at a reduced size can only be compared
        // with images of the same stored size, as images of different sizes could be reduced to the same size. True if either size is
        // unknown (e.g., read at full size as always), as differencing then checks the sizes itself.
        private bool HaveSameStoredSize(int fileRow)
        {
            if (Current == null || false == TryGetImage(fileRow, out ImageRow file)
                || false == TryGetReadInfo(Current.ID, out ImageReadInfo currentInfo)
                || false == TryGetReadInfo(file.ID, out ImageReadInfo otherInfo))
            {
                return true;
            }
            return currentInfo.FullWidth == otherInfo.FullWidth && currentInfo.FullHeight == otherInfo.FullHeight;
        }
        #endregion

        #region Private Methods - Try Get or Cache Bitmap / Image / Differences / Next / Previous etc
        private bool TryGetBitmap(ImageRow fileRow, out BitmapSource bitmap)
        {
            return TryGetBitmap(fileRow, false, out bitmap);
        }

        private bool TryGetBitmap(ImageRow fileRow, bool forceUpdate, out BitmapSource bitmap)
        {
            // Its in a try/catch because one user was getting a GenericKeyNotFoundException: The given kye was not present in the dictionary", 
            // invoked from 'System.Collections.Concurrent.ConcurrentDictionary;2.get_Item(TKey key) somewhere in here.
            // However, I could not replicate the error. So I am not sure if the catch actually works properly, especially if the
            // calling routines don't check the boolean return value
            try
            {
                if (forceUpdate)
                {
                    // Force update clears the caches, which in turn always forces synchronous loading of the requested bitmap 
                    // from disk as it cannot cached. This is necessary, in case (for example)  a 'missing' placeholder image was used and the image
                    // was later restored. If we don't clear the cache, the placeholder image would be used instead.
                    // (Unless only the current image needs reading again: see ForceUpdateCurrentOnly. Then the other cached images are kept,
                    // and any too small for the view are read again as they're shown.)
                    bool isCurrentOnly = ForceUpdateCurrentOnly;
                    ForceUpdateCurrentOnly = false;
                    bitmap = LoadForMainView(fileRow, out _, out ImageReadInfo readInfo);
                    if (false == isCurrentOnly)
                    {
                        lock (mostRecentlyUsedIDs)
                        {
                            prefetechesByID.Clear();
                            unalteredBitmapsByID.Clear();
                            readInfoByID.Clear();
                        }
                    }
                    CacheBitmap(fileRow.ID, bitmap, readInfo);
                    // Debug.Print("Loaded as forceUpdate " + fileRow.FileName);
                }
                else if (TryGetUsableCachedBitmap(fileRow, out bitmap))
                {
                    // There is a cached bitmap, so we are now using it (in out bitmap)
                }
                else
                {
                    // If the prefetched bitmap is still being processed, wait for it
                    if (prefetechesByID.TryGetValue(fileRow.ID, out Task prefetch))
                    {
                        // bitmap retrieval's already in progress, so wait for it to complete
                        prefetch.Wait();
                        // Use TryGetValue rather than the indexer: if the cache is at capacity a
                        // concurrent prefetch completing for another image can evict this entry
                        // between Wait() returning and the read, causing a KeyNotFoundException.
                        // Fall back to a synchronous load if the entry is no longer present.
                        if (false == TryGetUsableCachedBitmap(fileRow, out bitmap))
                        {
                            bitmap = LoadForMainView(fileRow, out bool isCorrupt, out ImageReadInfo readInfo);
                            if (false == isCorrupt)
                            {
                                CacheBitmap(fileRow.ID, bitmap, readInfo);
                            }
                        }
                    }
                    else
                    {
                        // No cached bitmaps are available.
                        // synchronously load the requested bitmap from disk as it isn't cached,
                        // doesn't have a prefetch running, and is needed right now by the caller
                        bitmap = LoadForMainView(fileRow, out bool isCorruptOrMissing, out ImageReadInfo readInfo);
                        if (isCorruptOrMissing == false)
                        {
                            CacheBitmap(fileRow.ID, bitmap, readInfo);
                        }
                    }
                }

                // Prefetch in the direction(s) currently enabled.
                // During rapid forward navigation the backward prefetch is suppressed (wasted I/O),
                // and during rapid backward navigation the forward prefetch is suppressed.
                // Both are re-enabled when navigation stops.
                // Usually one image ahead; several while navigating rapidly (the FilePlayer playing fast, or a held arrow key).
                // The nearest image is read at once; the further ones start once it has been read, so on a slow link
                // (e.g., a network drive) they don't share its bandwidth and delay the image needed next. On a fast drive
                // that read is short, so the further ones still decode alongside it.
                int aheadCount = Math.Clamp(PrefetchAheadCount, 1, ImageValues.BitmapCacheSize / 2);
                Task nearestForward = PrefetchForwardEnabled ? TryInitiateBitmapPrefetch(CurrentRow + 1, null) : null;
                Task nearestBackward = PrefetchBackwardEnabled ? TryInitiateBitmapPrefetch(CurrentRow - 1, null) : null;
                for (int ahead = 2; ahead <= aheadCount; ahead++)
                {
                    if (PrefetchForwardEnabled)
                    {
                        TryInitiateBitmapPrefetch(CurrentRow + ahead, nearestForward);  // Forward
                    }
                    if (PrefetchBackwardEnabled)
                    {
                        TryInitiateBitmapPrefetch(CurrentRow - ahead, nearestBackward);  // Backward
                    }
                }
                return true;
            }
            catch (ArgumentException e)
            {
                bitmap = null;
                TracePrint.PrintMessage(String.Format("TryGetBitmap ArgumentException failure in ImageCache: " + e.Message));
                // System.Windows.MessageBoxResult result = System.Windows.MessageBox.Show (e.Message);
                return false;
            }
            catch (KeyNotFoundException e)
            {
                bitmap = null;
                TracePrint.PrintMessage(String.Format("TryGetBitmap KeyNotFound Exception failure in ImageCache: " + e.Message));
                // System.Windows.MessageBoxResult result = System.Windows.MessageBox.Show (e.Message);
                return false;
            }
        }

        private bool TryGetBitmapAsWriteable(int fileRow, out WriteableBitmap bitmap)
        {
            if (TryGetImage(fileRow, out ImageRow file) == false)
            {
                bitmap = null;
                return false;
            }

            if (TryGetBitmap(file, out BitmapSource bitmapSource) == false)
            {
                bitmap = null;
                return false;
            }

            bitmap = bitmapSource.AsWriteable();
            CacheBitmap(file.ID, bitmap);
            return true;
        }

        private bool TryGetImage(int fileRow, out ImageRow file)
        {
            if (fileRow == CurrentRow)
            {
                file = Current;
                return true;
            }

            if (Database.IsFileRowInRange(fileRow) == false)
            {
                file = null;
                return false;
            }

            file = Database.FileTable[fileRow];
            return file.IsDisplayable(Database.RootPathToImages);
        }

        private bool TryGetNextBitmapAsWriteable(out WriteableBitmap nextBitmap)
        {
            return TryGetBitmapAsWriteable(CurrentRow + 1, out nextBitmap);
        }

        private bool TryGetPreviousBitmapAsWriteable(out WriteableBitmap previousBitmap)
        {
            return TryGetBitmapAsWriteable(CurrentRow - 1, out previousBitmap);
        }

        // Start reading the image at this row in the background, unless it's cached or already being read: at once, or once the
        // given task (the read of a nearer image) is done. Returns the read (a new one, or the one already running), or null if none is needed.
        private Task TryInitiateBitmapPrefetch(int fileIndex, Task after)
        {
            if (Database.IsFileRowInRange(fileIndex) == false)
            {
                return null;
            }

            ImageRow nextFile = Database.FileTable[fileIndex];
            if (TryGetUsableCachedBitmap(nextFile, out _))
            {
                return null;
            }
            if (prefetechesByID.TryGetValue(nextFile.ID, out Task running))
            {
                if (false == running.IsCompleted)
                {
                    return running;
                }
                // A finished read whose entry wasn't removed (it can finish before it's added): read it again, as it isn't cached
                prefetechesByID.TryRemove(nextFile.ID, out _);
            }

            void Read()
            {
                BitmapSource nextBitmap = LoadForMainView(nextFile, out _, out ImageReadInfo readInfo);
                CacheBitmap(nextFile.ID, nextBitmap, readInfo);
                prefetechesByID.TryRemove(nextFile.ID, out _);
            }
            Task prefetch = after == null || after.IsCompleted
                ? Task.Run(Read) // Task.Run rather than Task.Factory.StartNew (see CA2008)
                : after.ContinueWith(_ => Read(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            prefetechesByID.AddOrUpdate(nextFile.ID, prefetch, (_, newPrefetch) => newPrefetch);
            return prefetch;
        }
        #endregion
    }
}
