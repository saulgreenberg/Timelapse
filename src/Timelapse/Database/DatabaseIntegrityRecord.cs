using System;
using System.Collections.Concurrent;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Timelapse.Constant;
using Timelapse.DebuggingSupport;

namespace Timelapse.Database
{
    /// <summary>
    /// Lets the open of an image set skip the .ddb's integrity check (PRAGMA quick_check) when the file is exactly as Timelapse left it
    /// at its last clean close. The check reads the whole file, which takes from about a second (warm, local) to well over a minute
    /// (large files on network drives), so skipping it when it can't find anything new saves real time.
    ///
    /// How it works:
    /// - SQLite adds exactly 1 to the file change counter in the header (bytes 24-27) for every save in rollback-journal mode
    ///   (Timelapse's mode); reads, empty transactions and saves that change nothing leave it alone (verified 2026-12-22).
    /// - At a clean close, the last save writes a record into ImageSetTable's IntegrityCheck column (JSON) holding the counter the file
    ///   will have once that save is done (current + 1), when a full check last passed, and where the file was (its full path).
    /// - At the next open, if the header's counter equals the record's, nothing has saved to the file since, so the check is skipped.
    ///   Any doubt means a full check: an unreadable header, WAL mode, a journal beside the file (a crash or an unplugged drive during a
    ///   save), a file size that doesn't match the header's page count (e.g., a truncated copy), a missing or unreadable record, an
    ///   unknown record version, a last full check more than 30 days ago, or the file being somewhere else than recorded. The last
    ///   means a copied or moved image set (a bad copy can keep the file's size and header) gets one full check in its new place;
    ///   a USB drive that comes back with a different letter also gets one.
    /// - Older versions of Timelapse ignore the column; any save they make moves the counter past the record, so the next open checks.
    /// - The record is about the file's integrity, not the user's data, so it's also written when Timelapse is in view-only mode.
    ///   If it can't be written (e.g., a read-only file), the next open just does the full check.
    /// Skipping is silent: nothing is shown to the user.
    /// </summary>
    public static class DatabaseIntegrityRecord
    {
        #region Constants
        private const int RecordVersion = 1;
        private static readonly TimeSpan FullCheckInterval = TimeSpan.FromDays(30);

        // JSON property names in the record
        private const string VersionKey = "v";
        private const string ChangeCounterKey = "changeCounter";
        private const string LastFullCheckKey = "lastFullCheck";
        private const string PathKey = "path";

        // SQLite header offsets (https://www.sqlite.org/fileformat.html)
        private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();
        private const int PageSizeOffset = 16;          // 2 bytes; 1 means 65536
        private const int WriteVersionOffset = 18;      // 1 = rollback journal, 2 = WAL
        private const int ReadVersionOffset = 19;
        private const byte WalVersion = 2;
        private const int ChangeCounterOffset = 24;     // 4 bytes, big-endian
        private const int PageCountOffset = 28;         // 4 bytes; valid only if VersionValidForOffset equals the change counter
        private const int VersionValidForOffset = 92;
        #endregion

        #region Private variables
        // When a full check of a .ddb passed during this run of Timelapse, by full path, so a clean close can record it
        private static readonly ConcurrentDictionary<string, DateTime> fullChecksPassedUtc = new(StringComparer.OrdinalIgnoreCase);
        #endregion

        #region Public methods
        /// <summary>
        /// At open, before the .ddb's integrity check: true if the check can be skipped, as the file is exactly as Timelapse left it at
        /// its last clean close and a full check passed within the last 30 days. Only reads; never changes the file.
        /// </summary>
        public static bool CanSkipFullCheck(string ddbPath)
        {
            string key = KeyFor(ddbPath);
            if (key == null)
            {
                return false;
            }
            // Forget a check from an earlier open of this path (the file may since have been replaced); this open decides afresh
            fullChecksPassedUtc.TryRemove(key, out _);
            try
            {
                if (false == TryReadHeaderCounter(ddbPath, out uint counter, out string why))
                {
                    return Decide(false, ddbPath, why);
                }
                if (false == TryReadRecord(ddbPath, out long recordedCounter, out DateTime? lastFullCheckUtc, out string recordedPath, out why))
                {
                    return Decide(false, ddbPath, why);
                }
                if (false == string.Equals(recordedPath, key, StringComparison.OrdinalIgnoreCase))
                {
                    return Decide(false, ddbPath, $"the file was elsewhere when Timelapse last closed it ('{recordedPath}'), e.g., copied or moved");
                }
                if (recordedCounter != counter)
                {
                    return Decide(false, ddbPath, $"the file has changed since Timelapse closed it (change counter {counter}, recorded {recordedCounter})");
                }
                if (lastFullCheckUtc == null)
                {
                    return Decide(false, ddbPath, "no full check is recorded");
                }
                DateTime now = DateTime.UtcNow;
                if (lastFullCheckUtc.Value > now.AddDays(1))
                {
                    return Decide(false, ddbPath, $"the last full check is recorded in the future ({lastFullCheckUtc.Value:u}), e.g., after a clock change");
                }
                if (now - lastFullCheckUtc.Value > FullCheckInterval)
                {
                    return Decide(false, ddbPath, $"the last full check was more than {FullCheckInterval.TotalDays:0} days ago ({lastFullCheckUtc.Value:u})");
                }
                return Decide(true, ddbPath, $"unchanged since Timelapse closed it; last full check {lastFullCheckUtc.Value:u}");
            }
            catch (Exception ex)
            {
                return Decide(false, ddbPath, $"it couldn't be decided ({ex.Message})");
            }
        }

        /// <summary>
        /// At open, when there's no .ddb yet (it's about to be created, e.g., loading images for the first time): forget any check
        /// remembered from an earlier open of this path, so the new file's close can't claim it was checked.
        /// </summary>
        public static void Forget(string ddbPath)
        {
            string key = KeyFor(ddbPath);
            if (key != null)
            {
                fullChecksPassedUtc.TryRemove(key, out _);
            }
        }

        /// <summary>
        /// At open, after the .ddb's integrity check passed: remember when, so the clean close can record it.
        /// </summary>
        public static void FullCheckPassed(string ddbPath)
        {
            string key = KeyFor(ddbPath);
            if (key != null)
            {
                fullChecksPassedUtc[key] = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// At a clean close, as the very last save to the .ddb: write the record, so the next open can skip the integrity check if
        /// nothing changes the file in between. Any later save just makes the next open do the full check (safe, but slower).
        /// Never throws, and never shows anything: if the record can't be written, the next open does the full check.
        /// </summary>
        public static void WriteOnCleanClose(string ddbPath)
        {
            try
            {
                string key = KeyFor(ddbPath);
                if (key == null || false == System.IO.File.Exists(ddbPath))
                {
                    return;
                }
                // Don't write over a save that's under way or was interrupted, or in WAL mode (where the counter isn't reliable)
                if (false == TryReadHeaderCounter(ddbPath, out uint counterNow, out string why))
                {
                    TracePrint.PrintMessage($"DatabaseIntegrityRecord: no record written for '{ddbPath}': {why}.");
                    return;
                }

                using SQLiteConnection connection = OpenConnection(ddbPath, readOnly: false);

                // The last full check: this session's if it ran, otherwise the one already recorded. If neither is known (e.g., a
                // database created in this session), no record is written (nor the column added), so the next open does the full check.
                // This session's check is used once only: forgotten here, so a later session at this path can't claim it.
                fullChecksPassedUtc.TryRemove(key, out DateTime sessionCheckUtc);
                DateTime? recordedCheckUtc = ParseRecord(ReadRecordJson(connection), out long recordedCounter, out string recordedPath, out bool recordIsValid);
                DateTime? lastFullCheckUtc = sessionCheckUtc != default ? sessionCheckUtc : recordedCheckUtc;
                if (lastFullCheckUtc == null)
                {
                    TracePrint.PrintMessage($"DatabaseIntegrityRecord: no record written for '{ddbPath}': no full check is known.");
                    return;
                }

                // Nothing saved this session and no new full check: the record already describes the file, so leave the file untouched
                // (e.g., after just looking through the images), rather than changing it, and its date, for no reason
                if (recordIsValid && recordedCounter == counterNow && sessionCheckUtc == default
                    && string.Equals(recordedPath, key, StringComparison.OrdinalIgnoreCase))
                {
                    TracePrint.PrintMessage($"DatabaseIntegrityRecord: record for '{ddbPath}' is already up to date; nothing written.");
                    return;
                }

                // Add the column if needed. That is a save of its own, so it's done before the counter is read below.
                if (false == HasRecordColumn(connection))
                {
                    using SQLiteCommand alter = new($"ALTER TABLE {DBTables.ImageSet} ADD COLUMN {DatabaseColumn.IntegrityCheck} TEXT DEFAULT ''", connection);
                    alter.ExecuteNonQuery();
                }

                // BEGIN IMMEDIATE takes the write lock now, so no other save can come between reading the counter and writing the record
                using (SQLiteCommand begin = new("BEGIN IMMEDIATE", connection))
                {
                    begin.ExecuteNonQuery();
                }
                bool committed = false;
                try
                {
                    if (false == TryReadHeaderCounter(ddbPath, out uint counter, out why))
                    {
                        TracePrint.PrintMessage($"DatabaseIntegrityRecord: no record written for '{ddbPath}': {why}.");
                        return;
                    }

                    // This save adds 1 to the counter, so the record holds the counter as it will be once the save is done
                    long expectedCounter = (counter + 1L) & 0xFFFFFFFFL;
                    string record = new JObject
                    {
                        [VersionKey] = RecordVersion,
                        [ChangeCounterKey] = expectedCounter,
                        [LastFullCheckKey] = lastFullCheckUtc.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                        [PathKey] = key,
                    }.ToString(Formatting.None);
                    using (SQLiteCommand update = new($"UPDATE {DBTables.ImageSet} SET {DatabaseColumn.IntegrityCheck} = @record WHERE {DatabaseColumn.ID} = {DatabaseValues.ImageSetRowID}", connection))
                    {
                        update.Parameters.AddWithValue("@record", record);
                        update.ExecuteNonQuery();
                    }
                    using (SQLiteCommand commit = new("COMMIT", connection))
                    {
                        commit.ExecuteNonQuery();
                    }
                    committed = true;

                    // Check the prediction (for diagnosis only: a mismatch just means the next open does the full check)
                    bool matched = TryReadHeaderCounter(ddbPath, out uint after, out _) && after == expectedCounter;
                    TracePrint.PrintMessage(matched
                        ? $"DatabaseIntegrityRecord: record written for '{ddbPath}' (change counter {expectedCounter}, last full check {lastFullCheckUtc.Value:u})."
                        : $"DatabaseIntegrityRecord: record written for '{ddbPath}', but the change counter is {after} rather than {expectedCounter}, so the next open will do the full check.");
                }
                finally
                {
                    if (false == committed)
                    {
                        try
                        {
                            using SQLiteCommand rollback = new("ROLLBACK", connection);
                            rollback.ExecuteNonQuery();
                        }
                        catch
                        {
                            // Nothing was written, or the connection is unusable; either way there's nothing more to do
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // E.g., a read-only file or a locked database: the next open does the full check
                TracePrint.PrintMessage($"DatabaseIntegrityRecord: no record written for '{ddbPath}': {ex.Message}");
            }
        }
        #endregion

        #region Private methods
        private static bool Decide(bool skip, string ddbPath, string why)
        {
            TracePrint.PrintMessage($"DatabaseIntegrityRecord: integrity check of '{ddbPath}' {(skip ? "skipped" : "will run")}: {why}.");
            return skip;
        }

        private static string KeyFor(string ddbPath)
        {
            if (string.IsNullOrWhiteSpace(ddbPath))
            {
                return null;
            }
            try
            {
                return Path.GetFullPath(ddbPath);
            }
            catch
            {
                return null;
            }
        }

        // The header's change counter, if the file can be trusted to show every save in it: an SQLite file in rollback-journal mode,
        // with no journal beside it, whose size matches the page count in its header
        private static bool TryReadHeaderCounter(string ddbPath, out uint counter, out string why)
        {
            counter = 0;
            if (DatabaseFilesUnchangedCheck.HasJournal(ddbPath))
            {
                why = "a journal file is beside it (a save was under way or interrupted)";
                return false;
            }
            if (false == DatabaseFilesUnchangedCheck.TryReadHeader(ddbPath, out byte[] header))
            {
                why = "its header couldn't be read";
                return false;
            }
            if (false == header.Take(SqliteMagic.Length).SequenceEqual(SqliteMagic))
            {
                why = "it isn't an SQLite database";
                return false;
            }
            if (header[WriteVersionOffset] == WalVersion || header[ReadVersionOffset] == WalVersion)
            {
                why = "it's in WAL mode, where saves needn't change the header";
                return false;
            }
            counter = ReadUInt32(header, ChangeCounterOffset);
            uint pageCount = ReadUInt32(header, PageCountOffset);
            uint versionValidFor = ReadUInt32(header, VersionValidForOffset);
            int pageSize = header[PageSizeOffset] << 8 | header[PageSizeOffset + 1];
            if (pageSize == 1)
            {
                pageSize = 65536;
            }
            if (versionValidFor != counter)
            {
                why = "its header's page count isn't valid";
                return false;
            }
            long expectedSize = (long)pageCount * pageSize;
            long actualSize = new FileInfo(ddbPath).Length;
            if (expectedSize != actualSize)
            {
                why = $"its size ({actualSize:N0} bytes) doesn't match its header ({expectedSize:N0} bytes), e.g., a truncated copy";
                return false;
            }
            why = null;
            return true;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3]);
        }

        // The record, read on a read-only connection of its own, so a problem reading it (e.g., a damaged file) just means a full
        // check, which then reports the problem as usual, rather than raising Timelapse's database error handling here
        private static bool TryReadRecord(string ddbPath, out long recordedCounter, out DateTime? lastFullCheckUtc, out string recordedPath, out string why)
        {
            recordedCounter = -1;
            lastFullCheckUtc = null;
            recordedPath = null;
            using SQLiteConnection connection = OpenConnection(ddbPath, readOnly: true);
            if (false == HasRecordColumn(connection))
            {
                why = "it has no integrity record yet";
                return false;
            }
            lastFullCheckUtc = ParseRecord(ReadRecordJson(connection), out recordedCounter, out recordedPath, out bool isValid);
            if (false == isValid)
            {
                why = "its integrity record is empty, unreadable or of an unknown version";
                return false;
            }
            why = null;
            return true;
        }

        private static SQLiteConnection OpenConnection(string ddbPath, bool readOnly)
        {
            SQLiteConnectionStringBuilder builder = new()
            {
                DataSource = ddbPath,
                ReadOnly = readOnly,
                FailIfMissing = true,
                DefaultTimeout = 2,     // seconds to wait if the database is locked, rather than the default 30
            };
            // Created through SQLiteWrapper, as all connections are, so the SQLite Console can show its statements
            SQLiteConnection connection = SQLiteWrapper.GetNewSqliteConnection(builder.ConnectionString);
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static bool HasRecordColumn(SQLiteConnection connection)
        {
            using SQLiteCommand command = new($"SELECT COUNT(*) FROM pragma_table_info('{DBTables.ImageSet}') WHERE name = '{DatabaseColumn.IntegrityCheck}'", connection);
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }

        private static string ReadRecordJson(SQLiteConnection connection)
        {
            if (false == HasRecordColumn(connection))
            {
                return null;
            }
            using SQLiteCommand command = new($"SELECT {DatabaseColumn.IntegrityCheck} FROM {DBTables.ImageSet} WHERE {DatabaseColumn.ID} = {DatabaseValues.ImageSetRowID}", connection);
            return command.ExecuteScalar() as string;
        }

        // The record's last full check (UTC), its change counter, and where the file was; isValid is false if the record is missing,
        // unreadable, of an unknown version, or lacks any of those (so a record without a path means a full check)
        private static DateTime? ParseRecord(string json, out long changeCounter, out string path, out bool isValid)
        {
            changeCounter = -1;
            path = null;
            isValid = false;
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            try
            {
                // Dates are kept as text: otherwise Newtonsoft turns them into DateTimes and back into text in its own format
                using JsonTextReader reader = new(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
                JObject record = JObject.Load(reader);
                if (record.Value<int?>(VersionKey) != RecordVersion)
                {
                    return null;
                }
                long? counter = record.Value<long?>(ChangeCounterKey);
                string lastFullCheck = record.Value<string>(LastFullCheckKey);
                string recordedPath = record.Value<string>(PathKey);
                if (counter == null || string.IsNullOrWhiteSpace(recordedPath) || false == DateTime.TryParse(lastFullCheck, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime lastFullCheckUtc))
                {
                    return null;
                }
                changeCounter = counter.Value;
                path = recordedPath;
                isValid = true;
                return DateTime.SpecifyKind(lastFullCheckUtc, DateTimeKind.Utc);
            }
            catch (Exception)
            {
                // Not JSON, or a value of the wrong type (e.g., a version that isn't a number): treated as no record
                return null;
            }
        }
        #endregion
    }
}
