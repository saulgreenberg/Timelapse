using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Timelapse.Util
{
    /// <summary>
    /// Estimates the progress of an operation that reads a known amount of data roughly once (e.g., SQLite's integrity check, which
    /// reads every page of the database file), from how many bytes this process has read since it started, as counted by Windows
    /// (GetProcessIoCounters, which includes reads served from the file cache and reads over the network). Reading the count costs
    /// microseconds, and the operation itself isn't touched, so it doesn't slow the operation down. It's an estimate: other reads by
    /// this process at the same time also count, and an operation may read some parts more slowly than others.
    /// </summary>
    public sealed class ReadProgressEstimate
    {
        #region Windows' read count
        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters lpIoCounters);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        // The bytes this process has read so far, or null if Windows can't say
        private static ulong? BytesReadSoFar()
        {
            try
            {
                return GetProcessIoCounters(GetCurrentProcess(), out IoCounters counters) ? counters.ReadTransferCount : null;
            }
            catch
            {
                return null;
            }
        }
        #endregion

        #region Estimating
        // Wait for this much progress and time before estimating the time left, so early guesses (often wild) aren't shown
        private const double MinimumFractionForTimeLeft = 0.03;
        private static readonly TimeSpan MinimumElapsedForTimeLeft = TimeSpan.FromSeconds(2);

        private readonly long totalBytes;
        private readonly ulong? bytesReadAtStart;
        private readonly Stopwatch stopwatch = Stopwatch.StartNew();

        /// <summary>
        /// Start estimating an operation that will read about totalBytes
        /// </summary>
        public ReadProgressEstimate(long totalBytes)
        {
            this.totalBytes = totalBytes;
            bytesReadAtStart = BytesReadSoFar();
        }

        /// <summary>
        /// False if the progress can't be estimated (Windows can't give the count, or there's nothing to read): show an indeterminate bar instead
        /// </summary>
        public bool CanEstimate => bytesReadAtStart != null && totalBytes > 0;

        /// <summary>
        /// The estimated progress so far, from 0 to 0.99 (it never claims to be done, as the operation may still be finishing),
        /// and the estimated time left (null until there's enough to go on). Fraction is 0 if it can't be estimated.
        /// </summary>
        public (double Fraction, TimeSpan? TimeLeft) Sample()
        {
            ulong? now = BytesReadSoFar();
            if (false == CanEstimate || now == null)
            {
                return (0, null);
            }
            double fraction = Math.Clamp((now.Value - bytesReadAtStart.Value) / (double)totalBytes, 0, 0.99);
            TimeSpan elapsed = stopwatch.Elapsed;
            if (fraction < MinimumFractionForTimeLeft || elapsed < MinimumElapsedForTimeLeft)
            {
                return (fraction, null);
            }
            // At the average rate so far, which is steadier than the recent rate
            return (fraction, TimeSpan.FromSeconds(elapsed.TotalSeconds * (1 - fraction) / fraction));
        }

        /// <summary>
        /// A time left in words, e.g., "about 1 min 10 s left" or "about 40 s left"
        /// </summary>
        public static string Describe(TimeSpan timeLeft)
        {
            int seconds = (int)Math.Round(timeLeft.TotalSeconds);
            if (seconds < 5)
            {
                return "almost done";
            }
            // To the nearest 5 s under a minute (so it doesn't flicker); 58 s becomes "about 1 min", not "about 60 s"
            int roundedSeconds = Math.Max(5, (int)Math.Round(seconds / 5.0) * 5);
            if (roundedSeconds < 60)
            {
                return $"about {roundedSeconds} s left";
            }
            seconds = Math.Max(seconds, 60);
            int minutes = seconds / 60;
            int remainder = (int)Math.Round(seconds % 60 / 10.0) * 10;
            if (remainder == 60)
            {
                minutes++;
                remainder = 0;
            }
            return remainder == 0 ? $"about {minutes} min left" : $"about {minutes} min {remainder} s left";
        }
        #endregion
    }
}
