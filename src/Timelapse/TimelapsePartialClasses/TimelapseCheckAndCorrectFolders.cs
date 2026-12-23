using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Util;
using TimelapseWpf.Toolkit;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    /// <summary>
    /// Methods to check for various missing folders and to ask the user to correct them if they are missing.
    /// These checks are requested during image set loading (see TimelapseImageSetLoading)
    /// </summary>
    public partial class TimelapseWindow
    {
        #region Private Methods - CheckAndUpdateRootFolderIfNeeded
        // Get the root folder name from the database, and check to see if its the same as the actual root folder.
        // If not, update it. 
        private static void CheckAndUpdateRootFolderIfNeeded(FileDatabase fileDatabase)
        {
            // Check the arguments for null 
            if (fileDatabase == null)
            {
                // this should not happen
                // Debug.Print("The fileDatabase was null and it shouldn't be");
                TracePrint.StackTrace(1);
                // No-op
                return;
            }
            string rootFolder = fileDatabase.ImageSet.RootFolderName;

            // retrieve and compare the db and actual root folder path names. While there really should be only one entry in the allRootFolderPaths,
            // we still do a check in case there is more than one. If even one entry doesn't match, we use that entry to ask the user if he/she
            // wants to update the root folder to match the actual location of the root folder containing the template, data and image files.
            string actualRootFolderName = fileDatabase.RootPathToDatabase.Split(Path.DirectorySeparatorChar).Last();
            if (false == rootFolder.Equals(actualRootFolderName))
            {
                fileDatabase.ImageSet.RootFolderName = actualRootFolderName;
                fileDatabase.UpdateSyncImageSetToDatabase();
            }
        }
        #endregion

        #region Private Static Check or Correct for Missing Folders including dialog
        /// <summary>
        /// If there are missing folders, search for possible matches and raise a dialog box asking the user to locate them
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="fileDatabase"></param>
        /// <param name="missingRelativePaths"></param>
        /// <returns>whether any folder are actually missing </returns>
        // Also used by the Folder editor (Find this missing folder...) for one missing folder.
        // busyIndicator: shows the search's progress, with Cancel (see RunSearchOfferingToLocateAsync); null if there's none.
        // Returns null if the user cancelled the search.
        internal static async Task<bool?> CorrectForMissingFoldersAsync(Window owner, FileDatabase fileDatabase, List<string> missingRelativePaths, BusyCancelIndicator busyIndicator)
        {
            // Abort if the arguments for null
            if (null == fileDatabase) return null;
            if (null == missingRelativePaths) return null;

            // We know that at least one or more folders are missing.
            // For each missing folder path, try to find all folders with the same name under the root folder.
            // (The image set's file count is roughly how many entries the search lists, for its progress.)
            // If the search takes a while, the user is offered to locate the missing folders themselves instead: the dialog below then
            // opens with no suggestions, and each folder is located by hand.
            long expectedEntries = await Task.Run(() => (long)fileDatabase.CountAllFilesMatchingSelectionCondition(Enums.FileSelectionEnum.All)).ConfigureAwait(true);
            (SearchOutcome outcome, Dictionary<string, List<string>> matchingFolderNames) = await RunSearchOfferingToLocateAsync(busyIndicator,
                "Looking for the missing folders. This can take several minutes for large image sets on network drives...",
                expectedEntries,
                (token, progress) => FilesFolders.TryGetMissingFolders(fileDatabase.RootPathToImages, missingRelativePaths, fileDatabase, token, progress),
                () => Dialogs.SearchTakingAWhileDialog(owner, "Looking for the missing folders",
                    "Timelapse is searching every folder in your image set for the missing folders.",
                    "Locate them yourself...",
                    "Stop searching, and locate each missing folder yourself in the next window.")).ConfigureAwait(true);
            switch (outcome)
            {
                case SearchOutcome.Cancelled:
                    return null;
                case SearchOutcome.LocateYourself:
                    // No suggestions: each missing folder is located by hand in the dialog below
                    matchingFolderNames = missingRelativePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(path => path, _ => new List<string>());
                    break;
            }

            // We want to show the normal cursor when we display dialog boxes, so save the current cursor so we can store it.
            Cursor cursor = Mouse.OverrideCursor;

            if (matchingFolderNames != null)
            {
                Mouse.OverrideCursor = null;
                // Present a dialog box that asks the user to locate the missing folders. It will show possible locations for each folder (if any).
                // The user can then confirm correct locations, manually set the locaton of those folders, or cancel altogether.
                MissingFoldersLocateAllFolders dialog = new(owner, fileDatabase.RootPathToImages, missingRelativePaths, matchingFolderNames, fileDatabase);
                bool? result = dialog.ShowDialog();

                if (result == true)
                {
                    // Get the updated folder locations and update the image database
                    Dictionary<string, string>  finalFileLocations = dialog.FinalFolderLocations;
                    foreach (string key in finalFileLocations.Keys)
                    {
                        ColumnTuple columnToUpdate = new(DatabaseColumn.RelativePath, finalFileLocations[key]);
                        ColumnTuplesWithWhere columnToUpdateWithWhere = new(columnToUpdate, key);
                        fileDatabase.UpdateFiles(columnToUpdateWithWhere);
                    }
                    fileDatabase.InvalidateAllFoldersCache();

                    // Similarly, update the folder location for each level database table if needed
                    if (null != fileDatabase.MetadataTablesByLevel)
                    {
                        // (A copy of the levels, as updating a level's rows reloads it in MetadataTablesByLevel)
                        foreach (int level in fileDatabase.MetadataTablesByLevel.Keys.ToList())
                        {
                            if (level == 1)
                            {
                                // Level 1 has no path, so no need to try to update it
                                continue;
                            }
                            foreach (string key in finalFileLocations.Keys)
                            {
                                // Get the path part for this level
                                List<string> oldPaths = FilesFolders.SplitAsCascadingRelativePath(key);
                                List<string> newPaths = FilesFolders.SplitAsCascadingRelativePath(finalFileLocations[key]);
                                // (The path part for level n is at index n-2, as level 1 is the root folder, which has no path part)
                                if (newPaths.Count <= level - 2 || oldPaths.Count <= level - 2)
                                {
                                    // the path doesn't have this level. It should, but..
                                    continue;
                                }
                                UpdateFolderDataForRelocatedFolder(fileDatabase, level, oldPaths[level - 2], newPaths[level - 2]);
                            }
                        }
                        //Update the metadataTable
                        fileDatabase.MetadataTableLoadRowsFromDatabase();
                    }
                    fileDatabase.UndoHistory.Clear("Missing folders were relocated");

                    Mouse.OverrideCursor = cursor;
                    return true;
                }
            }
            Mouse.OverrideCursor = cursor;
            return null; // Operaton aborted
        }

        // After files were relocated from the folder oldPathPart to newPathPart (their paths' parts for this level), make their folder data at
        // this level follow them, without giving any folder two sets of data or taking data from files that weren't relocated.
        // Folder data is never copied: each set belongs to one folder.
        // - if the new folder already has its own data, keep it: the files now get that data, as they are in that folder now
        // - otherwise, if the old folder has data and no files are left in it: move it to the new folder
        // - if other files are still in the old folder (e.g., only some of its sub-folders were relocated), it keeps its data, and the new
        //   folder has none at this level (its files show it as blank, to be filled in)
        private static void UpdateFolderDataForRelocatedFolder(FileDatabase fileDatabase, int level, string oldPathPart, string newPathPart)
        {
            if (string.Equals(oldPathPart, newPathPart, StringComparison.Ordinal)
                || false == fileDatabase.MetadataTablesByLevel.TryGetValue(level, out DataTableBackedList<MetadataRow> rows)
                || rows == null)
            {
                return;
            }
            bool HasRow(string path) => rows.Any(row => string.Equals(row[DatabaseColumn.FolderDataPath], path, StringComparison.OrdinalIgnoreCase));
            bool isCapitalizationOnly = string.Equals(oldPathPart, newPathPart, StringComparison.OrdinalIgnoreCase);
            if (false == HasRow(oldPathPart) || (false == isCapitalizationOnly && HasRow(newPathPart)))
            {
                return;
            }
            if (false == isCapitalizationOnly && fileDatabase.CountFilesInOrUnderFolder(oldPathPart) > 0)
            {
                return;
            }
            fileDatabase.MetadataUpdateFolderDataPath(level, oldPathPart, newPathPart);
            fileDatabase.MetadataTableLoadRowsFromDatabase(level);
        }

        /// <summary>
        /// A convenience wrapper function for checking for missing folders, and correcting them if they are missing
        /// </summary>
        /// returns 
        /// - true if folders were corrected, 
        /// - false if no folders are missing, 
        ///  - null if the operation was aborted for some reason, or the folders were missing but not updated..
        private static async Task<bool?> GetAndCorrectForMissingFoldersAsync(Window owner, FileDatabase fileDatabase, BusyCancelIndicator busyIndicator)
        {
            if (fileDatabase == null) return null;
            List<string> missingRelativePaths;
            try
            {
                missingRelativePaths = await RunFolderSearchAsync(busyIndicator, "Checking for missing folders...",
                    token => GetMissingFolders(fileDatabase, null, token)).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            return (missingRelativePaths.Count == 0) ? false : await CorrectForMissingFoldersAsync(owner, fileDatabase, missingRelativePaths, busyIndicator).ConfigureAwait(true);
        }

        // True while a folder search runs (see RunFolderSearchAsync), so a second one can't start meanwhile (e.g., from the keyboard,
        // which the busy indicator doesn't block)
        private static bool isFolderSearchRunning;

        // How RunSearchOfferingToLocateAsync ended
        internal enum SearchOutcome
        {
            Completed,          // the search finished: use its result
            LocateYourself,     // the user chose to locate what's wanted themselves (the search was stopped)
            Cancelled           // the user cancelled with the busy indicator's Cancel button (or another search was running)
        }

        // How long a search may run before the user is offered to locate what's wanted themselves. Long enough that searches on local
        // drives and small image sets (a fraction of a second) never show the offer.
        private static readonly TimeSpan OfferToLocateAfter = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Run a search of every folder in the image set in the background (it can't be told in advance whether it will be fast: that
        /// depends on the drive), with the busy indicator showing message, progress (if expectedEntries, roughly how many files and
        /// folders will be listed, is known) and a Cancel button. If it hasn't finished after OfferToLocateAfter, makeOfferDialog's dialog
        /// is shown (see Dialogs.SearchTakingAWhileDialog), offering to keep searching or to locate what's wanted yourself; it closes by
        /// itself if the search finishes meanwhile. Choosing to locate yourself stops the search.
        /// </summary>
        internal static async Task<(SearchOutcome Outcome, T Result)> RunSearchOfferingToLocateAsync<T>(BusyCancelIndicator busyIndicator, string message, long expectedEntries,
            Func<CancellationToken, IProgress<long>, T> search, Func<FormattedDialog> makeOfferDialog)
        {
            if (isFolderSearchRunning)
            {
                return (SearchOutcome.Cancelled, default);
            }
            isFolderSearchRunning = true;
            Cursor savedCursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = null;
            try
            {
                // A fresh cancellation source (the busy indicator's Cancel button cancels the global one), as an earlier operation could
                // have left it cancelled. Reset gives one; without a busy indicator, make one.
                if (busyIndicator == null)
                {
                    GlobalReferences.CancelTokenSource = new();
                }
                else
                {
                    busyIndicator.Reset(true);
                    busyIndicator.IsIndeterminate = expectedEntries <= 0;
                    busyIndicator.Percent = 0;
                    busyIndicator.Message = message;
                    busyIndicator.CancelButtonText = "Cancel";
                    busyIndicator.CancelButtonIsEnabled = true;
                }
                CancellationTokenSource cancelSource = GlobalReferences.CancelTokenSource;
                CancellationToken token = cancelSource.Token;
                Progress<long> progress = new(listed =>
                {
                    if (busyIndicator != null && expectedEntries > 0)
                    {
                        busyIndicator.Percent = Math.Min(99, listed * 100.0 / expectedEntries);
                        busyIndicator.Message = $"{message}{Environment.NewLine}Searched {listed:N0} of about {expectedEntries:N0} files and folders...";
                    }
                });
                Task<T> searchTask = Task.Run(() => search(token, progress));

                try
                {
                    if (await Task.WhenAny(searchTask, Task.Delay(OfferToLocateAfter)).ConfigureAwait(true) != searchTask)
                    {
                        // Taking a while: offer to locate it yourself. The offer closes by itself if the search finishes meanwhile
                        // (closing it means keep searching), whether that happens before or after it has appeared.
                        FormattedDialog offer = makeOfferDialog();
                        offer.Loaded += (_, _) =>
                        {
                            if (searchTask.IsCompleted)
                            {
                                offer.Close();
                            }
                        };
                        _ = searchTask.ContinueWith(_ => offer.Dispatcher.BeginInvoke(() =>
                        {
                            if (offer.IsLoaded)
                            {
                                offer.Close();
                            }
                        }), TaskScheduler.Default);
                        if (true == offer.BuildAndShowDialog() && false == searchTask.IsCompleted)
                        {
                            // Stop the search (it stops quietly, see FilesFolders.WalkFolderTree) and wait for it to end
                            cancelSource.Cancel();
                            await searchTask.ConfigureAwait(true);
                            return (SearchOutcome.LocateYourself, default);
                        }
                    }
                    T result = await searchTask.ConfigureAwait(true);
                    // A cancelled search stops quietly, with an incomplete result (see FilesFolders.WalkFolderTree)
                    return token.IsCancellationRequested
                        ? (SearchOutcome.Cancelled, default)
                        : (SearchOutcome.Completed, result);
                }
                catch (OperationCanceledException)
                {
                    return (SearchOutcome.Cancelled, default);
                }
                finally
                {
                    // Either way, leave a fresh cancellation source, as this one may have been cancelled to stop the search
                    if (busyIndicator != null)
                    {
                        busyIndicator.Reset(false);
                    }
                    else
                    {
                        GlobalReferences.CancelTokenSource = new();
                    }
                }
            }
            finally
            {
                Mouse.OverrideCursor = savedCursor;
                isFolderSearchRunning = false;
            }
        }

        /// <summary>
        /// Run a search of the folders under the root folder (which can take a while for large image sets, especially on network drives)
        /// in the background, so the window stays responsive. If busyIndicator is given, it shows message and a Cancel button that stops
        /// the search; otherwise the wait cursor shows. Throws OperationCanceledException if the user cancelled, or if another search
        /// is already running.
        /// </summary>
        internal static async Task<T> RunFolderSearchAsync<T>(BusyCancelIndicator busyIndicator, string message, Func<CancellationToken, T> search)
        {
            if (isFolderSearchRunning)
            {
                throw new OperationCanceledException("A folder search is already running.");
            }
            isFolderSearchRunning = true;
            Cursor savedCursor = Mouse.OverrideCursor;
            try
            {
                if (busyIndicator == null)
                {
                    Mouse.OverrideCursor = Cursors.Wait;
                    return await Task.Run(() => search(CancellationToken.None)).ConfigureAwait(true);
                }
                // Reset gives a fresh cancellation source (the busy indicator's Cancel button cancels the global one)
                busyIndicator.Reset(true);
                busyIndicator.IsIndeterminate = true;
                busyIndicator.Message = message;
                busyIndicator.CancelButtonText = "Cancel";
                busyIndicator.CancelButtonIsEnabled = true;
                CancellationToken token = GlobalReferences.CancelTokenSource.Token;
                try
                {
                    T result = await Task.Run(() => search(token)).ConfigureAwait(true);
                    // A search may return an incomplete result rather than throw when cancelled (e.g., GetMissingFolders)
                    token.ThrowIfCancellationRequested();
                    return result;
                }
                finally
                {
                    busyIndicator.Reset(false);
                }
            }
            finally
            {
                Mouse.OverrideCursor = savedCursor;
                isFolderSearchRunning = false;
            }
        }


        /// <summary>
        /// Returns a (possible empty) list of missing folders. This is done by by getting all relative paths and seeing if each folder actually exists.
        /// If underFolder is given, only that folder and its sub-folders are checked (used by the Folder editor for one missing folder).
        /// token (optional): checked before each folder, as checking many folders on a slow network drive can take a while. If it's
        /// cancelled, the check stops and the list is incomplete, so a caller passing a token must check it and ignore the list.
        /// </summary>
        // Each folder is checked with one small request (does it exist?), with no listing, so this is fast for the usual tens to hundreds
        // of folders. When a folder is missing, its parent folders are checked too (only then, so nothing extra is asked when nothing is
        // missing): if one of them is missing, every folder under it is missing as well, so those aren't asked about one by one (e.g., a
        // whole site folder with many camera folders was moved). Works whether images are only in the lowest folders or not.
        internal static List<string> GetMissingFolders(FileDatabase fileDatabase, string underFolder = null, CancellationToken token = default)
        {
            List<object> allRelativePaths = fileDatabase.GetDistinctValuesInColumn(DBTables.FileData, DatabaseColumn.RelativePath);
            List<string> missingRelativePaths = [];
            // Parent folders found missing, or found to exist, while looking up from a missing folder (relative paths)
            HashSet<string> missingParents = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> existingParents = new(StringComparer.OrdinalIgnoreCase);
            foreach (string relativePath in allRelativePaths.Cast<string>())
            {
                if (token.IsCancellationRequested)
                {
                    return missingRelativePaths;
                }
                if (underFolder != null && false == FileDatabase.IsSameOrUnderFolder(relativePath, underFolder))
                {
                    continue;
                }
                if (IsUnderAnyOf(relativePath, missingParents))
                {
                    // A folder above it is missing, so it is too
                    missingRelativePaths.Add(relativePath);
                    continue;
                }
                if (Directory.Exists(Path.Combine(fileDatabase.RootPathToImages, relativePath)))
                {
                    continue;
                }
                missingRelativePaths.Add(relativePath);

                // Look up from the missing folder until a folder that exists, noting the missing ones
                string parent = Path.GetDirectoryName(relativePath);
                while (false == string.IsNullOrEmpty(parent) && false == existingParents.Contains(parent) && false == missingParents.Contains(parent))
                {
                    if (Directory.Exists(Path.Combine(fileDatabase.RootPathToImages, parent)))
                    {
                        existingParents.Add(parent);
                        break;
                    }
                    missingParents.Add(parent);
                    parent = Path.GetDirectoryName(parent);
                }
            }
            return missingRelativePaths;
        }

        // Whether relativePath is under (not the same as) any of the folders (relative paths)
        private static bool IsUnderAnyOf(string relativePath, HashSet<string> folders)
        {
            if (folders.Count == 0)
            {
                return false;
            }
            for (string parent = Path.GetDirectoryName(relativePath); false == string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                if (folders.Contains(parent))
                {
                    return true;
                }
            }
            return false;
        }
        #endregion
    }
}
