using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Timelapse.DebuggingSupport;

namespace Timelapse.Database
{
    /// <summary>
    /// Tells whether SQLite database files (e.g., an image set's .tdb and .ddb) are still exactly as they were when first recorded,
    /// so that an operation such as opening an image set can be cancelled only while it hasn't modified them.
    /// It looks at the files themselves rather than at which code ran, so a write is noticed whatever made it:
    /// - SQLite rewrites a database file's 100-byte header whenever it commits a change in rollback-journal mode (Timelapse's mode),
    ///   at the least its file change counter (bytes 24-27). A different header means the file was modified.
    /// - A -journal or -wal file beside a database means a write is under way or was interrupted, so it counts as modified too.
    /// - In WAL mode a committed change needn't touch the header, so the check isn't reliable: a file in WAL mode, or one whose header
    ///   can't be read, makes the check report "modified" from the start.
    /// Once a check finds a change, it keeps reporting "modified" (it never goes back), so a caller can't act on an unchanged result
    /// after an earlier change. Changes made elsewhere (e.g., by another person on a shared drive) also count, which is conservative.
    /// Cost: each check opens each file (shared, read only), reads 100 bytes and looks for the journal files; well under 1 ms locally.
    /// </summary>
    public sealed class DatabaseFilesUnchangedCheck
    {
        #region Constants
        private const int HeaderLength = 100;
        private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();
        private const int WriteVersionOffset = 18;     // 1 = rollback journal (legacy), 2 = WAL
        private const int ReadVersionOffset = 19;
        private const byte WalVersion = 2;
        #endregion

        #region Private variables
        private readonly Dictionary<string, byte[]> headersByPath = new(StringComparer.OrdinalIgnoreCase);
        private bool isModified;
        #endregion

        #region Public methods
        /// <summary>
        /// Record a database file as it is now, so later checks compare against this. Call before anything can write to it.
        /// If it can't be recorded reliably (missing, not an SQLite file, in WAL mode, a journal beside it, or unreadable),
        /// the check reports "modified" from then on.
        /// </summary>
        public void Record(string databasePath)
        {
            if (isModified)
            {
                return;
            }
            if (string.IsNullOrEmpty(databasePath) || HasJournal(databasePath) || false == TryReadHeader(databasePath, out byte[] header))
            {
                SetModified($"'{databasePath}' couldn't be recorded reliably");
                return;
            }
            if (false == header.Take(SqliteMagic.Length).SequenceEqual(SqliteMagic))
            {
                SetModified($"'{databasePath}' isn't an SQLite database");
                return;
            }
            if (header[WriteVersionOffset] == WalVersion || header[ReadVersionOffset] == WalVersion)
            {
                SetModified($"'{databasePath}' is in WAL mode, where changes needn't alter its header");
                return;
            }
            headersByPath[databasePath] = header;
        }

        /// <summary>
        /// True only if every recorded file is still exactly as recorded: the same header, no journal beside it, and no earlier
        /// check found a change. False if nothing was recorded.
        /// </summary>
        public bool IsUnchanged()
        {
            if (isModified)
            {
                return false;
            }
            if (headersByPath.Count == 0)
            {
                SetModified("nothing was recorded");
                return false;
            }
            foreach (KeyValuePair<string, byte[]> recorded in headersByPath)
            {
                if (HasJournal(recorded.Key) || false == TryReadHeader(recorded.Key, out byte[] header) || false == header.SequenceEqual(recorded.Value))
                {
                    SetModified($"'{recorded.Key}' has changed since it was recorded");
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Report "modified" from now on, e.g., after a step changed files on disk outside the databases.
        /// </summary>
        public void MarkModified(string why)
        {
            SetModified(why);
        }
        #endregion

        #region Private methods
        private void SetModified(string why)
        {
            if (false == isModified)
            {
                isModified = true;
                TracePrint.PrintMessage($"DatabaseFilesUnchangedCheck: treated as modified from now on: {why}.");
            }
        }

        // Also used by DatabaseIntegrityRecord
        internal static bool HasJournal(string databasePath)
        {
            try
            {
                return File.Exists(databasePath + "-journal") || File.Exists(databasePath + "-wal");
            }
            catch
            {
                // Can't tell, so assume the worst
                return true;
            }
        }

        // The file's first 100 bytes, read without blocking or disturbing SQLite (shared read; others may read, write or delete).
        // Also used by DatabaseIntegrityRecord.
        internal static bool TryReadHeader(string databasePath, out byte[] header)
        {
            header = null;
            try
            {
                using FileStream stream = new(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] buffer = new byte[HeaderLength];
                int total = 0;
                while (total < HeaderLength)
                {
                    int read = stream.Read(buffer, total, HeaderLength - total);
                    if (read == 0)
                    {
                        return false;
                    }
                    total += read;
                }
                header = buffer;
                return true;
            }
            catch
            {
                return false;
            }
        }
        #endregion
    }
}
