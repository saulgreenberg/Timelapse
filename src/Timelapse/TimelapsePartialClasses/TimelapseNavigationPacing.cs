using System;
using System.Diagnostics;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Pacing of rapid navigation (a held arrow key, or the FilePlayer): keeps images coming at an even rhythm.
    // On a slow drive, images read ahead can arrive in bursts: one takes a while, and the next is ready moments later. Shown as they
    // arrive, the quick one flashes past and looks skipped. So a running average of how long recent images took to show is kept, and the
    // next image isn't shown sooner than that after the last one, even if it's ready. On a fast drive the average is tiny, so nothing slows.
    public partial class TimelapseWindow
    {
        #region Private variables
        // How much the average follows each new image's time (higher follows faster)
        private const double PacingWeight = 0.3;

        // Kept conservative, so pacing evens out bursts without slowing navigation noticeably:
        // - no pacing unless images have recently been taking at least this long to show (so fast drives are never paced)
        private const double PacingMinimumAverageMilliseconds = 80;
        // - an image ready early waits at most this fraction of the recent average after the last one...
        private const double PacingFraction = 0.6;
        // - ...and never more than this
        private const double PacingMaximumWaitMilliseconds = 750;

        // The average time (ms) recent images took to show during the current rapid navigation, or 0 when it has just started
        private double pacingAverageMilliseconds;

        // When the last image was shown during the current rapid navigation
        private readonly Stopwatch pacingSinceLastShown = new();
        #endregion

        #region Pacing
        // Start afresh when rapid navigation starts or stops (a key press or release, or the FilePlayer starting or stopping)
        private void PacingReset()
        {
            pacingAverageMilliseconds = 0;
            pacingSinceLastShown.Reset();
        }

        // Whether the next image would come sooner after the last one than images have recently been taking, so it should wait
        private bool PacingIsTooSoon()
        {
            if (false == pacingSinceLastShown.IsRunning || pacingAverageMilliseconds < PacingMinimumAverageMilliseconds)
            {
                return false;
            }
            double wait = Math.Min(PacingFraction * pacingAverageMilliseconds, PacingMaximumWaitMilliseconds);
            return pacingSinceLastShown.Elapsed.TotalMilliseconds < wait;
        }

        // Show the next image during rapid navigation, timing how long it took (mostly waiting for it to be read) for the average
        private void PacingShow(Action show)
        {
            long started = Stopwatch.GetTimestamp();
            show();
            double milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            pacingAverageMilliseconds = pacingAverageMilliseconds <= 0
                ? milliseconds
                : (PacingWeight * milliseconds) + ((1 - PacingWeight) * pacingAverageMilliseconds);
            pacingSinceLastShown.Restart();
        }
        #endregion
    }
}
