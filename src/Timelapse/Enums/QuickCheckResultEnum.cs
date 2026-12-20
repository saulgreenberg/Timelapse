namespace Timelapse.Enums
{
    // The result of checking a database file's integrity (SQLiteWrapper.PragmaQuickCheck)
    public enum QuickCheckResultEnum
    {
        Ok,         // The database passed the check
        Corrupt,    // The database failed the check, or couldn't be read: it may be corrupt
        Busy,       // Another program kept the database locked (busy) until the retries ran out: it couldn't be checked, which doesn't mean it's corrupt
        Cancelled   // The database passed the check, but the user cancelled opening it before it was upgraded (see FileDatabase.UpgradeDatabasesAndCompareTemplates)
    }
}
