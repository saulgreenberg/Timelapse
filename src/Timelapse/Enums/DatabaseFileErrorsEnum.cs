namespace Timelapse.Enums
{
    public enum DatabaseFileErrorsEnum
    {
        Ok,
        OkButOpenedWithAnOlderTimelapseVersion,
        InvalidDatabase,
        PreVersion2300,
        IncompatibleVersionForMerging,
        IncompatibleVersion,
        UTCOffsetTypeExistsInUpgradedVersion,
        FileInSystemOrHiddenFolder,

        NotATimelapseFile,
        FileInRootDriveFolder,
        DoesNotExist,
        PathTooLong,
        Cancelled,
        InUse,              // another program kept the file locked
        Unreachable,        // the file couldn't be opened or read (e.g., a network or drive problem)

        // These results are used during merge or other recognition testing for incompatabilities
        TemplateElementsDiffer,
        TemplateElementsSameButOrderDifferent,
        DetectionCategoriesIncompatible,
        ClassificationCategoriesIncompatible,

        MetadataLevelsDiffer,
        MergeFailedDueToSQLiteQueryError,

    }
}
