using Microsoft.WindowsAPICodePack.Shell;
using Microsoft.WindowsAPICodePack.Shell.PropertySystem;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Resources;
using Timelapse.Constant;
using Timelapse.Database;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Enums;
using Timelapse.Extensions;
using TimelapseTemplateEditor;
using File = System.IO.File;

namespace Timelapse.Util
{
    /// <summary>
    /// Static convenience methods to Get information about files, folders and paths
    /// </summary>
    public static class FilesFolders
    {
        #region Folders never searched
        // Sub-folders that are never searched for images, videos or other files, at any depth: Timelapse's own backups and
        // deleted files, a network drive's recycle bin, and AddaxAI's working folder
        private static readonly string[] SkippedFolderNames =
        [
            Constant.File.BackupFolder,
            Constant.File.DeletedFilesFolder,
            Constant.File.NetworkRecycleBin,
            Constant.File.AddaxAIFolder
        ];

        /// <summary>
        /// Whether a folder with this name is never searched (see SkippedFolderNames). Not case-sensitive, as Windows folder names aren't.
        /// </summary>
        public static bool IsSkippedFolder(string folderName)
        {
            return SkippedFolderNames.Any(skipped => string.Equals(skipped, folderName, StringComparison.OrdinalIgnoreCase));
        }
        #endregion

        #region Try versions for file utilities

        // Try to delete the indicated file
        public static bool TryDeleteFileIfExists(string filePath)
        {
            if (File.Exists(filePath))
            {
                try
                {
                    File.Delete(filePath);
                }
                catch (Exception exception)
                {
                    TracePrint.PrintMessage("Could not delete " + filePath + Environment.NewLine + exception.Message + ": " + exception);
                    return false;
                }
                return true;
            }

            return false;
        }

        public static bool TryMoveFileIfExists(string sourceFilePath, string destinationFilePath)
        {
            if (File.Exists(sourceFilePath))
            {
                try
                {
                    File.Move(sourceFilePath, destinationFilePath);
                }
                catch (Exception exception)
                {
                    TracePrint.PrintMessage("Could not move " + sourceFilePath + " to " + destinationFilePath + Environment.NewLine + exception.Message + ": " + exception);
                    return false;
                }
                return true;
            }

            return false;
        }

        public static MoveFolderResultEnum TryMoveFolderIfExists(string sourceFolderPath, string destinationFolderPath)
        {
            try
            {
                if (Directory.Exists(sourceFolderPath))
                {
                    // Ensure the destination directory doesn't already exist
                    if (Directory.Exists(destinationFolderPath) == false)
                    {
                        // Perform the move
                        if (destinationFolderPath != null)
                        {
                            RetryIfBriefIOFailure(() => Directory.Move(sourceFolderPath, destinationFolderPath));
                        }
                    }
                    else
                    {
                        TracePrint.PrintMessage($"Move not done: destination folder '{destinationFolderPath} already exists.");
                        return MoveFolderResultEnum.FailAsDestinationFolderExists;
                    }
                    return MoveFolderResultEnum.Success;
                }

                TracePrint.PrintMessage($"Move not done: the source folder '{sourceFolderPath} does not exists.");
                return MoveFolderResultEnum.FailAsSourceFolderDoesNotExist;
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage(
                    $"Move not done of {sourceFolderPath} to {destinationFolderPath} as an exception was raised{Environment.NewLine}{exception.Message}: {exception}");
                return MoveFolderResultEnum.FailDueToSystemMoveException;
            }
        }

        // Do a file or folder operation (e.g., a move), trying again if it fails in a way that is often brief: a slow or busy file server,
        // or a file held open for a moment by antivirus, OneDrive or Windows Explorer. Up to 3 more tries, 0.5, 1 and 2 seconds apart.
        // Failures that won't go away by waiting (e.g., the file or folder doesn't exist, or the destination already does) are thrown at once.
        public static void RetryIfBriefIOFailure(Action action)
        {
            const int maximumRetries = 3;
            for (int retry = 0; ; retry++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception exception) when (retry < maximumRetries && IsPossiblyBriefIOFailure(exception))
                {
                    TracePrint.PrintMessage($"Retrying a file operation after: {exception.Message}");
                    Thread.Sleep(500 << retry);
                }
            }
        }

        private static bool IsPossiblyBriefIOFailure(Exception exception)
        {
            const int errorFileExists = unchecked((int)0x80070050);
            const int errorAlreadyExists = unchecked((int)0x800700B7);
            return exception switch
            {
                FileNotFoundException or DirectoryNotFoundException or PathTooLongException => false,
                IOException io => io.HResult != errorFileExists && io.HResult != errorAlreadyExists,
                UnauthorizedAccessException => true,
                _ => false
            };
        }

        // Rename (move) a folder as TryMoveFolderIfExists does, but also allow a change of capitalization alone (e.g., site1 to Site1).
        // Windows sees such a destination as the folder itself, so that is done in two steps via a temporary name.
        public static MoveFolderResultEnum TryRenameFolder(string sourceFolderPath, string destinationFolderPath)
        {
            if (false == string.Equals(sourceFolderPath, destinationFolderPath, StringComparison.OrdinalIgnoreCase))
            {
                return TryMoveFolderIfExists(sourceFolderPath, destinationFolderPath);
            }
            if (false == Directory.Exists(sourceFolderPath))
            {
                return MoveFolderResultEnum.FailAsSourceFolderDoesNotExist;
            }
            string temporaryFolderPath = $"{sourceFolderPath}~{Guid.NewGuid():N}";
            try
            {
                RetryIfBriefIOFailure(() => Directory.Move(sourceFolderPath, temporaryFolderPath));
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Rename not done of {sourceFolderPath} to {destinationFolderPath}: {exception.Message}");
                return MoveFolderResultEnum.FailDueToSystemMoveException;
            }
            try
            {
                RetryIfBriefIOFailure(() => Directory.Move(temporaryFolderPath, destinationFolderPath));
                return MoveFolderResultEnum.Success;
            }
            catch (Exception exception)
            {
                // Put the original name back
                TracePrint.PrintMessage($"Rename not done of {sourceFolderPath} to {destinationFolderPath}: {exception.Message}");
                try
                {
                    RetryIfBriefIOFailure(() => Directory.Move(temporaryFolderPath, sourceFolderPath));
                }
                catch (Exception restoreException)
                {
                    TracePrint.PrintMessage($"Could not restore {temporaryFolderPath} to {sourceFolderPath}: {restoreException.Message}");
                }
                return MoveFolderResultEnum.FailDueToSystemMoveException;
            }
        }

        // Try to create a subfolder iwth the given name in the indicated folder
        public static CreateSubfolderResultEnum TryCreateSubfolderInFolder(string sourceFolderPath, string destinationSubfolderName)
        {
            try
            {
                string destinationPath = Path.Combine(sourceFolderPath, destinationSubfolderName);

                if (Directory.Exists(sourceFolderPath))
                {
                    // Ensure the destination directory doesn't already exist
                    if (Directory.Exists(destinationPath) == false)
                    {
                        // Create the destination subFolder
                        Directory.CreateDirectory(destinationPath);
                        return CreateSubfolderResultEnum.Success;
                    }
                    TracePrint.PrintMessage($"Subfolder '{destinationSubfolderName}' not created: '{destinationPath}' already exists.");
                    return CreateSubfolderResultEnum.FailAsDestinationFolderExists;
                }
                TracePrint.PrintMessage($"Subfolder '{destinationSubfolderName}' not created: the parent folder '{sourceFolderPath}' does not exist.");
                return CreateSubfolderResultEnum.FailAsSourceFolderDoesNotExist;
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage(
                    $"Subfolder '{destinationSubfolderName}' was not created in '{sourceFolderPath}'  as an exception was raised{Environment.NewLine}{exception.Message}: {exception}");
                return CreateSubfolderResultEnum.FailDueToSystemCreateException;
            }
        }

        #endregion

        #region Public static methods - Check if the database is valid, and return error status reports if it isn't
        // Only invoke this on a .tdb or .ddb file
        public static DatabaseFileErrorsEnum QuickCheckDatabaseFile(string filePath)
        {
            // Check the file path length and notify the user the template couldn't be loaded because its path is too long 
            if (IsCondition.IsPathLengthTooLong(filePath, FilePathTypeEnum.TDB))
            {
                return DatabaseFileErrorsEnum.PathTooLong;
            }

            // Test: Does file exists
            if (false == File.Exists(filePath))
            {
                return DatabaseFileErrorsEnum.DoesNotExist;
            }

            // Test: Check for invalid file locations
            // Disallowed are Drive letter roots and System/Hidden folders
            string extension = Path.GetExtension(filePath);
            if (IsFolderPathADriveLetter(Path.GetDirectoryName(filePath)))
            {
                return DatabaseFileErrorsEnum.FileInRootDriveFolder;
            }
            if (IsFolderSystemOrHidden(Path.GetDirectoryName(filePath)))
            {
                return DatabaseFileErrorsEnum.FileInSystemOrHiddenFolder;
            }

            // Test: Is it a .ddb or .tdb file
            if (Path.GetExtension(filePath) != Constant.File.FileDatabaseFileExtension && Path.GetExtension(filePath) != Constant.File.TemplateDatabaseFileExtension)
            {
                return DatabaseFileErrorsEnum.NotATimelapseFile;
            }

            // Test: can its basic structure be read at all? The reads below go through SQLiteWrapper, whose read errors shut Timelapse
            // down, so a damaged, locked or unreachable file is caught first, quietly, on a connection of its own
            switch (DatabaseIntegrityRecord.ProbeReadable(filePath))
            {
                case DatabaseIntegrityRecord.Readability.Damaged:
                    return DatabaseFileErrorsEnum.InvalidDatabase;
                case DatabaseIntegrityRecord.Readability.InUse:
                    return DatabaseFileErrorsEnum.InUse;
                case DatabaseIntegrityRecord.Readability.Unreachable:
                    return DatabaseFileErrorsEnum.Unreachable;
            }

            // Database integrity tests
            // Create the database wrapper. Note that since we know the file exists, the wrapper won't try to create it (which it does if it doesn't exist).
            SQLiteWrapper db = new(filePath);
            if (extension == Constant.File.TemplateDatabaseFileExtension)
            {
                // Template tests for .tdb files
                // Template Test: at least one row exists with the type file (to ensure its not an empty table)
                if (0 == db.ScalarGetScalarFromSelectAsInt(Sql.SelectCountStarFrom + DBTables.Template + Sql.Where + Sql.TypeEquals + Sql.Quote(DatabaseColumn.File)))
                {
                    return DatabaseFileErrorsEnum.InvalidDatabase;
                }

                bool existsTemplateTable = db.TableExists(DBTables.Template);
                if (false == existsTemplateTable)
                {
                    // Basic test failed: Template table does not exist
                    return DatabaseFileErrorsEnum.InvalidDatabase;
                }

                // Various version checks
                bool existsTemplateInfoTable = db.TableExists(DBTables.TemplateInfo);

                // Test: There is no TemplateIno)
                if (false == existsTemplateInfoTable)
                {
                    // High probability that its a good db, but pre version 2.3.0.0 as the TemplateInfo table does not exist
                    return DatabaseFileErrorsEnum.PreVersion2300;
                }

                // Test: Check if its a template that was opened with a pre2.3 version of Timelapse, which would re-insert the UTCOffset type...
                // If so, this would have to be fixed.
                string typeQuery = Sql.Select + Control.Type + Sql.From + DBTables.Template + Sql.Where + Control.Type + Sql.Equal + Sql.Quote(ControlDeprecated.UtcOffsetLabel);
                DataTable table = db.GetDataTableFromSelect(typeQuery);
                if (table.Rows.Count > 0)
                {
                    return DatabaseFileErrorsEnum.UTCOffsetTypeExistsInUpgradedVersion;
                }

                // Check if the template is being open with an earlier version of Timelapse than what it was previously saved with, but it should be post 2.3.3.0
                string templateVersion = TemplateEditorWindow.TemplateGetVersionCompatability(db);
                string timelapseExecutableCurrentVersionNumber = VersionChecks.GetTimelapseCurrentVersionNumber().ToString();
                if (VersionChecks.IsVersion1GreaterThanVersion2(templateVersion, timelapseExecutableCurrentVersionNumber))
                {
                    return DatabaseFileErrorsEnum.OkButOpenedWithAnOlderTimelapseVersion;
                }

                // High probability that its a good db
                return DatabaseFileErrorsEnum.Ok;
            }
            else
            {
                // Test Data .ddb file 
                // Data Test: basic test to make sure it seems to be a valid ddb
                if (false == db.TableExists(DBTables.FileData))
                {
                    return DatabaseFileErrorsEnum.InvalidDatabase;
                }

                // Test: if its missing the VersionCompatability column, its pre 2.3.0.0
                if (false == db.SchemaIsColumnInTable(DBTables.ImageSet, DatabaseColumn.VersionCompatibility))
                {
                    return DatabaseFileErrorsEnum.PreVersion2300;
                }

                // Test: Get the versionCompatability value and test if the executable version number is:
                // - earlier than 2.3.0.0 (requires a special database update)
                // - 2.3.0.0 but earlier than the BackwardsCompatibility version (which requires downloading the latest version of Timelapse)
                // - At or later than BackwardsCompatibility, but less than the database version (which is likely ok, but generates a warning)
                string versionQuery = Sql.Select + DatabaseColumn.VersionCompatibility + Sql.From + DBTables.ImageSet + Sql.Where + DatabaseColumn.ID + Sql.Equal + Sql.Quote(DatabaseValues.ImageSetRowID.ToString());
                DataTable table = db.GetDataTableFromSelect(versionQuery);
                if (table.Rows.Count > 0)
                {
                    string databaseCompatibilityVersion = (string)table.Rows[0][DatabaseColumn.VersionCompatibility];
                    if (VersionChecks.IsVersion1GreaterOrEqualToVersion2(databaseCompatibilityVersion, DatabaseValues.VersionNumberMinimum))
                    {
                        // While the database looks like it was last updated after 2.3.0.0, we still have to handle this special case
                        // But - Special case as UTCOffset column could be added if the DB was opened with a pre2.3 version of Timelapse.
                        if (db.SchemaIsColumnInTable(DBTables.FileData, ControlDeprecated.UtcOffsetLabel))
                        {
                            return DatabaseFileErrorsEnum.PreVersion2300;
                        }

                        // Get the version number of the running timelapse application
                        string timelapseExecutableCurrentVersionNumber = VersionChecks.GetTimelapseCurrentVersionNumber().ToString();

                        // Test: Get the BackwardsCompatibility value and test if the current version is compatible with it
                        string backwardsCompatibilityQuery = Sql.Select + DatabaseColumn.BackwardsCompatibility + Sql.From + DBTables.ImageSet + Sql.Where + DatabaseColumn.ID + Sql.Equal + Sql.Quote(DatabaseValues.ImageSetRowID.ToString());
                        if (db.SchemaIsColumnInTable(Constant.DBTables.ImageSet, Constant.DatabaseColumn.BackwardsCompatibility))
                        {
                            table = db.GetDataTableFromSelect(backwardsCompatibilityQuery);
                            if (table.Rows.Count > 0)
                            {
                                string databaseBackwardsCompatibilityVersion = (string)table.Rows[0][DatabaseColumn.BackwardsCompatibility];
                                // Now just check to see if we are opening the .ddb file with an older version of Timelapse that last opened it...
                                if (false == VersionChecks.IsVersion1GreaterOrEqualToVersion2(timelapseExecutableCurrentVersionNumber, databaseBackwardsCompatibilityVersion))
                                {
                                    return DatabaseFileErrorsEnum.IncompatibleVersion;
                                }
                            }
                        }

                        // Check if the database is being open with an earlier version of Timelapse than what it was previously saved with, but it should be post 2.3.3.0
                        if (VersionChecks.IsVersion1GreaterThanVersion2(databaseCompatibilityVersion, timelapseExecutableCurrentVersionNumber))
                        {
                            return DatabaseFileErrorsEnum.OkButOpenedWithAnOlderTimelapseVersion;

                        }
                        return DatabaseFileErrorsEnum.Ok;

                    }
                    // The database is pre2.3.0.0
                    return DatabaseFileErrorsEnum.PreVersion2300;
                }
                // No version compatibility value, so it must be pre2300
                return DatabaseFileErrorsEnum.PreVersion2300;
            }
            // It should never get here
        }

        // Check if the sourceDb version is compatible (i.e., equal or greater than the destinationDb backwards compatibility version
        public static DatabaseFileErrorsEnum IsDatabaseVersionMergeCompatabileWithTimelapseVersion(SQLiteWrapper sourceDb, SQLiteWrapper destinationDb)
        {
            // Test: Get the BackwardsCompatibility value from the destinationDb and test if the sourceDb version is compatible with it
            string backwardsCompatibilityQuery = $"{Sql.Select} {DatabaseColumn.BackwardsCompatibility} {Sql.From} {DBTables.ImageSet} {Sql.Where} {DatabaseColumn.ID} {Sql.Equal} {Sql.Quote(DatabaseValues.ImageSetRowID.ToString())} ";
            string versionCompatibilityQuery = $"{Sql.Select} {DatabaseColumn.VersionCompatibility} {Sql.From} {DBTables.ImageSet} {Sql.Where} {DatabaseColumn.ID} {Sql.Equal} {Sql.Quote(DatabaseValues.ImageSetRowID.ToString())} ";
            string sourceDbVersion;
            string destinationDbBackwardsCompatibilityVersion;
            DataTable dataTable;

            // Get the source DB version number
            if (sourceDb.SchemaIsColumnInTable(Constant.DBTables.ImageSet, Constant.DatabaseColumn.VersionCompatibility))
            {
                dataTable = sourceDb.GetDataTableFromSelect(versionCompatibilityQuery);
                if (dataTable.Rows.Count > 0)
                {
                    // Get the backwards compatibility version from the sourceDb
                    sourceDbVersion = (string)dataTable.Rows[0][DatabaseColumn.VersionCompatibility];
                }
                else
                {
                    // We should always be able to get an image set row.
                    return DatabaseFileErrorsEnum.IncompatibleVersionForMerging;
                }
            }
            else
            {
                // If we can't get this column, it must mean its an early version
                return DatabaseFileErrorsEnum.IncompatibleVersionForMerging;
            }

            // Get the destinationDB Backwards compatibility version number
            if (destinationDb.SchemaIsColumnInTable(Constant.DBTables.ImageSet, Constant.DatabaseColumn.BackwardsCompatibility))
            {
                dataTable = destinationDb.GetDataTableFromSelect(backwardsCompatibilityQuery);
                if (dataTable.Rows.Count > 0)
                {
                    // Get the backwards compatibility version from the destinationDb
                    destinationDbBackwardsCompatibilityVersion = (string)dataTable.Rows[0][DatabaseColumn.BackwardsCompatibility];
                }
                else
                {
                    // We should always be able to get an image set row.
                    return DatabaseFileErrorsEnum.InvalidDatabase;
                }
            }
            else
            {
                // If we can't get this column, it must mean its an early version
                return DatabaseFileErrorsEnum.IncompatibleVersion;
            }

            // Check if the sourceDb version is at least as new as the destinationDb backwards compatibility version
            if (false == VersionChecks.IsVersion1GreaterOrEqualToVersion2(sourceDbVersion, destinationDbBackwardsCompatibilityVersion))
            {
                return DatabaseFileErrorsEnum.IncompatibleVersionForMerging;
            }
            return DatabaseFileErrorsEnum.Ok;
        }
        #endregion

        #region Public Static Methods - GetAllFiles
        // Populate fileInfoList  with the .jpg, .avi, and .mp4 files found in the rootFolderPath and its sub-folders
        // rootFolderPath is the complete path to the root folder</param>
        // fileInfoList are found files are added to this list</param>        
        public static void GetAllImageAndVideoFilesInFolderAndSubfolders(string rootFolderPath, List<FileInfo> fileInfoList, List<string> foldersWithImagesOrVideos)
        {
            GetAllImageAndVideoFilesInFolderAndSubfolders(rootFolderPath, fileInfoList, foldersWithImagesOrVideos, 0);
        }

        #region Walking a folder tree (each folder listed once)
        // Listing a folder's sub-folders, or its files matching a pattern, still makes Windows list every entry in the folder, and on a
        // network drive that list comes over the network in batches. So asking a folder for its files and then for its sub-folders (or for
        // each of several file types in turn) lists it several times, which is very slow for large image folders on a NAS or file server.
        // WalkFolderTree lists each folder once, getting its files and sub-folders together, one folder at a time (never in parallel,
        // as that can slow down spinning drives, thumb drives and shared servers, and Timelapse can't tell which it's on).
        private static readonly EnumerationOptions ListOneFolder = new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,                   // include hidden and system files and folders, as the older searches did
            ReturnSpecialDirectories = false,
            MatchType = MatchType.Simple,
        };

        // Visit folder and every folder under it, depth first, each folder before its sub-folders (in the order Windows lists them),
        // calling visit with the folder's path and the names of the files directly in it. Sub-folders that are never searched
        // (IsSkippedFolder) are skipped, as is folder itself if skipFolderIfSkippedName. A folder that can't be listed is skipped.
        // Stops quietly once token is cancelled (checked before each folder, and every 500 entries while listing one), leaving the walk
        // incomplete: callers check the token.
        // (Not by throwing: an exception thrown on the search's background thread makes Visual Studio stop there while debugging.)
        // listed (optional): told how many files and folders each folder held, e.g., to show progress.
        private static void WalkFolderTree(string folder, bool skipFolderIfSkippedName, Action<string, List<string>> visit, CancellationToken token, Action<int> listed = null)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }
            if (skipFolderIfSkippedName && IsSkippedFolder(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar))))
            {
                return;
            }
            List<string> fileNames = [];
            List<string> subFolders = [];
            // Progress and Cancel are also seen while a large folder is being listed (on a network drive one image folder can take many
            // seconds), not only between folders
            const int reportEvery = 500;
            int notYetReported = 0;
            try
            {
                foreach (FileSystemInfo entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", ListOneFolder))
                {
                    if (++notYetReported == reportEvery)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }
                        listed?.Invoke(notYetReported);
                        notYetReported = 0;
                    }
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        if (false == IsSkippedFolder(entry.Name))
                        {
                            subFolders.Add(entry.FullName);
                        }
                    }
                    else
                    {
                        fileNames.Add(entry.Name);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // E.g., missing, or a permissions issue
                TracePrint.PrintMessage($"WalkFolderTree: couldn't list '{folder}': {exception.Message}");
                return;
            }
            listed?.Invoke(notYetReported);
            visit(folder, fileNames);
            foreach (string subFolder in subFolders)
            {
                WalkFolderTree(subFolder, false, visit, token, listed);
            }
        }

        // For a walk's progress: reports the running total of files and folders listed, or null if there's nothing to report to
        private static Action<int> CountListed(IProgress<long> progress)
        {
            if (progress == null)
            {
                return null;
            }
            long total = 0;
            return count =>
            {
                total += count;
                progress.Report(total);
            };
        }
        #endregion

        /// <summary>
        /// Populate folderPaths with all the folders and subfolders (from the root folder) that contains at least one video or image file
        /// If prefixPath is provided, it is stripped from the beginning of the matching folder paths, otherwise the full path is returned.
        /// Each folder is listed once (see WalkFolderTree). If token is cancelled, it stops, leaving folderPaths incomplete.
        /// progress (optional): the running total of files and folders listed.
        /// </summary>
        public static void GetAllFoldersContainingAnImageOrVideo(string folderRoot, List<string> folderPaths, string prefixPath, CancellationToken token = default,
            IProgress<long> progress = null)
        {
            // Check the arguments for null
            if (folderPaths == null || folderRoot == null)
            {
                // this should not happen
                TracePrint.StackTrace(1);
                return;
            }
            WalkFolderTree(folderRoot, false, (folder, fileNames) =>
            {
                // Add a folder only if it contains an image or video file
                if (FilesRemoveAllButImagesAndVideos(fileNames).Count == 0)
                {
                    return;
                }
                if (string.IsNullOrEmpty(prefixPath) == false)
                {
                    int index = folder.Length > prefixPath.Length + 1 ? prefixPath.Length + 1 : prefixPath.Length;
                    folderPaths.Add(folder[index..]);
                }
                else
                {
                    folderPaths.Add(folder);
                }
            }, token, CountListed(progress));
        }

        /// <summary>
        /// Populate foundFiles with files matching the pattern (* and ? wildcards, not case-sensitive, e.g., "*.ddb" or a file name)
        /// found by recursively descending the startFolder path, and return it (never null).
        /// Sub-folders that are never searched (see IsSkippedFolder) are always skipped; with ignoreSkippedFolders, so is
        /// startFolder itself if it's one of them. Each folder is listed once (see WalkFolderTree).
        /// If token is cancelled, it stops, returning what was found so far. progress (optional): the running total of files and folders listed.
        /// </summary>
        public static List<string> GetAllFilesInFoldersAndSubfoldersMatchingPattern(string startFolder, string pattern, bool ignoreSkippedFolders, List<string> foundFiles,
            CancellationToken token = default, IProgress<long> progress = null)
        {
            foundFiles ??= [];
            if (startFolder == null || string.IsNullOrEmpty(pattern))
            {
                // This should not happen, but just in case
                return foundFiles;
            }
            WalkFolderTree(startFolder, ignoreSkippedFolders, (folder, fileNames) =>
            {
                foreach (string fileName in fileNames)
                {
                    // Matched exactly: unlike Windows' own pattern matching, "*.ddb" doesn't also match e.g. "x.ddb-journal"
                    if (FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true))
                    {
                        foundFiles.Add(Path.Combine(folder, fileName));
                    }
                }
            }, token, CountListed(progress));
            return foundFiles;
        }

        /// <summary>
        /// Populate foundFiles with files matching the patternfound by recursively descending the folder path.
        /// </summary>
        public static List<string> GetAllImageAndVideoFilesInASingleFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || false == Directory.Exists(folder))
            {
                // This should not happen, but just in case
                return null;
            }

            try
            {
                List<string> foundFiles = [.. Directory.GetFiles(folder)];
                return FilesRemoveAllButImagesAndVideos(foundFiles);
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"GetAllImageAndVideoFilesInASingleFolder failed on '{folder}': {exception.Message}");
                return null;
            }
        }
        #endregion

        #region public static Method - GetFolders

        ///
        // Async wrapper around GetAllFoldersExceptBackupAndDeletedFolders
        public static async Task<List<string>> AsyncGetAllFoldersExceptBackupAndDeletedFolders(string rootFolderPath, string rootFolderPrefix)
        {
            // Get all the physcial folders under the root folder (excepting backups and deleted folders)
            return await Task.Run(() => GetAllFoldersExceptBackupAndDeletedFolders(rootFolderPath, [], rootFolderPrefix));
        }

        /// <summary>
        /// Populate folderPaths with all the folders and subfolders (from the root folder) excepting the Backup and Deleted folders
        /// </summary>
        /// <param name="folderRoot"></param>
        /// <param name="folderPaths"></param>
        /// <param name="prefixPath"></param>
        public static List<string> GetAllFoldersExceptBackupAndDeletedFolders(string folderRoot, List<string> folderPaths, string prefixPath)
        {
            // Check the arguments for null 
            if (folderPaths == null || folderRoot == null)
            {
                // this should not happen
                TracePrint.StackTrace(1);
                // throw new ArgumentNullException(nameof(folderPaths));
                // Not sure what happens if we have a null folderPaths, but we may as well try it.
                return folderPaths;
            }

            if (!Directory.Exists(folderRoot))
            {
                return folderPaths;
            }

            if (string.IsNullOrEmpty(prefixPath) == false)
            {
                int index = folderRoot.Length > prefixPath.Length + 1 ? prefixPath.Length + 1 : prefixPath.Length;
                string newPath = folderRoot[index..];
                if (false == string.IsNullOrWhiteSpace(newPath))
                {
                    folderPaths.Add(newPath);
                }
            }
            else
            {
                folderPaths.Add(folderRoot);
            }

            DirectoryInfo[] subDirs;
            // Recursively descend subfolders, collecting directory info on the way
            // Note that while folders without images are also collected, these will eventually be skipped when it is later scanned for images to load
            try
            {
                DirectoryInfo dirInfo = new(folderRoot);
                subDirs = dirInfo.GetDirectories();
            }
            catch
            {
                // It may fail if there is a permissions issue
                return folderPaths;
            }
            foreach (DirectoryInfo subDir in subDirs)
            {
                if (IsSkippedFolder(subDir.Name))
                {
                    continue;
                }
                // (This used to 'return' the recursive call, so only the first sub-folder of each folder was ever visited)
                GetAllFoldersExceptBackupAndDeletedFolders(subDir.FullName, folderPaths, prefixPath);
            }
            return folderPaths;
        }
        #endregion

        #region Public Static Methods - Get Missing Folders
        // For each missing folder (a relative path), find the folders under rootPath that may be where it is now.
        // Returns a dictionary where
        // - key is each missing relativePath,
        // - value is a (possibly empty) list of possible relative paths: first those with the same folder name (i.e., moved),
        //   then, if fileDatabase is given, those whose image and video files match the missing folder's (i.e., renamed - see AddFoldersMatchingByContents)
        // Folder names are compared regardless of capitalization, as Windows does.
        // If token is cancelled (e.g., by the busy indicator's Cancel button), it stops, returning an incomplete result: callers check the token.
        // progress (optional): the running total of files and folders listed while walking the folders.
        public static Dictionary<string, List<string>> TryGetMissingFolders(string rootPath, List<string> missingFolderPaths, FileDatabase fileDatabase = null, CancellationToken token = default,
            IProgress<long> progress = null)
        {
            if (missingFolderPaths == null)
            {
                return null;
            }
            List<string> allFolderPaths = [];
            GetAllFoldersContainingAnImageOrVideo(rootPath, allFolderPaths, rootPath, token, progress);
            Dictionary<string, List<string>> matchingFolders = [];
            if (token.IsCancellationRequested)
            {
                return matchingFolders;
            }
            foreach (string missingFolderPath in missingFolderPaths)
            {
                string missingFolderName = Path.GetFileName(missingFolderPath);
                matchingFolders.Add(missingFolderPath,
                    [.. allFolderPaths.Where(folderPath => string.Equals(missingFolderName, Path.GetFileName(folderPath), StringComparison.OrdinalIgnoreCase))]);
            }
            AddFoldersMatchingByContents(rootPath, allFolderPaths, matchingFolders, fileDatabase, token);
            return matchingFolders;
        }

        // As TryGetMissingFolders, but a folder with the same name is a possible match only if it has as many image and video files as
        // Timelapse has for the missing folder. Folders matching by contents are added as in TryGetMissingFolders.
        // If token is cancelled, it stops, returning an incomplete result: callers check the token.
        public static Dictionary<string, List<string>> TryGetMissingFoldersStringent(string rootPath, List<string> missingFolderPaths, FileDatabase fileDatabase, CancellationToken token = default)
        {
            if (missingFolderPaths == null || fileDatabase == null)
            {
                return null;
            }

            List<string> allFolderPaths = [];
            GetAllFoldersContainingAnImageOrVideo(rootPath, allFolderPaths, rootPath, token);
            Dictionary<string, List<string>> matchingFolders = [];
            foreach (string missingFolderPath in missingFolderPaths)
            {
                if (token.IsCancellationRequested)
                {
                    return matchingFolders;
                }
                // Count the number of entries in the database matching this relative path
                int countInDatabase = fileDatabase.CountAllFilesMatchingRelativePath(missingFolderPath);

                string missingFolderName = Path.GetFileName(missingFolderPath);
                List<string> matches = [];
                foreach (string oneFolderPath in allFolderPaths)
                {
                    // Only add a folder of the same name if it has the same number of images/videos in it.
                    if (string.Equals(missingFolderName, Path.GetFileName(oneFolderPath), StringComparison.OrdinalIgnoreCase)
                        && GetImageAndVideoFileNames(Path.Combine(rootPath, oneFolderPath)).Count == countInDatabase)
                    {
                        matches.Add(oneFolderPath);
                    }
                }
                matchingFolders.Add(missingFolderPath, matches);
            }
            AddFoldersMatchingByContents(rootPath, allFolderPaths, matchingFolders, fileDatabase, token);
            return matchingFolders;
        }

        // Find folders that may be missing folders renamed (e.g., in File Explorer), by their contents: a folder matches a missing folder
        // if its image and video files have exactly the names of the missing folder's files in the database (so also their number).
        // Only folders Timelapse has no files for are considered, as a renamed folder is one Timelapse doesn't know yet. That also
        // keeps it fast and avoids false matches, as most folders (with typical camera names like IMG0001.JPG) are already known.
        // Matches are added after any already in matchingFolders.
        private static void AddFoldersMatchingByContents(string rootPath, List<string> allFolderPaths, Dictionary<string, List<string>> matchingFolders, FileDatabase fileDatabase,
            CancellationToken token = default)
        {
            if (fileDatabase == null || matchingFolders.Count == 0)
            {
                return;
            }
            HashSet<string> foldersKnownToTimelapse = new(fileDatabase.GetDistinctValuesInColumn(DBTables.FileData, DatabaseColumn.RelativePath).Cast<string>(),
                StringComparer.OrdinalIgnoreCase);
            List<string> unknownFolders = [.. allFolderPaths.Where(folderPath => false == foldersKnownToTimelapse.Contains(folderPath))];
            if (unknownFolders.Count == 0)
            {
                return;
            }

            // The file names in each unknown folder, read only when needed
            Dictionary<string, HashSet<string>> fileNamesByUnknownFolder = [];
            // The missing folders each unknown folder matches by contents
            Dictionary<string, List<string>> missingFoldersByUnknownFolder = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string missingFolderPath, List<string> matches) in matchingFolders)
            {
                HashSet<string> missingFileNames = fileDatabase.GetFileNamesInRelativePath(missingFolderPath);
                if (missingFileNames.Count == 0)
                {
                    continue;
                }
                foreach (string unknownFolder in unknownFolders)
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }
                    if (matches.Contains(unknownFolder, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (false == fileNamesByUnknownFolder.TryGetValue(unknownFolder, out HashSet<string> fileNames))
                    {
                        fileNames = new(GetImageAndVideoFileNames(Path.Combine(rootPath, unknownFolder)), StringComparer.OrdinalIgnoreCase);
                        fileNamesByUnknownFolder.Add(unknownFolder, fileNames);
                    }
                    if (fileNames.SetEquals(missingFileNames))
                    {
                        if (false == missingFoldersByUnknownFolder.TryGetValue(unknownFolder, out List<string> missingFolders))
                        {
                            missingFolders = [];
                            missingFoldersByUnknownFolder.Add(unknownFolder, missingFolders);
                        }
                        missingFolders.Add(missingFolderPath);
                    }
                }
            }

            // Suggest a folder only if it matches just one missing folder. If it matches several (e.g., they all had IMG0001 to IMG0100),
            // contents can't tell which it is, and accepting it for more than one would put both folders' files in it
            foreach ((string unknownFolder, List<string> missingFolders) in missingFoldersByUnknownFolder)
            {
                if (missingFolders.Count == 1)
                {
                    matchingFolders[missingFolders[0]].Add(unknownFolder);
                }
            }
        }

        // The names of the image and video files in a folder (not its sub-folders), as Timelapse would load them; empty if it can't be read
        private static List<string> GetImageAndVideoFileNames(string folderPath)
        {
            try
            {
                return FilesRemoveAllButImagesAndVideos([.. Directory.EnumerateFiles(folderPath).Select(Path.GetFileName)]);
            }
            catch
            {
                return [];
            }
        }
        #endregion

        #region Public Static Methods - Search Folders
        /// <summary>
        /// Search for and return the relative path to all folders under the root folder that have a file with the same name as the fileName.
        /// </summary>
        /// <param name="rootFolder">the path to the root folder containing the template</param>
        /// <param name="fileName">the name of the file</param>
        /// <returns>List-Tuple-string,string- a list of tuples, each tuple comprising the RelativePath as Item1, and the File's name as Item2</returns>
        public static List<Tuple<string, string>> SearchForFoldersContainingFileName(string rootFolder, string fileName)
        {
            List<string> foundFiles = [];
            GetAllFilesInFoldersAndSubfoldersMatchingPattern(rootFolder, fileName, true, foundFiles);
            // strip off the root folder, leaving just the relative path/filename portion

            List<Tuple<string, string>> relativePathFileNameList = [];
            foreach (string foundFile in foundFiles)
            {
                Tuple<string, string, string> tuple = SplitFullPath(rootFolder, foundFile);
                if (null == tuple)
                {
                    continue;
                }
                relativePathFileNameList.Add(new(tuple.Item2, tuple.Item3));
            }
            return relativePathFileNameList;
        }
        #endregion

        #region Public Static Methods - Split Full Path
        // Given a root path (e.g., C:/user/timelapseStuff) and a full path e.g., C:/user/timelapseStuff/Sites/Camera1/img1.jpg), return
        // - a tuple as the root path, the relativePath, and the filename. e.g.,  C:/user/timelapseStuff, Sites/Camera1, img1.jpg)
        // - null if the arguments are null, or if the full path is outside of the root path (i.e., where the full path does not start with the root Path)
        public static Tuple<string, string, string> SplitFullPath(string rootPath, string fullPath)
        {
            if (fullPath == null || rootPath == null)
            {
                return null;
            }

            string directoryName = Path.GetDirectoryName(fullPath);
            if (directoryName == null)
            {
                // Should not happen, as only occurs when a path is in the root drive.
                // Shouldn't normally happen, i.e., Only happens if its a drive e.g., C:
                // NOt sure if this workaround works
                TracePrint.NullException(nameof(directoryName));
                directoryName = Path.GetPathRoot(fullPath);
            }

            if (false == directoryName!.StartsWith(rootPath))
            {
                return null;
            }
            string fileName = Path.GetFileName(fullPath);
            directoryName = directoryName.TrimEnd('\\');
            string relativePath = rootPath.Equals(directoryName) ? string.Empty : directoryName[(rootPath.Length + 1)..];
            return new(rootPath, relativePath, fileName);
        }
        #endregion

        #region Public Static Methods - Split Relative Path
        // ReSharper disable once UnusedMember.Global
        public static List<string> SplitRelativePath(string relativePath)
        {
            return [.. relativePath.Split('\\')];
        }

        public static List<string> SplitAsCascadingRelativePath(string relativePath)
        {
            if (relativePath == null)
            {
                return [];
            }
            string[] pathParts = relativePath.Split('\\');
            List<string> cascadingPathParts = [];
            string previousItem = string.Empty;
            foreach (string pathPart in pathParts)
            {
                string currentItem = string.IsNullOrWhiteSpace(previousItem)
                    ? pathPart
                    : $"{previousItem}\\{pathPart}";
                cascadingPathParts.Add(currentItem);
                previousItem = currentItem;
            }

            return cascadingPathParts;
        }

        #endregion

        #region Public Static Methods - TruncateFileNameForDisplay

        // Truncate a file name for display purposes to fit within the indicated length, adding ellipses as needed, preferably in the path section
        // An example returned value might be: C:\Users\Owner\Deskto…\Test sets\MergeLarge\foo\TimelapseData.ddb
        // Overload accepting a full file path — splits into directory and filename then delegates.
        public static string TruncateFileNameForDisplay(string fullPath, int length)
        {
            if (string.IsNullOrEmpty(fullPath)) return string.Empty;
            return TruncateFileNameForDisplay(Path.GetFileName(fullPath), Path.GetDirectoryName(fullPath) ?? string.Empty, length);
        }

        public static string TruncateFileNameForDisplay(string fileName, string path, int length)
        {
            if (fileName == null) return string.Empty;
            string newFile = Path.Combine(path, fileName);
            if (newFile.Length <= length)
            {
                // Its less than the length, so return it unchanged
                return newFile;
            }

            int fileNameLength = fileName.Length;
            if (fileNameLength > length)
            {
                // /The file name itself is longer than the length, so truncate it
                return $"…{fileName[^(length + 1)..]}";
            }
            // The file name length is less than the length, so truncate the path
            int desiredPathLength = length - fileNameLength - 2; // -1 for the path separator and ellipsis

            // Get the front half and the back half of the path, and stitch them together with an ellipsis in between
            int half = desiredPathLength / 2;
            string frontPath = path[..half];
            string backPath = path[^half..];
            string pathAfterTruncation = $"{frontPath}…{backPath}";
            return Path.Combine(pathAfterTruncation, fileName);

        }
        #endregion

        #region Public Static Methods - Get Path Parts
        // Given a relative path return the subfolder path after the first folder e.g., e.g. a\b\c returns b\c
        // If its a root folder, return "" as there are not folders after that e.g., a returns ""
        public static string GetRelativePathSubFolder(string path)
        {
            int indx = path.NthIndexOf(Path.DirectorySeparatorChar.ToString(), 1);
            if (indx == -1 || indx == path.Length)
            {
                return string.Empty;
            }

            return path[(indx + 1)..];
        }

        // Given a relative path return the first folder in the path e.g. e.g. a\b\c, returns a
        // If its a root folder, then just return that e.g., a returns a
        public static string GetRelativePathRootFolder(string path)
        {
            int indx = path.NthIndexOf(Path.DirectorySeparatorChar, 1);
            return indx == -1
                ? path // the path is just the root folder
                : path[..indx]; // trim off everything from the first path separator onwards
        }
        #endregion

        #region Public Static Methods - Find the difference between two paths
        // Find the difference between two paths (ignoring the file name, if any) and return it
        // For example, given:
        // path1 =    "C:\\Users\\Owner\\Desktop\\Test sets\\MergeLarge\\foo\\TimelapseData.ddb"
        // path2 =    "C:\\Users\\Owner\\Desktop\\Test sets\\MergeLarge" 
        // return     "foo"
        public static string GetDifferenceBetweenPathAndSubPath(string path1, string path2)
        {
            if (path1 == null || path2 == null)
            {
                return string.Empty;
            }

            // If its a file, strip the file name off the path
            path1 = File.GetAttributes(path1).HasFlag(FileAttributes.Directory)
                ? path1
                : Path.GetDirectoryName(path1);
            // If its a file, strip the file name off the path
            path2 = File.GetAttributes(path2).HasFlag(FileAttributes.Directory)
                ? path2
                : Path.GetDirectoryName(path2);


            if (String.CompareOrdinal(path1, path2) == 0)
            {
                // both paths are identical 
                return string.Empty;
            }


            return path1?.Length > path2?.Length
            ? path1.Replace(path2 + "\\", "")
            : path2?.Replace(path1 + "\\", "");

        }
        #endregion

        #region Public Static Methods - Various forms to get the full path of a file
        public static string GetFullPath(FileDatabase fileDatabase, ImageRow imageRow)
        {
            if (fileDatabase == null || imageRow == null)
            {
                return string.Empty;
            }
            return Path.Combine(fileDatabase.RootPathToImages, imageRow.RelativePath, imageRow.File);
        }

        public static string GetFullPath(string rootPath, ImageRow imageRow)
        {
            if (imageRow == null)
            {
                return string.Empty;
            }
            return Path.Combine(rootPath, imageRow.RelativePath, imageRow.File);
        }

        public static string GetFullPath(string rootPath, string relativePath, string fileName)
        {
            return Path.Combine(rootPath, relativePath, fileName);
        }
        #endregion

        #region  Public Static Methods - File/Folder tests
        /// <summary>
        /// // return true iff the file path ends with .jpg
        /// </summary>
        /// <param name="path"></param>
        /// <returns></returns>
        public static FileExtensionEnum GetFileTypeByItsExtension(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return FileExtensionEnum.IsNotImageOrVideo;
            }
            if (path.EndsWith(Constant.File.JpgFileExtension, StringComparison.InvariantCultureIgnoreCase))
            {
                return FileExtensionEnum.IsImage;
            }
            if (path.EndsWith(Constant.File.AviFileExtension, StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(Constant.File.Mp4FileExtension, StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(Constant.File.MovFileExtension, StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(Constant.File.ASFFileExtension, StringComparison.OrdinalIgnoreCase))
            {
                return FileExtensionEnum.IsVideo;
            }
            return FileExtensionEnum.IsNotImageOrVideo;
        }

        // Unused but keep for now in case it becomes useful at some point
        // Return true if a file with the given extension exists in the provided folder path
        //public static int CountFilesInFolderWithExtension(string folderPath, string extension)
        //{
        //    return Directory.GetFiles(folderPath, "*" + extension).Length;
        //}

        // Return true as soon as at least one image or video file is found anywhere in folderPath or its sub-folders.
        // Uses a lazily-evaluated enumeration so it stops at the first match instead of collecting every file first,
        // which matters if the folder tree is large.
        public static bool CheckFolderAndSubfoldersForAtLeastOneImageOrVideoFile(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || false == Directory.Exists(folderPath))
            {
                return false;
            }

            try
            {
                return Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories)
                    .Any(filePath => GetFileTypeByItsExtension(filePath) != FileExtensionEnum.IsNotImageOrVideo);
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"CheckFolderAndSubfoldersForAtLeastOneImageOrVideoFile failed on '{folderPath}': {exception.Message}");
                return false;
            }
        }
        #endregion

        #region Public Static Methods - Video files

        // Returns
        // - the actual video duration in seconds
        // Error cases:
        // - returns null if its not a video
        // - returns -1 if the file is missing
        // - retunrs 0 if it can't get the duration
        // 
        public static float? GetVideoDuration(string filePath)
        {
            // Make sure the file is a video file and that it actually exists
            if (false == Util.IsCondition.IsVideoExtension(filePath))
            {
                return null;
            }

            if (false == File.Exists(filePath))
            {
                return -1;
            }

            using ShellObject shell = ShellObject.FromParsingName(filePath);
            // alternatively: shell.Properties.GetProperty("System.Media.Duration");
            ShellProperty<ulong?> prop = shell?.Properties?.System?.Media.Duration;
            // Duration will be formatted as 00:44:08
            if (prop == null)
            {
                return 0;
            }
            string durationAsString = prop.FormatForDisplay(PropertyDescriptionFormatOptions.None);
            if (TimeSpan.TryParse(durationAsString, out TimeSpan duration))
            {
                return (float?)duration.TotalSeconds;
            }
            return 0;
        }
        #endregion

        #region Identify System folders, including the recycle bin
        public static bool IsFolderSystemOrHidden(string folderPath)
        {
            return IsFolderSystemOrHidden(new DirectoryInfo(folderPath).Attributes);
        }

        public static bool IsFolderSystemOrHidden(FileAttributes attributes)
        {

            return ((attributes & FileAttributes.System) == FileAttributes.System) ||
                   ((attributes & FileAttributes.Hidden) == FileAttributes.Hidden);
        }

        public static bool IsFolderPathADriveLetter(string path)
        {
            return Path.GetPathRoot(path) == path;
        }
        #endregion

        #region Generate file names
        // Generate a unique name if the file name already exists,
        // where it appends it with a number e.g., filename_1.extension
        // return true if the fileNname was changed
        public static bool GenerateFileNameIfNeeded(string path, string fileName, out string newFileName)
        {
            newFileName = fileName;
            string baseFileName = Path.GetFileNameWithoutExtension(newFileName);
            string extension = Path.GetExtension(fileName);
            string completeFilePath = Path.Combine(path, newFileName);
            int index = 0;
            while (File.Exists(completeFilePath) || Directory.Exists(completeFilePath))
            {
                // A file or folder with that name already exists, so generate a new file or folder name
                newFileName = $"{baseFileName}_{++index}{extension}";
                completeFilePath = Path.Combine(path, newFileName);
            }
            return index > 0;
        }
        #endregion

        #region Copy stream to file
        // Copy the file provided in the resource path to the file path
        // Checks to that file path (e.g., if the folder exists, there's a file already there, etc.)
        // should be done before invoking this
        // Return false if it can't be done
        // For example, the resource path could a file saved as a resource, e.g. something like: "pack://application:,,,/Resources/AlbertaMetadataStandardsOverview.rtf"
        public static bool CopyResourceToFile(string resourcePackPath, string filePath)
        {
            try
            {
                StreamResourceInfo standard = Application.GetResourceStream(new(resourcePackPath));
                using FileStream file = File.Create(filePath);
                if (standard?.Stream == null)
                {
                    return false;
                }

                byte[] buffer = new byte[8 * 1024];
                int len;
                while ((len = standard.Stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    file.Write(buffer, 0, len);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        #endregion

        #region DeleteFolder (Forced with retries)
        // Deleting a folder with Directory.Delete can fail if the OneDrive engine has a lock on the folder, even if there are no files in it.
        // This method first tries to strip off any Read-Only and cloud locks on the folder and its subfolders,
        // and then retries the delete operation a few times with a delay in between to give the OneDrive engine time to release its locks.
        public static bool TryForceDeleteDirectory(string targetDir, int maxRetries = 5, int delayMs = 200)
        {
            if (string.IsNullOrEmpty(targetDir) || !Directory.Exists(targetDir))
            {
                return true;
            }

            // Fast path: try a direct delete first — avoids per-file syscalls when files are normal
            try
            {
                Directory.Delete(targetDir, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Fast path failed — fall through to attribute-clearing slow path
            }

            // Slow path: strip ReadOnly/cloud locks then retry.
            // NOTE: Thread.Sleep blocks the calling thread; callers on the UI thread
            // should move this call to a background thread.
            try
            {
                CleanAttributesAndFiles(targetDir);
            }
            catch
            {
                // Ignore
            }

            for (int i = 0; i < maxRetries; i++)
            {
                try
                {
                    Directory.Delete(targetDir, true);
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (i == maxRetries - 1)
                    {
                        break;
                    }
                    Thread.Sleep(delayMs);
                }
            }
            return false;
        }

        private static void CleanAttributesAndFiles(string targetDir)
        {
            // Reset folder attributes (best-effort; ignore if the folder itself is locked)
            try
            {
                File.SetAttributes(targetDir, FileAttributes.Normal);
            }
            catch
            {
                // Ignore
            }

            // Process files: clear attributes then delete each file
            foreach (string file in Directory.EnumerateFiles(targetDir))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                }
                catch { /* Let the main Directory.Delete pick it up */ }
            }

            // Recurse into subdirectories
            foreach (string dir in Directory.EnumerateDirectories(targetDir))
            {
                CleanAttributesAndFiles(dir);
            }
        }
        #endregion

        #region Private (internal) methods
        // Remove, any files that 
        // - don't exactly match the desired image or video extension, 
        // - have a MacOSX hidden file prefix
        // When files from a MacOSX system are copied to Windows, it may produce 'hidden' files mirroring the valid files. 
        // These are prefixed by '._' and are not actually a valid image or video
        private static void FilesRemoveAllButImagesAndVideos(List<FileInfo> fileInfoList)
        {
            fileInfoList.RemoveAll(x => !(x.Name.EndsWith(Constant.File.JpgFileExtension, StringComparison.InvariantCultureIgnoreCase)
                                   || x.Name.EndsWith(Constant.File.AviFileExtension, StringComparison.InvariantCultureIgnoreCase)
                                   || x.Name.EndsWith(Constant.File.Mp4FileExtension, StringComparison.InvariantCultureIgnoreCase)
                                   || x.Name.EndsWith(Constant.File.MovFileExtension, StringComparison.InvariantCultureIgnoreCase)
                                   || x.Name.EndsWith(Constant.File.ASFFileExtension, StringComparison.InvariantCultureIgnoreCase))
                                   || x.Name.StartsWith(Constant.File.MacOSXHiddenFilePrefix, StringComparison.Ordinal));
        }

        private static List<string> FilesRemoveAllButImagesAndVideos(List<string> fileList)
        {
            fileList.RemoveAll(x => !(x.EndsWith(Constant.File.JpgFileExtension, StringComparison.InvariantCultureIgnoreCase)
                                          || x.EndsWith(Constant.File.AviFileExtension, StringComparison.InvariantCultureIgnoreCase)
                                          || x.EndsWith(Constant.File.Mp4FileExtension, StringComparison.InvariantCultureIgnoreCase)
                                          || x.EndsWith(Constant.File.MovFileExtension, StringComparison.InvariantCultureIgnoreCase)
                                          || x.EndsWith(Constant.File.ASFFileExtension, StringComparison.InvariantCultureIgnoreCase))
                                          || x.StartsWith(Constant.File.MacOSXHiddenFilePrefix, StringComparison.Ordinal));
            return fileList;
        }

        private static void GetAllImageAndVideoFilesInFolderAndSubfolders(string rootFolderPath, List<FileInfo> fileInfoList, List<string> foldersWithImagesOrVideos, int recursionLevel)
        {
            bool folderAddedToFolderList = false;
            // Check the arguments for null 
            if (fileInfoList == null)
            {
                // this should not happen
                TracePrint.StackTrace(1);
                // Not show what happens if we return with a null fileList, but its worth a shot
                // throw new ArgumentNullException(nameof(control));
                return;
            }

            int nextRecursionLevel = recursionLevel + 1;
            if (!Directory.Exists(rootFolderPath))
            {
                return;
            }

            DirectoryInfo directoryInfo = new(rootFolderPath);
            // If its a system or hidden folder, skip it. (drive letters are system folders!)
            if (IsFolderSystemOrHidden(directoryInfo.Attributes))
            {
                return;
            }
            foreach (string extension in new List<string> { Constant.File.JpgFileExtension, Constant.File.AviFileExtension, Constant.File.Mp4FileExtension, Constant.File.ASFFileExtension, Constant.File.MovFileExtension })
            {
                // GetFiles has a 'bug', where it can match an extension even if there are more letters after the extension. 
                // That is, if we are looking for *.jpg, it will not only return *.jpg files, but files such as *.jpgXXX
                FileInfo[] fileInfo = directoryInfo.GetFiles("*" + extension);
                if (fileInfo.Length > 0)
                {
                    if (false == folderAddedToFolderList)
                    {
                        // Since it has a video or image in it, add it to the folders list (but only once)
                        // TODO: Not perfect, as it may include folders with jpgxxx etc, but should be ok.
                        foldersWithImagesOrVideos.Add(rootFolderPath);
                        folderAddedToFolderList = true;
                    }
                    fileInfoList.AddRange(fileInfo);
                }
                //fileInfoList.AddRange(directoryInfo.GetFiles("*" + extension));
            }

            // Recursively descend subfolders
            DirectoryInfo[] subDirs;
            try
            {
                DirectoryInfo dirInfo = new(rootFolderPath);
                subDirs = dirInfo.GetDirectories();
            }
            catch
            {
                // It may fail if there is a permissions issue.
                return;
            }
            foreach (DirectoryInfo subDir in subDirs)
            {
                if (IsSkippedFolder(subDir.Name))
                {
                    continue;
                }
                GetAllImageAndVideoFilesInFolderAndSubfolders(subDir.FullName, fileInfoList, foldersWithImagesOrVideos, nextRecursionLevel);
            }

            if (recursionLevel == 0)
            {
                // After all recursion is complete, do the following (but only on the initial recursion level)
                // Because of that bug, we need to check for, and remove, any files that don't exactly match the desired extension
                // At the same time, we also remove MacOSX hidden files, if any
                FilesRemoveAllButImagesAndVideos(fileInfoList);
                if (fileInfoList.Count != 0)
                {
                    // ReSharper disable once RedundantAssignment
                    fileInfoList = [.. fileInfoList.OrderBy(file => file.FullName)];
                }
            }
        }
        #endregion
    }
}
