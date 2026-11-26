using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Timelapse.DebuggingSupport
{
    /// <summary>
    /// Temporary timing instrumentation for the undo work (see UndoPlan.md, step P1.0).
    /// Measures routine data-entry operations so their speed can be compared before and after undo is added.
    /// It does nothing unless the environment variable TIMELAPSE_UNDO_TIMING is set to 1 when Timelapse starts.
    /// When on, each measurement is added as a line to %TEMP%\TimelapseUndoTiming.csv.
    /// Lines are queued and written on a background thread, so writing the file doesn't add to what is measured.
    /// Usage: long start = UndoTiming.Start(); ... UndoTiming.Stop(start, "Operation", fileCount);
    /// </summary>
    public static class UndoTiming
    {
        public static readonly bool IsEnabled = Environment.GetEnvironmentVariable("TIMELAPSE_UNDO_TIMING") == "1";

        // Labels the run in each line (e.g., baseline, undo on, undo off), from the TIMELAPSE_UNDO environment variable
        private static readonly string RunLabel = Environment.GetEnvironmentVariable("TIMELAPSE_UNDO") is { Length: > 0 } undo ? $"undo={undo}" : "baseline";

        private static readonly BlockingCollection<string> Lines = [];
        private static readonly string FilePath = Path.Combine(Path.GetTempPath(), "TimelapseUndoTiming.csv");

        static UndoTiming()
        {
            if (!IsEnabled)
            {
                return;
            }
            Thread writer = new(WriteLines) { IsBackground = true, Name = "UndoTiming writer" };
            writer.Start();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Lines.CompleteAdding();
        }

        // Returns a starting timestamp, or 0 when timing is off
        public static long Start()
        {
            return IsEnabled ? Stopwatch.GetTimestamp() : 0;
        }

        // Records the time since start for the given operation and number of files it affected
        public static void Stop(long start, string operation, int fileCount = 1)
        {
            if (!IsEnabled || start == 0)
            {
                return;
            }
            double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            double managedMB = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            Lines.TryAdd(string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{RunLabel},{operation},{fileCount},{milliseconds:F3},{managedMB:F1}"));
        }

        // Records a note (with no time) in the log, e.g., what the undo history recorded.
        // Commas and line breaks in the text are replaced, so the line stays one CSV row.
        public static void Note(string text, int count = 0)
        {
            if (!IsEnabled)
            {
                return;
            }
            string clean = (text ?? string.Empty).Replace(',', ';').Replace('\r', ' ').Replace('\n', ' ');
            double managedMB = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            Lines.TryAdd(string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{RunLabel},{clean},{count},0,{managedMB:F1}"));
        }

        private static void WriteLines()
        {
            try
            {
                bool isNewFile = !File.Exists(FilePath);
                using StreamWriter writer = new(FilePath, append: true);
                if (isNewFile)
                {
                    writer.WriteLine("Time,Run,Operation,Files,Milliseconds,ManagedMB");
                }
                writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{RunLabel},Session start,0,0,0");
                foreach (string line in Lines.GetConsumingEnumerable())
                {
                    writer.WriteLine(line);
                    if (Lines.Count == 0)
                    {
                        writer.Flush();
                    }
                }
            }
            catch (Exception exception)
            {
                // Timing is for testing only, so a problem writing the file must never affect Timelapse
                TracePrint.PrintMessage($"UndoTiming could not write {FilePath}: {exception.Message}");
            }
        }
    }
}
