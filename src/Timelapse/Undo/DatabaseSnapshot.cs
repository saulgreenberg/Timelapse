using System.Collections.Generic;

namespace Timelapse.Undo
{
    /// <summary>
    /// Copies of the whole database file from just before and just after an action too large or complex to record field by field
    /// (e.g., checking in databases). Undoing the action puts the before copy in place of the database, and redoing it the after copy.
    /// CheckedInPaths: the databases checked in, each relative to the root folder (for showing in the Undo/Redo window).
    /// </summary>
    public sealed record DatabaseSnapshot(string BeforePath, string AfterPath, IReadOnlyList<string> CheckedInPaths = null);
}
