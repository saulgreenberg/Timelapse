using System;
using System.Collections.Generic;

namespace Timelapse.Undo
{
    /// <summary>
    /// Finds the rows that each update of a bulk write changes, so their old values can be read and recorded for undo.
    /// An update selects its rows by ID, or by File and RelativePath, or by File alone (e.g., a CSV import, where one
    /// CSV row can match several database rows, such as duplicates). Files are matched exactly as SQLite's '=' does
    /// on text: case-sensitively, and a missing (NULL) value never matches.
    /// </summary>
    public static class UndoRowMatcher
    {
        /// <summary>
        /// The IDs of the rows each update selects, in the same order as the updates, or null if some update's rows
        /// can't be identified (its Id and File are both null). An ID is taken as given; it may no longer exist.
        /// readAllRows supplies every row's ID, File and RelativePath. It is called at most once, and only if an update selects by File.
        /// </summary>
        public static List<long[]> Match(IReadOnlyList<(long? Id, string File, string RelativePath)> wheres,
                                         Func<IEnumerable<(long Id, string File, string RelativePath)>> readAllRows)
        {
            ArgumentNullException.ThrowIfNull(wheres);
            ArgumentNullException.ThrowIfNull(readAllRows);

            List<long[]> rows = new(wheres.Count);
            Dictionary<string, List<(long Id, string RelativePath)>> rowsByFile = null;
            foreach ((long? id, string file, string relativePath) in wheres)
            {
                if (id is long knownId)
                {
                    rows.Add([knownId]);
                    continue;
                }
                if (file == null)
                {
                    return null;
                }
                rowsByFile ??= GroupByFile(readAllRows());
                if (!rowsByFile.TryGetValue(file, out List<(long Id, string RelativePath)> candidates))
                {
                    rows.Add([]);
                    continue;
                }
                List<long> matches = new(candidates.Count);
                foreach ((long candidateId, string candidateRelativePath) in candidates)
                {
                    if (relativePath == null || (candidateRelativePath != null && string.Equals(candidateRelativePath, relativePath, StringComparison.Ordinal)))
                    {
                        matches.Add(candidateId);
                    }
                }
                rows.Add([.. matches]);
            }
            return rows;
        }

        private static Dictionary<string, List<(long Id, string RelativePath)>> GroupByFile(IEnumerable<(long Id, string File, string RelativePath)> allRows)
        {
            Dictionary<string, List<(long Id, string RelativePath)>> rowsByFile = new(StringComparer.Ordinal);
            foreach ((long id, string file, string relativePath) in allRows)
            {
                if (file == null)
                {
                    continue;
                }
                if (!rowsByFile.TryGetValue(file, out List<(long Id, string RelativePath)> list))
                {
                    list = [];
                    rowsByFile[file] = list;
                }
                list.Add((id, relativePath));
            }
            return rowsByFile;
        }
    }
}
