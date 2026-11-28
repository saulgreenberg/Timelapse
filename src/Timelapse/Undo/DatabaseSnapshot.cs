using System.Collections.Generic;

namespace Timelapse.Undo
{
    /// <summary>
    /// Copies of the whole database file from just before and just after an action too large or complex to record field by field
    /// (e.g., checking in databases). Undoing the action puts the before copy in place of the database, and redoing it the after copy.
    /// CheckedInPaths: the databases checked in, each relative to the root folder (for showing in the Undo/Redo window).
    /// </summary>
    public sealed record DatabaseSnapshot(string BeforePath, string AfterPath, IReadOnlyList<string> CheckedInPaths = null)
    {
        // The bounding box display threshold stored in the database before and after the action (null if unknown).
        // A check-in resets it, but the user may change it afterwards: comparing the database's threshold with the one the action left
        // tells which, so that undoing or redoing keeps a threshold the user set rather than going back to the copy's.
        // Updated by each undo and redo, as they can keep a threshold the copy didn't have.
        public float? BoundingBoxThresholdBefore { get; set; }
        public float? BoundingBoxThresholdAfter { get; set; }
    }
}
