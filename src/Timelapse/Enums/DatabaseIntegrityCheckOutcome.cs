namespace Timelapse.Enums
{
    // What the Help/Utilities "Check database integrity" found (see TimelapseWindow.CheckDatabaseIntegrityAsync)
    public enum DatabaseIntegrityCheckOutcome
    {
        Ok,             // The database passed the check
        ProblemsFound,  // The check found damage, or SQLite says the file is damaged or isn't a database
        Empty,          // The file is empty, so it holds no data
        InUse,          // Another program kept the file locked, so it couldn't be checked (which doesn't mean it's damaged)
        Unreachable,    // The file couldn't be opened or read (e.g., a network drive), so it couldn't be checked
        Cancelled       // The user cancelled the check
    }
}
