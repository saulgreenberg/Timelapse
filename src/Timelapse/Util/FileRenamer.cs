using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Timelapse.Constant;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using File = System.IO.File;

namespace Timelapse.Util
{
    /// <summary>
    /// Renames the image and video files in one folder of an image set, following a name pattern, and updates the
    /// database to match.
    ///
    /// Names come from a pattern of literal text and placeholders:
    ///   {Name}         the file's current name (without its extension)
    ///   {Folder}       the name of the file's folder        {Parent}  the name of the folder above it
    ///   {Date:format}  the file's date, in a .NET date format (default yyyy-MM-dd, with the chosen separator instead of '-')
    ///   {Time:format}  the file's time (default HH-mm-ss, likewise)
    ///   {Counter}      a number, with the start, step and digits chosen in the dialog ({Counter:6} for 6 digits)
    ///   {Field:Label}  the value of one of the file's data fields (its DataLabel)
    ///   {{ and }}      literal braces
    /// The file's extension is always kept, and added after the pattern.
    ///
    /// Reliability: renaming many files and updating the database can't be one atomic step, so it's driven by a journal
    /// (a small file in the image set's Backups folder) recording each file's old, temporary and new names, and how far
    /// the rename has got (its Phase). Every change of phase is saved before the next step starts, so if Timelapse stops
    /// part way (a crash, a power cut), the journal says exactly where each file is, and Recover - run when the image set
    /// is next opened - finishes the rename (or a rollback that was under way). Files are first moved to unique temporary
    /// names, then to their new names, so names that swap or chain (a->b while b->c) can't clash.
    /// </summary>
    public static class FileRenamer
    {
        #region Constants
        public const string JournalFileName = "TimelapseRenameFiles.journal.json";
        public const string DefaultPattern = "{Folder}_{Date}_{Time}_{Counter}";
        private const string TempMarker = ".tlrename-";
        private const int TempTokenLength = 8;
        // How much longer a file's temporary name is than its old name: the marker and the token (see Rename)
        private static readonly int TempSuffixLength = TempMarker.Length + TempTokenLength;

        // How the journal is written (made once, as recommended, rather than for every save)
        private static readonly JsonSerializerOptions JournalJsonOptions = new() { WriteIndented = true };

        // Names Windows reserves for devices, which can't be used as file names
        private static readonly string[] ReservedNames =
        [
            "CON", "PRN", "AUX", "NUL",
            "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        ];

        // {{ or }} (literal braces), a {Token} or {Token:argument}, or a stray brace
        private static readonly Regex TokenRegex = new(@"\{\{|\}\}|\{([A-Za-z]+)(?::([^{}]*))?\}|\{|\}", RegexOptions.Compiled);
        #endregion

        #region Files in a folder, and their dates
        /// <summary>
        /// One of the folder's files, with what's needed to work out its new name
        /// </summary>
        public sealed class FileToRename
        {
            public long Id { get; init; }
            public string OldName { get; init; }
            public DataRow Row { get; init; }               // its database row, for {Field:...} values and data field dates
            public bool ExistsOnDisk { get; set; }
            public DateTime? ExifDate { get; set; }         // read on request (ReadExifDates), as it's slow for many files
            public bool ExifDateRead { get; set; }
        }

        /// <summary>
        /// The files the database records in exactly this folder (not its sub-folders), in file name order
        /// </summary>
        public static List<FileToRename> GetFilesInFolder(FileDatabase fileDatabase, string relativePath)
        {
            string query = Sql.SelectStarFrom + DBTables.FileData + Sql.Where + DatabaseColumn.RelativePath + Sql.Equal + Sql.Quote(relativePath ?? string.Empty);
            DataTable table = fileDatabase.Database.GetDataTableFromSelect(query);
            string folderPath = Path.Combine(fileDatabase.RootPathToImages, relativePath ?? string.Empty);
            List<FileToRename> files = [];
            foreach (DataRow row in table.Rows)
            {
                string name = row[DatabaseColumn.File].ToString() ?? string.Empty;
                files.Add(new()
                {
                    Id = Convert.ToInt64(row[DatabaseColumn.ID], CultureInfo.InvariantCulture),
                    OldName = name,
                    Row = row,
                    ExistsOnDisk = File.Exists(Path.Combine(folderPath, name))
                });
            }
            files.Sort((a, b) => string.Compare(a.OldName, b.OldName, StringComparison.OrdinalIgnoreCase));
            return files;
        }

        /// <summary>
        /// Reads the date taken from each image's metadata (EXIF), if not read already. Videos have none.
        /// Runs on a background thread; reports progress as 0-100.
        /// </summary>
        public static void ReadExifDates(string folderPath, List<FileToRename> files, Action<int> progress, System.Threading.CancellationToken token)
        {
            for (int i = 0; i < files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                FileToRename file = files[i];
                if (!file.ExifDateRead)
                {
                    file.ExifDate = !IsCondition.IsVideoExtension(file.OldName) && file.ExistsOnDisk &&
                                    DateTimeHandler.TryReadDateTimeOriginalFromMetadata(Path.Combine(folderPath, file.OldName), out DateTime date)
                        ? date
                        : null;
                    file.ExifDateRead = true;
                }
                progress?.Invoke((i + 1) * 100 / Math.Max(1, files.Count));
            }
        }

        /// <summary>
        /// The date in a data field (DateTime, or a custom Date or DateTime field), or null if it's empty or can't be read
        /// </summary>
        public static DateTime? GetDataFieldDate(FileToRename file, string dataLabel)
        {
            if (file.Row == null || !file.Row.Table.Columns.Contains(dataLabel)) return null;
            object raw = file.Row[dataLabel];
            if (raw is DateTime typed) return typed;
            string value = raw.ToString();
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (DateTimeHandler.TryParseDatabaseOrDisplayDateTime(value, out DateTime dateTime)) return dateTime;
            if (DateTimeHandler.TryParseDatabaseOrDisplayDate(value, out DateTime date)) return date;
            return null;
        }
        #endregion

        #region Planning the new names
        /// <summary>
        /// How names are made: the pattern, where dates come from, and the counter
        /// </summary>
        public sealed class RenameOptions
        {
            public string Pattern { get; init; } = "{Name}";
            public bool UseExifDates { get; init; }          // otherwise DateDataLabel's field
            public string DateDataLabel { get; init; } = DatabaseColumn.DateTime;
            public bool OrderByDate { get; init; } = true;   // the counter's order: by date then name, or by name alone
            public int CounterStart { get; init; } = 1;
            public int CounterStep { get; init; } = 1;
            public int CounterDigits { get; init; } = 4;
            // What plain {Date} and {Time} put between their parts, e.g. '-' gives 2025-05-21 and 14-35-02; empty gives
            // 20250521 and 143502. A placeholder with its own format, e.g. {Date:dd MMM yyyy}, ignores it.
            public string DateTimeSeparator { get; init; } = DefaultDateTimeSeparator;
        }

        public const string DefaultDateTimeSeparator = "-";

        // How the remembered settings record 'dates from the file metadata' (no data label can contain '*')
        public const string DateSourceMetadata = "*FileMetadata*";

        // The format plain {Date} or {Time} uses with this separator (quoted, so it's always taken literally)
        private static string DefaultDateTimeFormat(bool isDate, string separator)
        {
            string s = string.IsNullOrEmpty(separator) ? string.Empty : $"'{separator}'";
            return isDate ? $"yyyy{s}MM{s}dd" : $"HH{s}mm{s}ss";
        }

        /// <summary>
        /// One file's planned rename, as shown in the preview
        /// </summary>
        public sealed class PlannedRename
        {
            public long Id { get; init; }
            public string OldName { get; init; }
            public string NewName { get; set; }
            public string DateUsed { get; set; } = string.Empty;
            public string Note { get; set; } = string.Empty;
            public bool IsProblem { get; set; }   // stops the rename until fixed
            public bool IsSkipped { get; set; }   // left as it is (missing file); doesn't stop the rename
            public bool WillRename => !IsProblem && !IsSkipped && !string.Equals(OldName, NewName, StringComparison.Ordinal);
        }

        /// <summary>
        /// Works out every file's new name and checks the result. patternError is set if the pattern itself is wrong.
        /// </summary>
        public static List<PlannedRename> Plan(FileDatabase fileDatabase, string relativePath, List<FileToRename> files, RenameOptions options, out string patternError)
        {
            patternError = CheckPattern(options.Pattern, fileDatabase);
            List<PlannedRename> plan = [];
            if (patternError != null) return plan;

            string folderPath = Path.Combine(fileDatabase.RootPathToImages, relativePath ?? string.Empty);
            string folderName = string.IsNullOrEmpty(relativePath) ? Path.GetFileName(fileDatabase.RootPathToImages.TrimEnd(Path.DirectorySeparatorChar)) : Path.GetFileName(relativePath);
            string parentName = string.IsNullOrEmpty(relativePath)
                ? string.Empty
                : Path.GetFileName(Path.GetDirectoryName(relativePath) is { Length: > 0 } parent ? parent : fileDatabase.RootPathToImages.TrimEnd(Path.DirectorySeparatorChar));

            // Each file's date: from its metadata, or (for EXIF) its DateTime field when it has no metadata date, e.g. videos
            Dictionary<long, (DateTime? Date, string Source)> dates = [];
            foreach (FileToRename file in files)
            {
                dates[file.Id] = options.UseExifDates
                    ? file.ExifDate.HasValue
                        ? (file.ExifDate, "EXIF")
                        : (GetDataFieldDate(file, DatabaseColumn.DateTime), "DateTime (no EXIF date)")
                    : (GetDataFieldDate(file, options.DateDataLabel), options.DateDataLabel);
            }

            // Missing files are left as they are; the counter numbers the rest, in the chosen order
            List<FileToRename> ordered = [.. files.Where(f => f.ExistsOnDisk)];
            if (options.OrderByDate)
            {
                ordered =
                [
                    .. ordered
                        .OrderBy(f => dates[f.Id].Date ?? DateTime.MaxValue)
                        .ThenBy(f => f.OldName, StringComparer.OrdinalIgnoreCase)
                ];
            }

            long counter = options.CounterStart;
            Dictionary<long, long> counters = [];
            foreach (FileToRename file in ordered)
            {
                counters[file.Id] = counter;
                counter += options.CounterStep;
            }

            foreach (FileToRename file in files)
            {
                PlannedRename planned = new() { Id = file.Id, OldName = file.OldName, NewName = file.OldName };
                (DateTime? date, string source) = dates[file.Id];
                planned.DateUsed = date.HasValue ? $"{date.Value:yyyy-MM-dd HH:mm:ss} ({source})" : "(none)";

                if (!file.ExistsOnDisk)
                {
                    planned.IsSkipped = true;
                    planned.Note = "Missing from the folder, so left as it is";
                    plan.Add(planned);
                    continue;
                }

                string baseName = BuildName(options.Pattern, file, date, counters[file.Id], options.CounterDigits, options.DateTimeSeparator, folderName, parentName, out string buildError);
                if (buildError != null)
                {
                    planned.IsProblem = true;
                    planned.Note = buildError;
                    plan.Add(planned);
                    continue;
                }
                planned.NewName = baseName + Path.GetExtension(file.OldName);
                string nameError = CheckFileName(baseName, Path.Combine(folderPath, planned.NewName));
                // Renaming first moves the file to a temporary name (its old name plus a short suffix), so that path must fit too
                int tempPathLength = Path.Combine(folderPath, file.OldName ?? string.Empty).Length + TempSuffixLength;
                if (nameError == null && planned.WillRename && tempPathLength > Constant.File.MaxPathLength)
                {
                    nameError = $"The file's current path is too long to rename safely ({tempPathLength - TempSuffixLength} characters; " +
                                $"renaming needs {TempSuffixLength} more, and the limit is {Constant.File.MaxPathLength})";
                }
                if (nameError != null)
                {
                    planned.IsProblem = true;
                    planned.Note = nameError;
                }
                plan.Add(planned);
            }

            CheckForClashes(plan, folderPath);
            return plan;
        }

        /// <summary>
        /// Where the pattern's placeholders (and {{ / }} brace escapes) are, as (start, end) character positions with end
        /// exclusive, in order. Used by the dialog so each one is edited as a single unit. Stray single braces aren't included.
        /// </summary>
        public static List<(int Start, int End)> GetPlaceholderSpans(string pattern)
        {
            List<(int Start, int End)> spans = [];
            if (string.IsNullOrEmpty(pattern)) return spans;
            foreach (Match match in TokenRegex.Matches(pattern))
            {
                if (match.Length > 1)
                {
                    spans.Add((match.Index, match.Index + match.Length));
                }
            }
            return spans;
        }

        // Checks the pattern's placeholders and literal text against this database (its data fields); returns a
        // description of the first problem, or null if the pattern can be used
        public static string CheckPattern(string pattern, FileDatabase fileDatabase)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return "Enter a pattern for the new names.";
            foreach (Match match in TokenRegex.Matches(pattern))
            {
                string text = match.Value;
                if (text is "{{" or "}}") continue;
                if (text is "{" or "}") return "A '{' or '}' isn't part of a placeholder. To use one in a name, type it twice ({{ or }}).";
                string token = match.Groups[1].Value;
                string argument = match.Groups[2].Success ? match.Groups[2].Value : null;
                switch (token.ToLowerInvariant())
                {
                    case "name":
                    case "folder":
                    case "parent":
                        break;
                    case "date":
                    case "time":
                        if (argument != null)
                        {
                            try
                            {
                                _ = new DateTime(2020, 1, 2, 3, 4, 5).ToString(argument, CultureInfo.InvariantCulture);
                            }
                            catch (FormatException)
                            {
                                return $"'{argument}' isn't a valid date or time format.";
                            }
                        }
                        break;
                    case "counter":
                        if (argument != null && (!int.TryParse(argument, out int digits) || digits < 1 || digits > 12))
                        {
                            return $"In {{Counter:{argument}}}, the digits must be a number from 1 to 12.";
                        }
                        break;
                    case "field":
                        if (string.IsNullOrWhiteSpace(argument))
                        {
                            return "{Field:...} needs a data label, e.g. {Field:Station}.";
                        }
                        if (!fileDatabase.Controls.Any(c => string.Equals(c.DataLabel, argument, StringComparison.Ordinal)))
                        {
                            return $"There's no data field with the data label '{argument}'.";
                        }
                        break;
                    default:
                        return $"{{{token}}} isn't a known placeholder.";
                }
            }
            // Literal text (what's left once placeholders are removed) must be valid in a file name
            string literal = TokenRegex.Replace(pattern, string.Empty);
            int bad = literal.IndexOfAny(Path.GetInvalidFileNameChars());
            return bad >= 0 ? $"The character '{literal[bad]}' isn't allowed in file names." : null;
        }

        // Fills in the pattern for one file
        private static string BuildName(string pattern, FileToRename file, DateTime? date, long counter, int counterDigits, string dateTimeSeparator,
            string folderName, string parentName, out string error)
        {
            string localError = null;
            string result = TokenRegex.Replace(pattern, match =>
            {
                string text = match.Value;
                if (text == "{{") return "{";
                if (text == "}}") return "}";
                string argument = match.Groups[2].Success ? match.Groups[2].Value : null;
                switch (match.Groups[1].Value.ToLowerInvariant())
                {
                    case "name":
                        return Path.GetFileNameWithoutExtension(file.OldName);
                    case "folder":
                        return Clean(folderName);
                    case "parent":
                        return Clean(parentName);
                    case "date":
                    case "time":
                        if (!date.HasValue)
                        {
                            localError ??= "This file has no date";
                            return string.Empty;
                        }
                        string format = argument ?? DefaultDateTimeFormat(match.Groups[1].Value.Equals("date", StringComparison.OrdinalIgnoreCase), dateTimeSeparator);
                        return Clean(date.Value.ToString(format, CultureInfo.InvariantCulture));
                    case "counter":
                        int digits = argument != null ? int.Parse(argument, CultureInfo.InvariantCulture) : counterDigits;
                        return counter < 0
                            ? "-" + Math.Abs(counter).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0')
                            : counter.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
                    case "field":
                        object value = file.Row != null && file.Row.Table.Columns.Contains(argument!) ? file.Row[argument] : null;
                        return Clean(value?.ToString() ?? string.Empty);
                    default:
                        return string.Empty;
                }
            });
            error = localError;
            return result;
        }

        // Replaces characters that aren't allowed in file names (e.g. ':' in a time, or '/' in a field's value) with '-'
        private static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new(value.Length);
            foreach (char c in value)
            {
                sb.Append(invalid.Contains(c) ? '-' : c);
            }
            return sb.ToString();
        }

        // Checks one new name on its own; returns a description of the problem, or null
        private static string CheckFileName(string baseName, string fullPath)
        {
            if (string.IsNullOrWhiteSpace(baseName)) return "The new name would be empty";
            if (baseName.EndsWith(' ') || baseName.EndsWith('.')) return "Windows doesn't allow a name to end with a space or '.'";
            if (baseName.StartsWith(' ')) return "The new name would start with a space";
            if (ReservedNames.Contains(baseName.Split('.')[0], StringComparer.OrdinalIgnoreCase)) return $"'{baseName}' is a name Windows reserves";
            if (fullPath.Length > Constant.File.MaxPathLength) return $"The path would be too long ({fullPath.Length} characters; the limit is {Constant.File.MaxPathLength})";
            return null;
        }

        // Marks new names that two files would share, or that belong to another file already in the folder.
        // Windows names aren't case-sensitive, so neither is the comparison.
        private static void CheckForClashes(List<PlannedRename> plan, string folderPath)
        {
            foreach (IGrouping<string, PlannedRename> group in plan.Where(p => !p.IsProblem).GroupBy(p => p.NewName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                foreach (PlannedRename planned in group)
                {
                    planned.IsProblem = true;
                    planned.Note = $"{group.Count()} files would be named '{planned.NewName}'. Add {{Counter}} or {{Name}} to make names unique";
                }
            }

            // A new name may only reuse the name of a file that is itself being renamed away
            HashSet<string> namesBeingFreed = new(plan.Where(p => p.WillRename).Select(p => p.OldName), StringComparer.OrdinalIgnoreCase);
            foreach (PlannedRename planned in plan.Where(p => p.WillRename))
            {
                if (string.Equals(planned.NewName, planned.OldName, StringComparison.OrdinalIgnoreCase)) continue;   // a change of case only
                if (namesBeingFreed.Contains(planned.NewName)) continue;
                if (File.Exists(Path.Combine(folderPath, planned.NewName)) || Directory.Exists(Path.Combine(folderPath, planned.NewName)))
                {
                    planned.IsProblem = true;
                    planned.Note = $"A file named '{planned.NewName}' is already in the folder";
                }
            }
        }
        #endregion

        #region The journal
        public enum Phase
        {
            Started,            // files are being moved from their old names to temporary names
            MovedToTemp,        // every file is at its temporary name; files are being moved to their new names
            Renamed,            // every file is at its new name; the database is being updated
            RollingBack,        // undoing: files are being moved from their new names back to temporary names
            RollingBackToOld    // undoing: every file is at its temporary (or old) name; files are being moved back to their old names
        }

        public sealed class JournalEntry
        {
            public long Id { get; set; }
            public string OldName { get; set; }
            public string TempName { get; set; }
            public string NewName { get; set; }
        }

        public sealed class Journal
        {
            public string DatabasePath { get; set; }
            public string RelativePath { get; set; }
            public DateTime Started { get; set; }
            public Phase Phase { get; set; }
            public List<JournalEntry> Entries { get; set; } = [];
        }

        public static string JournalPath(FileDatabase fileDatabase) =>
            Path.Combine(fileDatabase.RootPathToImages, Constant.File.BackupFolder, JournalFileName);

        // Saves the journal so it survives a crash: written in full to a temporary file, flushed to the disk, then
        // swapped in, so the journal on disk is always a complete old or new version, never a partly written one
        private static void SaveJournal(string journalPath, Journal journal)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
            string tempPath = journalPath + ".tmp";
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(journal, JournalJsonOptions);
            using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.Move(tempPath, journalPath, true);
        }

        private static void TryDeleteJournal(string journalPath)
        {
            try
            {
                File.Delete(journalPath);
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"FileRenamer: couldn't delete the finished journal '{journalPath}': {exception.Message}");
            }
        }

        private static Journal ReadJournal(string journalPath)
        {
            try
            {
                if (!File.Exists(journalPath)) return null;
                Journal journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(journalPath));
                // A journal missing any of what recovery needs (e.g., damaged, or edited by hand) is treated as unreadable,
                // so recovery never acts on part of one
                bool complete = journal is { DatabasePath: not null, Entries: not null } &&
                                journal.Entries.All(entry => entry is { OldName: not null, TempName: not null, NewName: not null });
                if (!complete)
                {
                    TracePrint.PrintMessage($"FileRenamer: the journal '{journalPath}' is incomplete.");
                    return null;
                }
                return journal;
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"FileRenamer: couldn't read the journal '{journalPath}': {exception.Message}");
                return null;
            }
        }
        #endregion

        #region Renaming, and finishing an interrupted rename
        public sealed class RenameResult
        {
            public bool Success { get; init; }
            public int RenamedCount { get; init; }
            public string Message { get; init; } = string.Empty;
        }

        /// <summary>
        /// Renames the planned files and updates the database. If anything fails part way, the files are moved back to
        /// their old names, so the folder and database are left as they were. Run on the UI thread, as the database
        /// update may show a retry dialog.
        /// </summary>
        public static RenameResult Rename(FileDatabase fileDatabase, string relativePath, List<PlannedRename> plan)
        {
            string journalPath = JournalPath(fileDatabase);
            if (File.Exists(journalPath))
            {
                // An earlier rename wasn't finished; finish it first, so the two can't get mixed up
                RenameResult recovered = Recover(fileDatabase);
                if (recovered is { Success: false })
                {
                    return new() { Message = "An earlier, interrupted rename couldn't be finished, so nothing was renamed. " + recovered.Message };
                }
                if (File.Exists(journalPath))
                {
                    // Still there: it belongs to another database in this folder, and only that database can finish it
                    return new()
                    {
                        Message = $"Another Timelapse database in this folder has an unfinished rename (recorded in {journalPath}). " +
                                  "Open that database first so Timelapse can finish it; nothing was renamed."
                    };
                }
            }

            List<PlannedRename> toRename = [.. plan.Where(p => p.WillRename)];
            if (plan.Any(p => p.IsProblem))
            {
                return new() { Message = "Some new names have problems; fix them first." };
            }
            if (toRename.Count == 0)
            {
                return new() { Success = true, Message = "No file names needed changing." };
            }

            // Each file gets a unique temporary name for the first step
            string folderPath = Path.Combine(fileDatabase.RootPathToImages, relativePath ?? string.Empty);
            string token = Guid.NewGuid().ToString("N")[..TempTokenLength];
            Journal journal = new()
            {
                DatabasePath = fileDatabase.FilePath,
                RelativePath = relativePath ?? string.Empty,
                Started = DateTime.Now,
                Phase = Phase.Started,
                Entries =
                [
                    .. toRename.Select(p => new JournalEntry
                    {
                        Id = p.Id,
                        OldName = p.OldName,
                        TempName = p.OldName + TempMarker + token,
                        NewName = p.NewName
                    })
                ]
            };
            foreach (JournalEntry entry in journal.Entries)
            {
                if (!File.Exists(Path.Combine(folderPath, entry.OldName)))
                {
                    return new() { Message = $"'{entry.OldName}' is no longer in the folder, so nothing was renamed." };
                }
            }

            try
            {
                SaveJournal(journalPath, journal);
            }
            catch (Exception exception)
            {
                return new() { Message = $"Timelapse couldn't save its record of the rename in the {Constant.File.BackupFolder} folder, so nothing was renamed: {exception.Message}" };
            }

            string failure = null;
            try
            {
                RunForward(fileDatabase, folderPath, journalPath, journal, true);
            }
            catch (Exception exception)
            {
                failure = exception.Message;
            }

            if (failure == null)
            {
                return new() { Success = true, RenamedCount = journal.Entries.Count, Message = $"{journal.Entries.Count} files renamed." };
            }

            // Undo what was done, so nothing is half renamed
            try
            {
                RunRollback(folderPath, journalPath, journal);
                return new() { Message = $"The rename couldn't be completed, so the files were put back to their original names. The problem was: {failure}" };
            }
            catch (Exception rollbackException)
            {
                // The journal is kept; Timelapse finishes the rollback when the image set is next opened
                return new()
                {
                    Message = $"The rename couldn't be completed ({failure}), and putting the files back also failed ({rollbackException.Message}). " +
                              "Timelapse will try again to restore the original names the next time this image set is opened."
                };
            }
        }

        /// <summary>
        /// If a rename was interrupted (its journal is still in the Backups folder), finishes it: completes the rename, or
        /// completes a rollback that was under way. Returns null if there was nothing to do (or the journal belongs to a
        /// different database in the same folder).
        /// </summary>
        public static RenameResult Recover(FileDatabase fileDatabase)
        {
            string journalPath = JournalPath(fileDatabase);
            if (!File.Exists(journalPath)) return null;
            Journal journal = ReadJournal(journalPath);
            if (journal == null)
            {
                return new() { Message = $"A record of an interrupted rename ({journalPath}) couldn't be read. Check the files in that folder, then delete the record." };
            }
            if (!string.Equals(Path.GetFullPath(journal.DatabasePath), Path.GetFullPath(fileDatabase.FilePath), StringComparison.OrdinalIgnoreCase))
            {
                return null;   // another database's rename; it recovers when that database is opened
            }

            string folderPath = Path.Combine(fileDatabase.RootPathToImages, journal.RelativePath ?? string.Empty);
            bool rollingBack = journal.Phase is Phase.RollingBack or Phase.RollingBackToOld;
            try
            {
                List<string> missing = rollingBack
                    ? RunRollback(folderPath, journalPath, journal)
                    : RunForward(fileDatabase, folderPath, journalPath, journal, false);
                string folderText = string.IsNullOrEmpty(journal.RelativePath) ? "the root folder" : $"the folder '{journal.RelativePath}'";
                string message = rollingBack
                    ? $"A rename of {journal.Entries.Count} files in {folderText} was being undone when Timelapse stopped. Timelapse has finished putting them back to their original names."
                    : $"A rename of {journal.Entries.Count} files in {folderText} was interrupted when Timelapse stopped. Timelapse has finished it, and updated your data to match.";
                if (missing.Count > 0)
                {
                    message += $" However, {missing.Count} file(s) couldn't be found under any of their names, e.g. '{missing[0]}'.";
                }
                return new() { Success = true, RenamedCount = rollingBack ? 0 : journal.Entries.Count, Message = message };
            }
            catch (Exception exception)
            {
                return new() { Message = $"An interrupted rename couldn't be finished: {exception.Message} Timelapse will try again the next time this image set is opened." };
            }
        }

        // Carries a rename forward from its current phase: old -> temporary names, temporary -> new names, then the
        // database. Each phase change is saved first. Throws if a step fails. Returns the files that couldn't be found.
        private static List<string> RunForward(FileDatabase fileDatabase, string folderPath, string journalPath, Journal journal, bool isFreshRename)
        {
            List<string> missing = [];
            if (journal.Phase == Phase.Started)
            {
                // Only old and temporary names are in use at this point
                foreach (JournalEntry entry in journal.Entries)
                {
                    string oldPath = Path.Combine(folderPath, entry.OldName);
                    string tempPath = Path.Combine(folderPath, entry.TempName);
                    if (File.Exists(tempPath)) continue;
                    if (File.Exists(oldPath))
                    {
                        MoveFile(oldPath, tempPath);
                    }
                    else if (isFreshRename)
                    {
                        throw new IOException($"'{entry.OldName}' disappeared from the folder during the rename.");
                    }
                }
                journal.Phase = Phase.MovedToTemp;
                SaveJournal(journalPath, journal);
            }

            if (journal.Phase == Phase.MovedToTemp)
            {
                // Files are at temporary or new names (new names are free: any file that had one was moved to its temporary name)
                foreach (JournalEntry entry in journal.Entries)
                {
                    string tempPath = Path.Combine(folderPath, entry.TempName);
                    string newPath = Path.Combine(folderPath, entry.NewName);
                    if (File.Exists(tempPath))
                    {
                        MoveFile(tempPath, newPath);
                    }
                    else if (!File.Exists(newPath))
                    {
                        if (isFreshRename) throw new IOException($"'{entry.OldName}' disappeared from the folder during the rename.");
                        missing.Add(entry.OldName);
                    }
                }
                journal.Phase = Phase.Renamed;
                SaveJournal(journalPath, journal);
            }

            if (journal.Phase == Phase.Renamed)
            {
                // Setting each row's File by its ID is the same whether or not it was done before, so repeating it is safe
                List<ColumnTuplesWithWhere> updates =
                [
                    .. journal.Entries.Select(entry => new ColumnTuplesWithWhere([new ColumnTuple(DatabaseColumn.File, entry.NewName)], entry.Id))
                ];
                if (!fileDatabase.UpdateFiles(updates))
                {
                    throw new IOException("Timelapse couldn't save the new names in its database.");
                }
                // Done. If the journal can't be deleted, the rename is still complete: the next Recover just repeats the
                // (already made) database update, so this must never be treated as a failure
                TryDeleteJournal(journalPath);
            }
            return missing;
        }

        // Moves (renames) a file. If Windows says it's in use, tries again for a few seconds, as it may only be held for a
        // moment (e.g., a video that is closing, or a virus scanner checking the file); then gives up, so the rename is undone.
        private static void MoveFile(string sourcePath, string destinationPath)
        {
            const int attempts = 10;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(sourcePath, destinationPath);
                    return;
                }
                catch (IOException) when (attempt < attempts && IsWorthRetryingMove(sourcePath, destinationPath))
                {
                    System.Threading.Thread.Sleep(300);
                }
            }
        }

        // A failed move is worth retrying only if the file is still there and nothing has taken its new name, i.e. it was
        // probably just in use. (A separate method, so checking the paths here doesn't suggest to code analysis that they
        // could be null in MoveFile.)
        private static bool IsWorthRetryingMove(string sourcePath, string destinationPath)
        {
            return File.Exists(sourcePath) && !File.Exists(destinationPath);
        }

        // Undoes a rename from its current phase: new -> temporary names, then temporary -> old names. The database
        // isn't touched: it's only updated once every file is renamed, in one transaction that is undone if it fails.
        // Each phase change is saved first. Throws if a step fails. Returns the files that couldn't be found.
        private static List<string> RunRollback(string folderPath, string journalPath, Journal journal)
        {
            List<string> missing = [];
            if (journal.Phase is Phase.Started)
            {
                // Nothing is at a new name yet
                journal.Phase = Phase.RollingBackToOld;
                SaveJournal(journalPath, journal);
            }
            else if (journal.Phase is Phase.MovedToTemp or Phase.Renamed)
            {
                journal.Phase = Phase.RollingBack;
                SaveJournal(journalPath, journal);
            }

            if (journal.Phase == Phase.RollingBack)
            {
                // Files are at new or temporary names (no old name is back in use yet)
                foreach (JournalEntry entry in journal.Entries)
                {
                    string tempPath = Path.Combine(folderPath, entry.TempName);
                    string newPath = Path.Combine(folderPath, entry.NewName);
                    if (!File.Exists(tempPath) && File.Exists(newPath))
                    {
                        MoveFile(newPath, tempPath);
                    }
                }
                journal.Phase = Phase.RollingBackToOld;
                SaveJournal(journalPath, journal);
            }

            if (journal.Phase == Phase.RollingBackToOld)
            {
                foreach (JournalEntry entry in journal.Entries)
                {
                    string tempPath = Path.Combine(folderPath, entry.TempName);
                    string oldPath = Path.Combine(folderPath, entry.OldName);
                    if (File.Exists(tempPath))
                    {
                        MoveFile(tempPath, oldPath);
                    }
                    else if (!File.Exists(oldPath))
                    {
                        missing.Add(entry.OldName);
                    }
                }
                TryDeleteJournal(journalPath);
            }
            return missing;
        }
        #endregion
    }
}
