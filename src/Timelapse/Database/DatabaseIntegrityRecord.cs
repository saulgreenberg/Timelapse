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
    /// at its last clean close, and says why the check is needed when it isn't skipped. The check reads the whole file, which takes from
    /// about a second (warm, local) to well over a minute (large files on network drives).
    ///
    /// How it works:
    /// - SQLite adds exactly 1 to the file change counter in the header (bytes 24-27) for every save in rollback-journal mode
    ///   (Timelapse's mode); reads, empty transactions and saves that change nothing leave it alone (verified 2026-12-22).
    /// - At a clean close, the last save writes a record into ImageSetTable's IntegrityCheck column (JSON) holding the counter the file
    ///   will have once that save is done (current + 1), when a full check last passed, where the file was (its full path, kept for
    ///   diagnosis only), and whether a check is still pending (it was needed this session, but the user skipped it) and why.
    /// - At the next open (DecideCheck), the check is:
    ///   - not needed (skipped silently) if the file's contents are exactly as recorded: same counter, no journal beside it, its size
    ///     matching its header, no check pending, and a full check passed within the last 30 days;
    ///   - needed because of a possible issue: the file changed since Timelapse closed it (a crash, another program, or an older
    ///     Timelapse, which doesn't update the record), a journal is beside it (a save was interrupted), its size doesn't match its
    ///     header (e.g., an incomplete copy), the record can't be read, or a check skipped earlier for one of these reasons;
    ///   - needed routinely: no record yet (e.g., the first open with this version of Timelapse), or the last full check was more than
    ///     30 days ago (to catch damage while the file sits on the drive), or a routine check skipped earlier.
    /// - Where the file is doesn't matter: a moved or copied file is treated like the original. Moves and copies are deliberate and
    ///   common (e.g., a USB drive that comes back with another letter, or copying the .ddb to a local drive and back, as some ways of
    ///   working recommend), and rarely damage the file: an incomplete copy is caught by its size, and anything else by the routine check.
    /// - A skipped check is remembered as pending, so the next open asks again: it is never treated as passed.
    /// - Older versions of Timelapse ignore the column; any save they make moves the counter past the record.
    /// - The record is about the file's integrity, not the user's data, so it's also written when Timelapse is in view-only mode.
    ///   If it can't be written (e.g., a read-only file), the next open just does the check.
    /// </summary>
    public static class DatabaseIntegrityRecord
    {
        #region Public types
        /// <summary>
        /// Whether, and why, the .ddb's integrity check is needed when an image set opens
        /// </summary>
        public enum CheckNeed
        {
            None,               // the file is exactly as Timelapse left it: skip the check silently
            Routine,            // no record yet, the last full check was over 30 days ago, or a routine check is pending
            PossibleIssue,      // the file changed since Timelapse closed it, or something else looks wrong (see above)
            Damaged             // SQLite itself says the file is damaged or isn't a database: no check needed, it can't be opened
        }

        /// <summary>
        /// Whether a .tdb or .ddb file can be read at all (see ProbeReadable)
        /// </summary>
        public enum Readability
        {
            Readable,           // its basic structure reads, or what went wrong is left to the usual handling
            Damaged,            // SQLite says it is damaged (corrupt) or isn't a database
            InUse,              // another program kept it locked
            Unreachable         // it couldn't be opened or read (e.g., a network or drive problem)
        }
        #endregion

        #region Constants
        private const int RecordVersion = 1;
        private static readonly TimeSpan FullCheckInterval = TimeSpan.FromDays(30);

        // JSON property names in the record
        private const string VersionKey = "v";
        private const string ChangeCounterKey = "changeCounter";
        private const string LastFullCheckKey = "lastFullCheck";
        private const string PathKey = "path";
        private const string PendingKey = "pending";

        // The values of "pending": why a check is still to be done
        private const string PendingIssue = "issue";
        private const string PendingRoutine = "routine";
        // Written only by test builds of 2026-12-23, when a moved or copied file asked for a check; now read as a routine pending check
        private const string PendingMovedOld = "moved";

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

        #region Private types and variables
        // What a record in the database holds
        private sealed class Record
        {
            public long ChangeCounter;
            public string Path;
            public DateTime? LastFullCheckUtc;
            public string Pending;
        }

        // What reading the record found
        private enum RecordState
        {
            None,               // no column, or an empty record
            Valid,
            UnknownVersion,     // written by a newer version of Timelapse
            Unreadable          // not JSON, or missing what it must hold
        }

        // What happened to the integrity check in this run of Timelapse, by .ddb (full path), so its clean close can record it
        private sealed class SessionCheck
        {
            public DateTime? PassedUtc;         // the check passed then
            public CheckNeed? SkippedNeed;      // the check was needed for this reason, but the user skipped it
        }
        private static readonly ConcurrentDictionary<string, SessionCheck> sessionChecks = new(StringComparer.OrdinalIgnoreCase);
        #endregion

        #region Public methods
        /// <summary>
        /// At open, before the .ddb's integrity check: whether, and why, it's needed (see CheckNeed). Only reads; never changes the file.
        /// If it can't be decided (e.g., the file is locked), the check is needed routinely, and the check itself then reports any problem.
        /// </summary>
        public static CheckNeed DecideCheck(string ddbPath)
        {
            string key = KeyFor(ddbPath);
            if (key == null)
            {
                // Its path couldn't be read
                return CheckNeed.Routine;
            }
            // Forget what happened at an earlier open of this path (the file may since have been replaced); this open decides afresh
            sessionChecks.TryRemove(key, out _);
            try
            {
                if (DatabaseFilesUnchangedCheck.HasJournal(ddbPath))
                {
                    // A save was under way or interrupted
                    return CheckNeed.PossibleIssue;
                }
                // The header first: a file whose header can't be read, isn't SQLite's, or doesn't match the file's size (e.g., a truncated
                // copy) is suspicious whatever its record says (and its record may not even be readable)
                bool headerIsTrusted = TryReadHeaderCounter(ddbPath, out uint counter, out _, out bool headerIsSuspicious);
                if (headerIsSuspicious)
                {
                    return CheckNeed.PossibleIssue;
                }
                RecordState state;
                Record record;
                try
                {
                    using SQLiteConnection connection = OpenConnection(ddbPath, readOnly: true);
                    state = ParseRecord(ReadRecordJson(connection), out record);
                }
                catch (SQLiteException ex) when (IsDamage(ex))
                {
                    // SQLite says the file is damaged or isn't a database: a check can't help, and the file can't be opened
                    return CheckNeed.Damaged;
                }
                catch
                {
                    // E.g., locked by another program: the check itself will report that
                    return CheckNeed.Routine;
                }
                switch (state)
                {
                    case RecordState.None:
                        // No integrity record yet (e.g., the first open with this version of Timelapse)
                        return CheckNeed.Routine;
                    case RecordState.UnknownVersion:
                        // Written by a newer version of Timelapse: not a sign of a problem
                        return CheckNeed.Routine;
                    case RecordState.Unreadable:
                        return CheckNeed.PossibleIssue;
                }
                if (false == headerIsTrusted)
                {
                    // E.g., now in WAL mode, though Timelapse left it in rollback-journal mode
                    return CheckNeed.PossibleIssue;
                }
                if (record.Pending == PendingIssue)
                {
                    // A check for a possible issue was skipped earlier
                    return CheckNeed.PossibleIssue;
                }
                if (record.ChangeCounter != counter)
                {
                    // The file has changed since Timelapse closed it (e.g., a crash, another program, or an older Timelapse)
                    return CheckNeed.PossibleIssue;
                }
                // (Where the file is doesn't matter: a moved or copied file is treated like the original, see above)
                if (record.Pending == PendingRoutine || record.Pending == PendingMovedOld || record.LastFullCheckUtc == null)
                {
                    // A routine check was skipped earlier, or no full check is recorded
                    return CheckNeed.Routine;
                }
                DateTime now = DateTime.UtcNow;
                if (record.LastFullCheckUtc.Value > now.AddDays(1) || now - record.LastFullCheckUtc.Value > FullCheckInterval)
                {
                    // The last full check is recorded in the future (e.g., after a clock change), or was more than 30 days ago
                    return CheckNeed.Routine;
                }
                // Unchanged since Timelapse closed it, and checked within the last 30 days
                return CheckNeed.None;
            }
            catch
            {
                // It couldn't be decided: the check itself will report any problem
                return CheckNeed.Routine;
            }
        }

        /// <summary>
        /// Before Timelapse's own reads of an existing .tdb or .ddb (see FilesFolders.QuickCheckDatabaseFile): whether its basic structure
        /// (the list of its tables, and its small settings tables) can be read, on a connection of its own. Those reads go through
        /// SQLiteWrapper, whose read errors shut Timelapse down; probing first lets a damaged, locked or unreachable file get its own
        /// message instead. Only reads; never changes the file. Damage elsewhere in the file isn't looked for here: the integrity check
        /// does that. Any other problem gives Readable, leaving it to the usual handling, as before.
        /// </summary>
        public static Readability ProbeReadable(string path)
        {
            const int attempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using SQLiteConnection connection = OpenConnection(path, readOnly: true);
                    bool hasImageSetTable = false;
                    bool hasTemplateTable = false;
                    // All of the list of tables, not just the first rows (in a .ddb it spans several pages)
                    using (SQLiteCommand command = new("SELECT type, name FROM sqlite_master", connection))
                    using (SQLiteDataReader reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            if (reader.GetValue(0) as string == "table")
                            {
                                string name = reader.GetValue(1) as string;
                                hasImageSetTable |= name == DBTables.ImageSet;
                                hasTemplateTable |= name == DBTables.Template;
                            }
                        }
                    }
                    // The small tables read next by QuickCheckDatabaseFile
                    foreach (string table in new[] { hasImageSetTable ? DBTables.ImageSet : null, hasTemplateTable ? DBTables.Template : null })
                    {
                        if (table == null)
                        {
                            continue;
                        }
                        using SQLiteCommand command = new($"SELECT * FROM {table}", connection);
                        using SQLiteDataReader reader = command.ExecuteReader();
                        while (reader.Read())
                        {
                            for (int i = 0; i < reader.FieldCount; i++)
                            {
                                _ = reader.GetValue(i);
                            }
                        }
                    }
                    return Readability.Readable;
                }
                catch (SQLiteException ex) when (IsDamage(ex))
                {
                    return Readability.Damaged;
                }
                catch (SQLiteException ex) when (PrimaryCode(ex) is SQLiteErrorCode.Busy or SQLiteErrorCode.Locked
                                                     or SQLiteErrorCode.CantOpen or SQLiteErrorCode.IoErr)
                {
                    bool isLocked = PrimaryCode(ex) is SQLiteErrorCode.Busy or SQLiteErrorCode.Locked;
                    if (attempt >= attempts)
                    {
                        return isLocked ? Readability.InUse : Readability.Unreachable;
                    }
                    // Perhaps a brief lock (e.g., backup or syncing software) or network or drive problem: try again shortly, as
                    // SQLiteWrapper does
                    System.Threading.Thread.Sleep(attempt * 500);
                }
                catch (Exception ex)
                {
                    TracePrint.PrintMessage($"ProbeReadable: '{path}' gave {ex.GetType().Name}: {ex.Message}");
                    return Readability.Readable;
                }
            }
        }

        /// <summary>
        /// At open, when there's no .ddb yet (it's about to be created, e.g., loading images for the first time): forget what happened at
        /// an earlier open of this path, so the new file's close can't claim it was checked.
        /// </summary>
        public static void Forget(string ddbPath)
        {
            string key = KeyFor(ddbPath);
            if (key != null)
            {
                sessionChecks.TryRemove(key, out _);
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
                sessionChecks[key] = new() { PassedUtc = DateTime.UtcNow };
            }
        }

        /// <summary>
        /// At open, when the user skipped a needed integrity check (need is why it was needed): remember it, so the clean close records
        /// it as pending, and the next open asks again. A skipped check is never treated as passed.
        /// </summary>
        public static void FullCheckSkipped(string ddbPath, CheckNeed need)
        {
            string key = KeyFor(ddbPath);
            if (key != null && need != CheckNeed.None)
            {
                sessionChecks[key] = new() { SkippedNeed = need };
            }
        }

        /// <summary>
        /// At a clean close, as the very last save to the .ddb: write the record, so the next open can skip the integrity check if
        /// nothing changes the file in between (or asks again, if a needed check was skipped). Any later save just makes the next open
        /// do the check (safe, but slower). Never throws, and never shows anything: if the record can't be written, the next open does
        /// the check.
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
                if (false == TryReadHeaderCounter(ddbPath, out uint counterNow, out _))
                {
                    return;
                }

                using SQLiteConnection connection = OpenConnection(ddbPath, readOnly: false);

                // What this session's open did is used once only: forgotten here, so a later session at this path can't claim it
                sessionChecks.TryRemove(key, out SessionCheck session);
                RecordState state = ParseRecord(ReadRecordJson(connection), out Record recorded);
                bool recordIsValid = state == RecordState.Valid;
                DateTime? lastFullCheckUtc;
                string pending;
                if (session?.PassedUtc != null)
                {
                    // The check passed this session
                    lastFullCheckUtc = session.PassedUtc;
                    pending = null;
                }
                else if (session?.SkippedNeed != null)
                {
                    // The check was needed but skipped: record it as pending, so the next open asks again. A skipped routine check on a
                    // file without a record needs no record (the next open does the routine check anyway).
                    pending = session.SkippedNeed switch
                    {
                        CheckNeed.PossibleIssue => PendingIssue,
                        _ => PendingRoutine,
                    };
                    if (pending == PendingRoutine && false == recordIsValid)
                    {
                        return;
                    }
                    lastFullCheckUtc = recordIsValid ? recorded.LastFullCheckUtc : null;
                }
                else
                {
                    // No check this session (it wasn't needed, or this open didn't decide): carry the record forward. With no record,
                    // e.g., a database created in this session, none is written (nor the column added), so the next open does the check.
                    if (false == recordIsValid || (recorded.LastFullCheckUtc == null && recorded.Pending == null))
                    {
                        return;
                    }
                    lastFullCheckUtc = recorded.LastFullCheckUtc;
                    pending = recorded.Pending;

                    // Nothing saved this session: the record already describes the file, so leave the file untouched (e.g., after just
                    // looking through the images), rather than changing it, and its date, for no reason. That also holds for a moved or
                    // copied file: its recorded path (for diagnosis only) is just left as it was.
                    if (recorded.ChangeCounter == counterNow)
                    {
                        return;
                    }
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
                    if (false == TryReadHeaderCounter(ddbPath, out uint counter, out _))
                    {
                        return;
                    }

                    // This save adds 1 to the counter, so the record holds the counter as it will be once the save is done
                    long expectedCounter = (counter + 1L) & 0xFFFFFFFFL;
                    JObject json = new()
                    {
                        [VersionKey] = RecordVersion,
                        [ChangeCounterKey] = expectedCounter,
                        [PathKey] = key,
                    };
                    if (lastFullCheckUtc != null)
                    {
                        json[LastFullCheckKey] = lastFullCheckUtc.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                    }
                    if (pending != null)
                    {
                        json[PendingKey] = pending;
                    }
                    using (SQLiteCommand update = new($"UPDATE {DBTables.ImageSet} SET {DatabaseColumn.IntegrityCheck} = @record WHERE {DatabaseColumn.ID} = {DatabaseValues.ImageSetRowID}", connection))
                    {
                        update.Parameters.AddWithValue("@record", json.ToString(Formatting.None));
                        update.ExecuteNonQuery();
                    }
                    using (SQLiteCommand commit = new("COMMIT", connection))
                    {
                        commit.ExecuteNonQuery();
                    }
                    committed = true;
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
                // E.g., a read-only file or a locked database: the next open does the check
                TracePrint.PrintMessage($"DatabaseIntegrityRecord: no record written for '{ddbPath}': {ex.Message}");
            }
        }
        #endregion

        #region Private methods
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

        private static bool TryReadHeaderCounter(string ddbPath, out uint counter, out string why)
        {
            return TryReadHeaderCounter(ddbPath, out counter, out why, out _);
        }

        // The header's change counter, if the file can be trusted to show every save in it: an SQLite file in rollback-journal mode,
        // with no journal beside it, whose size matches the page count in its header. isSuspicious: the file itself looks wrong (its
        // header can't be read or isn't SQLite's, or its size doesn't match its header), rather than just not being trustworthy for
        // the record (WAL mode, a journal beside it, or a header too old to hold a valid page count).
        private static bool TryReadHeaderCounter(string ddbPath, out uint counter, out string why, out bool isSuspicious)
        {
            counter = 0;
            isSuspicious = false;
            if (DatabaseFilesUnchangedCheck.HasJournal(ddbPath))
            {
                why = "a journal file is beside it (a save was under way or interrupted)";
                return false;
            }
            if (false == DatabaseFilesUnchangedCheck.TryReadHeader(ddbPath, out byte[] header))
            {
                why = "its header couldn't be read";
                isSuspicious = true;
                return false;
            }
            if (false == header.Take(SqliteMagic.Length).SequenceEqual(SqliteMagic))
            {
                why = "it isn't an SQLite database";
                isSuspicious = true;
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
                isSuspicious = true;
                return false;
            }
            why = null;
            return true;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3]);
        }

        // A connection of its own, so a problem reading the record (e.g., a damaged file) just means a check, which then reports the
        // problem as usual, rather than raising Timelapse's database error handling here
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

        // SQLite's primary result code (an extended code, e.g., IoErr_Read, carries it in its low byte)
        private static SQLiteErrorCode PrimaryCode(SQLiteException ex)
        {
            return (SQLiteErrorCode)((int)ex.ResultCode & 0xFF);
        }

        // SQLite says the file is damaged (corrupt) or isn't a database
        private static bool IsDamage(SQLiteException ex)
        {
            return PrimaryCode(ex) is SQLiteErrorCode.Corrupt or SQLiteErrorCode.NotADb;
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

        // Read a record. Valid needs a change counter and a path; the last full check and pending are optional (e.g., a check skipped on
        // a file never checked has no date). A last full check that's present but can't be read, or an unknown pending, makes it Unreadable.
        private static RecordState ParseRecord(string json, out Record record)
        {
            record = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                return RecordState.None;
            }
            try
            {
                // Dates are kept as text: otherwise Newtonsoft turns them into DateTimes and back into text in its own format
                using JsonTextReader reader = new(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
                JObject jObject = JObject.Load(reader);
                int? version = jObject.Value<int?>(VersionKey);
                if (version == null)
                {
                    return RecordState.Unreadable;
                }
                if (version != RecordVersion)
                {
                    return RecordState.UnknownVersion;
                }
                long? counter = jObject.Value<long?>(ChangeCounterKey);
                string path = jObject.Value<string>(PathKey);
                string lastFullCheck = jObject.Value<string>(LastFullCheckKey);
                string pending = jObject.Value<string>(PendingKey);
                if (counter == null || string.IsNullOrWhiteSpace(path))
                {
                    return RecordState.Unreadable;
                }
                DateTime? lastFullCheckUtc = null;
                if (lastFullCheck != null)
                {
                    if (false == DateTime.TryParse(lastFullCheck, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed))
                    {
                        return RecordState.Unreadable;
                    }
                    lastFullCheckUtc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                }
                if (pending != null && pending != PendingIssue && pending != PendingRoutine && pending != PendingMovedOld)
                {
                    return RecordState.Unreadable;
                }
                record = new() { ChangeCounter = counter.Value, Path = path, LastFullCheckUtc = lastFullCheckUtc, Pending = pending };
                return RecordState.Valid;
            }
            catch (Exception)
            {
                // Not JSON, or a value of the wrong type (e.g., a version that isn't a number)
                return RecordState.Unreadable;
            }
        }
        #endregion
    }
}
