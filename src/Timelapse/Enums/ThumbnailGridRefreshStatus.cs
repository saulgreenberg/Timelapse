namespace Timelapse.Enums
{
    /// <summary>
    /// Return values for ThumbnailGrid Refresh invocations
    /// </summary>
    public enum ThumbnailGridRefreshStatus
    {
        Ok,
        Aborted,
        NotEnoughSpaceForEvenOneCell,
        AtMaximumZoomLevel,
        AtZeroZoomLevel,
        AnimatingToHome // leaving: the home thumbnail is growing into the single image (see ThumbnailGridVirtualized.TryStartHomeGrowAnimation)
    }
}
