using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Timelapse.Database;
using Timelapse.DebuggingSupport;
using File = System.IO.File;

namespace Timelapse.Util
{
    /// <summary>
    /// Crash safety for the folder editor's changes that move a folder, or a folder's files, on disk and then update the database:
    /// renaming and moving a folder, moving a folder's files into new sub-folders, and undoing these (and so the Move up/down commands
    /// and Repair, which are made of them).
    ///
    /// The disk changes and the database update can't be one atomic step. So before the disk changes, a journal (a small file in the
    /// image set's Backups folder) records the moves about to be made, any new folders made for them, and a probe that can later tell
    /// whether the database update was made: one file whose folder it changes, or else one folder's data it moves. The journal is deleted
    /// once the database is updated, or once a failure has been put back. If Timelapse stops in between (a crash, a power cut, a lost
    /// connection to a file server), Recover, run when the image set is next opened, checks the probe:
    /// - the database was updated: it finishes any moves on disk that weren't made;
    /// - it wasn't: it puts the disk back as the database has it (the database's update is all or nothing, so it is what's trusted),
    ///   and removes the new folders if they are empty.
    /// While a journal is left (e.g., putting a failed change back failed too), the folder editor makes no other such change.
    /// </summary>
    public static class FolderEditJournal
    {
        public const string JournalFileName = "TimelapseFolderEdit.journal.json";
        private static readonly JsonSerializerOptions JournalJsonOptions = new() { WriteIndented = true };

        // A move from one path to another, relative to the root folder: of a folder, or of a file
        public sealed class Move
        {
            public string From { get; set; }
            public string To { get; set; }
        }

        public sealed class Journal
        {
            public string DatabasePath { get; set; }
            public string Description { get; set; }          // e.g., "move Deployment1a into Station2", for the recovery message
            public DateTime Started { get; set; }
            public bool MovesAreFolders { get; set; }         // otherwise files
            public List<Move> Moves { get; set; } = [];
            public List<string> CreatedFolders { get; set; } = [];  // new folders made for the moves (outermost first), removed if the change is put back

            // The probe: a file whose relative path the database update changes (ProbeFileId >= 0), from ProbeOldRelativePath to ProbeNewRelativePath.
            // If there is none, folder data at ProbeDataLevel (> 0) for ProbeOldDataPath, which the update moves or deletes
            public long ProbeFileId { get; set; } = -1;
            public string ProbeOldRelativePath { get; set; }
            public string ProbeNewRelativePath { get; set; }
            public int ProbeDataLevel { get; set; }
            public string ProbeOldDataPath { get; set; }
        }

        public sealed class RecoveryResult
        {
            public bool Success { get; init; }
            public string Message { get; init; }
        }

        public static string JournalPath(FileDatabase fileDatabase) =>
            Path.Combine(fileDatabase.RootPathToImages, Constant.File.BackupFolder, JournalFileName);

        public static bool Exists(FileDatabase fileDatabase) => File.Exists(JournalPath(fileDatabase));

        // Save the journal before the disk changes. Returns false, with why, if it can't be saved (e.g., the file server can't be reached),
        // in which case nothing should be changed
        public static bool TryBegin(FileDatabase fileDatabase, Journal journal, out string problem)
        {
            journal.DatabasePath = fileDatabase.FilePath;
            journal.Started = DateTime.Now;
            try
            {
                Save(JournalPath(fileDatabase), journal);
                problem = null;
                return true;
            }
            catch (Exception exception)
            {
                problem = $"Timelapse couldn't save a record of the change in its {Constant.File.BackupFolder} folder (needed to recover if it is interrupted): {exception.Message}";
                return false;
            }
        }

        // The change was made (or put back): the journal is no longer needed
        public static void End(FileDatabase fileDatabase)
        {
            string journalPath = JournalPath(fileDatabase);
            try
            {
                FilesFolders.RetryIfBriefIOFailure(() => File.Delete(journalPath));
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"FolderEditJournal: couldn't delete the finished journal '{journalPath}': {exception.Message}");
            }
        }

        // Written in full to a temporary file, flushed to the disk, then swapped in, so the journal on disk is always complete
        private static void Save(string journalPath, Journal journal)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
            string tempPath = journalPath + ".tmp";
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(journal, JournalJsonOptions);
            FilesFolders.RetryIfBriefIOFailure(() =>
            {
                using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                File.Move(tempPath, journalPath, true);
            });
        }

        private static Journal Read(string journalPath)
        {
            try
            {
                Journal journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(journalPath));
                // A journal missing any of what recovery needs (e.g., damaged, or edited by hand) is treated as unreadable,
                // so recovery never acts on part of one
                bool complete = journal is { DatabasePath: not null, Moves: not null, CreatedFolders: not null } &&
                                journal.Moves.All(move => move is { From: not null, To: not null });
                return complete ? journal : null;
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"FolderEditJournal: couldn't read the journal '{journalPath}': {exception.Message}");
                return null;
            }
        }

        /// <summary>
        /// Finish or put back a folder editor change that was interrupted, as its journal says (see the class comment).
        /// Returns null if there was none; otherwise what was done, for the user. If it can't be finished, the journal stays,
        /// and it's tried again the next time.
        /// </summary>
        public static RecoveryResult Recover(FileDatabase fileDatabase)
        {
            string journalPath = JournalPath(fileDatabase);
            if (false == File.Exists(journalPath))
            {
                return null;
            }
            Journal journal = Read(journalPath);
            if (journal == null)
            {
                return new() { Message = $"A record of an interrupted folder editor change ({journalPath}) couldn't be read. Check your folders with the folder editor, then delete the record." };
            }
            if (false == string.Equals(Path.GetFullPath(journal.DatabasePath), Path.GetFullPath(fileDatabase.FilePath), StringComparison.OrdinalIgnoreCase))
            {
                return null; // another database's change; it recovers when that database is opened
            }

            string description = string.IsNullOrEmpty(journal.Description) ? "a change" : journal.Description;
            try
            {
                bool? updated = WasDatabaseUpdated(fileDatabase, journal);
                List<string> problems = [];
                string message;
                if (updated == true)
                {
                    // Finish the moves on disk
                    foreach (Move move in journal.Moves)
                    {
                        MoveIfNeeded(fileDatabase, journal.MovesAreFolders, move.From, move.To, problems);
                    }
                    message = $"The folder editor was interrupted ({description}) after your data was updated. Timelapse has finished the change on disk.";
                }
                else if (updated == false)
                {
                    // Put the disk back as the database has it, last move first, then remove the new folders if they are empty
                    foreach (Move move in Enumerable.Reverse(journal.Moves))
                    {
                        MoveIfNeeded(fileDatabase, journal.MovesAreFolders, move.To, move.From, problems);
                    }
                    foreach (string folder in Enumerable.Reverse(journal.CreatedFolders))
                    {
                        string fullPath = Path.Combine(fileDatabase.RootPathToImages, folder);
                        try
                        {
                            if (Directory.Exists(fullPath) && false == Directory.EnumerateFileSystemEntries(fullPath).Any())
                            {
                                FilesFolders.RetryIfBriefIOFailure(() => Directory.Delete(fullPath));
                            }
                        }
                        catch (Exception exception)
                        {
                            TracePrint.PrintMessage($"FolderEditJournal: couldn't remove the new folder '{fullPath}': {exception.Message}");
                        }
                    }
                    message = $"The folder editor was interrupted ({description}) before your data was updated. Timelapse has put your folders back as they were.";
                }
                else
                {
                    // Nothing in the database tells (e.g., no files were involved), so either state of the disk matches it
                    message = $"The folder editor was interrupted ({description}). Check the folders involved with the folder editor.";
                }

                if (problems.Count > 0)
                {
                    // Keep the journal, to try again next time
                    return new()
                    {
                        Message = message.Replace("Timelapse has", "Timelapse tried to have") + $" However, {problems.Count} item(s) couldn't be moved, e.g., {problems[0]}. " +
                                  "Timelapse will try again the next time this image set is opened."
                    };
                }
                End(fileDatabase);
                return new() { Success = true, Message = message };
            }
            catch (Exception exception)
            {
                return new() { Message = $"An interrupted folder editor change ({description}) couldn't be finished: {exception.Message} Timelapse will try again the next time this image set is opened." };
            }
        }

        // From the probe: true if the database update was made, false if not, null if the database can't tell
        private static bool? WasDatabaseUpdated(FileDatabase fileDatabase, Journal journal)
        {
            if (journal.ProbeFileId >= 0)
            {
                string relativePath = fileDatabase.GetFileRelativePath(journal.ProbeFileId);
                // Compared exactly, as a rename may change only the capitalization
                if (string.Equals(relativePath, journal.ProbeNewRelativePath, StringComparison.Ordinal))
                {
                    return true;
                }
                if (string.Equals(relativePath, journal.ProbeOldRelativePath, StringComparison.Ordinal))
                {
                    return false;
                }
                return null;
            }
            if (journal.ProbeDataLevel > 0 && journal.ProbeOldDataPath != null)
            {
                // The update moves (or deletes) that folder data, so it is still there only if the update wasn't made
                return false == fileDatabase.FolderDataRowExists(journal.ProbeDataLevel, journal.ProbeOldDataPath);
            }
            return null;
        }

        // Move a folder or file from one relative path to another, if it is at the first and not yet at the second
        private static void MoveIfNeeded(FileDatabase fileDatabase, bool isFolder, string from, string to, List<string> problems)
        {
            string fromFull = Path.Combine(fileDatabase.RootPathToImages, from);
            string toFull = Path.Combine(fileDatabase.RootPathToImages, to);
            try
            {
                if (isFolder)
                {
                    if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                    {
                        // A change of capitalization only: the folder may have the old name, the new one, or the temporary one used between them
                        string current = FindFolderForCapitalizationChange(toFull);
                        if (current != null && false == string.Equals(Path.GetFileName(current), Path.GetFileName(toFull), StringComparison.Ordinal)
                                            && FilesFolders.TryRenameFolder(current, toFull) != Enums.MoveFolderResultEnum.Success)
                        {
                            problems.Add(from);
                        }
                        return;
                    }
                    if (Directory.Exists(fromFull) && false == Directory.Exists(toFull)
                                                   && FilesFolders.TryMoveFolderIfExists(fromFull, toFull) != Enums.MoveFolderResultEnum.Success)
                    {
                        problems.Add(from);
                    }
                }
                else if (File.Exists(fromFull) && false == File.Exists(toFull))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(toFull)!);
                    FilesFolders.RetryIfBriefIOFailure(() => File.Move(fromFull, toFull));
                }
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"FolderEditJournal: couldn't move '{fromFull}' to '{toFull}': {exception.Message}");
                problems.Add(from);
            }
        }

        // The folder that a change of capitalization to fullPath is renaming, whatever its name now: fullPath in any capitalization,
        // or the temporary name FilesFolders.TryRenameFolder uses between the two (the name, ~ and a GUID). Null if there is none
        private static string FindFolderForCapitalizationChange(string fullPath)
        {
            string parent = Path.GetDirectoryName(fullPath);
            string name = Path.GetFileName(fullPath);
            if (parent == null || false == Directory.Exists(parent))
            {
                return null;
            }
            return Directory.EnumerateDirectories(parent)
                .FirstOrDefault(directory =>
                {
                    string directoryName = Path.GetFileName(directory);
                    return string.Equals(directoryName, name, StringComparison.OrdinalIgnoreCase)
                           || (directoryName.Length == name.Length + 33 && directoryName.StartsWith(name + "~", StringComparison.OrdinalIgnoreCase));
                });
        }
    }
}
