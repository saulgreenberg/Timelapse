using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Timelapse.Constant;
using Timelapse.Controls;
using Timelapse.ControlsMetadata;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.Images;
using Timelapse.Recognition;
using Timelapse.SearchingAndSorting;
using Timelapse.Standards;
using Timelapse.Util;
using Control = Timelapse.Constant.Control;
using File = System.IO.File;
using Path = System.IO.Path;

namespace Timelapse.Database
{
    // FileDatabase manages the Timelapse data held in datatables and the .ddb files.
    // It also acts as a go-between with the database, where it forms Timelapse-specific SQL requests to the SQL wrapper
    public partial class FileDatabase : CommonDatabase
    {
        #region Private variables

        private DataGrid boundGrid;
        private bool disposed;
        private DataRowChangeEventHandler onFileDataTableRowChanged;

        // These two dictionaries mirror the contents of the detectionCategory and classificationCategory database table
        // for faster access
        public Dictionary<string, string> detectionCategoriesDictionary;
        public Dictionary<string, string> classificationCategoriesDictionary;
        public Dictionary<string, string> classificationDescriptionsDictionary;
        public DataTable detectionDataTable; // Mirrors the database detection table
        #endregion

        #region Properties

        // The current file selection (All, Custom, etc.)
        public FileSelectionEnum FileSelectionEnum { get; set; } = FileSelectionEnum.All;
        public CustomSelection CustomSelection { get; set; }

        /// <summary>Gets the file name of the database on disk.</summary>
        public string FileName { get; private set; }

        /// <summary>Get the complete path to the folder containing the images.</summary>
        public string RootPathToImages { get; }
        /// <summary>Get the complete path to the folder containing the database files.</summary>
        public string RootPathToDatabase { get; }

        public Dictionary<string, string> DataLabelFromStandardControlType { get; }

        public Dictionary<string, FileTableColumn> FileTableColumnsByDataLabel { get; }

        // contains the results of the data query
        public FileTable FileTable { get; private set; }

        public ImageSetRow ImageSet { get; private set; }

        // A list of potential shortcuts found to the image folder. If there is only one, then its a valid shortcut
        public List<string> ShortcutFoldersFound { get; }

        // True if updating the database to match a changed template failed (leaving it unchanged) and the user chose to cancel opening it
        public bool TemplateUpdateCancelled { get; private set; }

        // Whether a shortcut to the image folder is being
        public bool IsShortcutToImageFolder { get; private set; }
        // contains the markers
        public DataTables.DataTableBackedList<MarkerRow> Markers { get; private set; }

        // contains the current metadata tables by level
        public Dictionary<int, DataTables.DataTableBackedList<MetadataRow>> MetadataTablesByLevel { get; private set; }

        // Return the selected folder (if any)
        public string GetSelectedFolder
        {
            get
            {
                if (CustomSelection == null)
                {
                    return string.Empty;
                }

                return CustomSelection.GetRelativePathFolder;
            }
        }

        // Get all the relative paths in the current selection from the FileTable
        public IEnumerable<string> GetRelativePathsInCurrentSelection
        {
            get { return field ??= this.FileTable.Select(o => o.RelativePath).Distinct(); }
            private set;
        }

        #endregion

        #region Create or Open the Database

        public FileDatabase(string filePath, bool useShortcuts)
                    : base(filePath)
        {
            DataLabelFromStandardControlType = [];
            disposed = false;
            RootPathToDatabase = Path.GetDirectoryName(filePath);
            if (useShortcuts == false)
            {
                RootPathToImages = RootPathToDatabase;
                this.ShortcutFoldersFound = null;
            }
            else
            {
                // Get the shortcuts. If we have one, we can use that. If we have more than one, we have a problem
                List<string> shortcutPathsToImages = ShortcutFiles.GetUniqueFolderTargetsFromPath(RootPathToDatabase);
                if (shortcutPathsToImages.Count == 0)
                {
                    // No shortcuts, so use the root folder to search for images
                    RootPathToImages = RootPathToDatabase;
                }
                else if (shortcutPathsToImages.Count == 1)
                {
                    // We have a single shortcut, which means we should use that for our images.
                    // By setting MultipleShortcuts to the destination folder paths, higher level callers can examine that
                    // to see if there are multiple shortcuts, and if so abort and generate an error dialog.
                    RootPathToImages = shortcutPathsToImages[0];
                    this.ShortcutFoldersFound = shortcutPathsToImages;
                    this.IsShortcutToImageFolder = true;
                }
                else if (shortcutPathsToImages.Count > 1)
                {
                    // We have multiple shortcuts, which is a problem as we don't know what folder to use for our images.
                    // By setting MultipleShortcuts to the destination folder paths, higher level callers can examine that
                    // to see if there are multiple shortcuts, and if so abort and generate an error dialog.
                    RootPathToImages = RootPathToDatabase; //likely not needed as we will be aborting...
                    this.ShortcutFoldersFound = shortcutPathsToImages;
                }
            }

            FileName = Path.GetFileName(filePath);
            FileTableColumnsByDataLabel = [];
        }

        public static async Task<FileDatabase> CreateEmptyDatabase(string ddbFilePath, CommonDatabase templateDatabase)
        {
            // The ddbFilePath
            FilesFolders.TryDeleteFileIfExists(ddbFilePath);

            // initialize the database if it's newly created
            FileDatabase fileDatabase = new(ddbFilePath, false);
            await fileDatabase.OnDatabaseCreatedAsync(templateDatabase).ConfigureAwait(true);
            return fileDatabase;
        }

        public static async Task<FileDatabase> CreateOrOpenAsync(string filePath, CommonDatabase templateDatabase, CustomSelectionOperatorEnum customSelectionTermCombiningOperator, TemplateSyncResults templateSyncResults, bool backupFileJustMade, bool checkForShortcuts)
        {
            // check for an existing database before instantiating the database as SQL wrapper instantiation creates the database file
            bool populateDatabase = !File.Exists(filePath);

            FileDatabase fileDatabase = new(filePath, checkForShortcuts);
            if (fileDatabase.ShortcutFoldersFound is { Count: > 1 })
            {
                // Multiple shortcuts are present, so we don't know what folder to use for our image set.
                // Abort where the error will be handled by a higher level caller
                return fileDatabase;
            }
            if (backupFileJustMade)
            {
                // if a backup of the db was very recently made, we just update it in this version to avoid doubly creating a backup file
                // a bit of a hack, but it works.
                fileDatabase.mostRecentBackup = DateTime.Now;
            }
            if (populateDatabase)
            {
                // initialize the database if it's newly created
                await fileDatabase.OnDatabaseCreatedAsync(templateDatabase).ConfigureAwait(true);
            }
            else
            {
                // if it's an existing database check if it needs updating to current structure and load data tables
                if (false == await fileDatabase.OnExistingDatabaseOpenedAsync(templateDatabase, templateSyncResults).ConfigureAwait(true))
                {
                    // The template update failed and the user cancelled. Abort where the caller handles it
                    fileDatabase.TemplateUpdateCancelled = true;
                    return fileDatabase;
                }
            }

            // ensure all tables have been loaded from the database
            if (fileDatabase.ImageSet == null)
            {
                fileDatabase.ImageSetLoadFromDatabase();
            }
            if (fileDatabase.Markers == null)
            {
                fileDatabase.MarkersLoadRowsFromDatabase();
            }

            // Load the various metadata info and template structures from their corresponding tables
            await fileDatabase.LoadMetadataControlsAndInfoFromTemplateTDBSortedByControlOrderAsync();
            if (fileDatabase.MetadataTablesByLevel == null)
            {
                fileDatabase.MetadataTableLoadRowsFromDatabase();
            }

            fileDatabase.CustomSelection = new(fileDatabase.Controls, customSelectionTermCombiningOperator);
            if (false == fileDatabase.PopulateDataLabelMaps())
            {
                // This happens if there is an unrecognized Control type
                return null;
            }

            // Recreate the indexes if they don't exist
            // This could happen as a result of upgrading to 2.3 or on a checked out database (as the indexes aren't created there).
            fileDatabase.IndexCreateForFileAndRelativePathIfNeeded();
            if (fileDatabase.DetectionsExists())
            {
                fileDatabase.IndexCreateForDetectionsIfNeeded();
            }
            return fileDatabase;
        }

        /// <summary>
        /// Make an empty Data Table based on the information in the Template Table.
        /// Assumes that the database has already been opened and that the Template Table is loaded, where the DataLabel always has a valid value.
        /// Then create both the ImageSet table and the Markers table
        /// </summary>
        protected override async Task OnDatabaseCreatedAsync(CommonDatabase existingTemplateDatabase)
        {
            // copy the template's TemplateTable
            await base.OnDatabaseCreatedAsync(existingTemplateDatabase).ConfigureAwait(true);

            // Create the DataTable from the template
            // First, define the creation string based on the contents of the template. 
            List<SchemaColumnDefinition> schemaColumnDefinitions = [new(DatabaseColumn.ID, Sql.CreationStringPrimaryKey)];
            foreach (ControlRow control in Controls)
            {
                schemaColumnDefinitions.Add(CreateFileDataColumnDefinition(control));
            }
            SqlOperationResult createFileDataResult = Database.CreateTable(DBTables.FileData, schemaColumnDefinitions);
            if (!createFileDataResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in OnDatabaseCreatedAsync (FileData CreateTable)", this.FilePath, createFileDataResult);
                return;
            }

            // Create the ImageSetTable and initialize a single row in it
            schemaColumnDefinitions.Clear();
            schemaColumnDefinitions.Add(new(DatabaseColumn.ID, Sql.CreationStringPrimaryKey));  // It begins with the ID integer primary key
            schemaColumnDefinitions.Add(new(DatabaseColumn.RootFolder, Sql.Text, string.Empty));
            schemaColumnDefinitions.Add(new(DatabaseColumn.Log, Sql.Text, DatabaseValues.ImageSetDefaultLog));
            schemaColumnDefinitions.Add(new(DatabaseColumn.MostRecentFileID, Sql.Text));
            schemaColumnDefinitions.Add(new(DatabaseColumn.VersionCompatibility, Sql.Text));  // Records the highest Timelapse version number ever used to open this database
            schemaColumnDefinitions.Add(new(DatabaseColumn.BackwardsCompatibility, Sql.Text));  // Records the earliest Timelapse version number that is backwards compatible with this database
            schemaColumnDefinitions.Add(new(DatabaseColumn.SortTerms, Sql.Text, DatabaseValues.DefaultSortTerms));        // A JSON description of the sort terms
            schemaColumnDefinitions.Add(new(DatabaseColumn.SearchTerms, Sql.Text, DatabaseValues.DefaultSearchTerms));        // A JSON description of the search terms
            schemaColumnDefinitions.Add(new(DatabaseColumn.QuickPasteTerms, Sql.Text));        // A comma-separated list of 4 sort terms
            schemaColumnDefinitions.Add(new(DatabaseColumn.BoundingBoxDisplayThreshold, Sql.Real, RecognizerValues.BoundingBoxDisplayThresholdDefault));        // A comma-separated list of 4 sort terms
            schemaColumnDefinitions.Add(new(DatabaseColumn.Standard, Sql.Text, string.Empty));        // The standard used to create the template, if any
            schemaColumnDefinitions.Add(new(DatabaseColumn.FolderSearchTerms, Sql.Text, string.Empty));        // A JSON description of the folder metadata search terms
            SqlOperationResult createImageSetResult = Database.CreateTable(DBTables.ImageSet, schemaColumnDefinitions);
            if (!createImageSetResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in OnDatabaseCreatedAsync (ImageSet CreateTable)", this.FilePath, createImageSetResult);
                return;
            }

            // Populate the data for the image set with defaults
            // VersionCompatabily
            Version timelapseCurrentVersionNumber = VersionChecks.GetTimelapseCurrentVersionNumber();
            List<ColumnTuple> columnsToUpdate =
            [
                new(DatabaseColumn.RootFolder, Path.GetFileName(RootPathToDatabase)),
                new(DatabaseColumn.Log, DatabaseValues.ImageSetDefaultLog),
                new(DatabaseColumn.MostRecentFileID, DatabaseValues.InvalidID),
                //new ColumnTuple(Constant.DatabaseColumn.Selection, allImages.ToString()),
                new(DatabaseColumn.VersionCompatibility, timelapseCurrentVersionNumber.ToString()),
                new(DatabaseColumn.BackwardsCompatibility, Constant.DatabaseValues.VersionNumberBackwardsCompatible),
                new(DatabaseColumn.SortTerms, DatabaseValues.DefaultSortTerms),
                new(DatabaseColumn.SearchTerms, DatabaseValues.DefaultSearchTerms),
                new(DatabaseColumn.QuickPasteTerms, DatabaseValues.DefaultQuickPasteJSON),
                new(DatabaseColumn.Standard, existingTemplateDatabase.GetTemplateStandard())
            ];
            List<List<ColumnTuple>> insertionStatements = [columnsToUpdate];
            SqlOperationResult insertResult = Database.Insert(DBTables.ImageSet, insertionStatements);
            if (!insertResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in OnDatabaseCreatedAsync (ImageSet insert)", this.FilePath, insertResult);
                return;
            }

            ImageSetLoadFromDatabase();

            // create the Files table
            // This is necessary as files can't be added unless the Files Column is available.  Thus SelectFiles() has to be called after the ImageSetTable is created
            // so that the selection can be persisted.
            await SelectFilesAsync(FileSelectionEnum.All).ConfigureAwait(true);

            BindToDataGrid();

            // Create the MarkersTable and initialize it from the template table
            // TODO: SHOULDN'T MARKERS TABLE BE A FOREIGN KEY??? TO CHECK WHY NOT
            schemaColumnDefinitions.Clear();
            schemaColumnDefinitions.Add(new(DatabaseColumn.ID, Sql.CreationStringPrimaryKey));  // It begins with the ID integer primary key
            foreach (ControlRow control in Controls)
            {
                if (control.Type.Equals(Control.Counter))
                {
                    schemaColumnDefinitions.Add(new(control.DataLabel, Sql.Text, string.Empty));
                }
            }
            SqlOperationResult createMarkersResult = Database.CreateTable(DBTables.Markers, schemaColumnDefinitions);
            if (!createMarkersResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in OnDatabaseCreatedAsync (Markers CreateTable)", this.FilePath, createMarkersResult);
            }
        }

        // Returns false if the user cancelled opening the database after a failed template update
        protected async Task<bool> OnExistingDatabaseOpenedAsync(CommonDatabase templateDatabase, TemplateSyncResults templateSyncResults)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(templateDatabase, nameof(templateDatabase));
            ThrowIf.IsNullArgument(templateSyncResults, nameof(templateSyncResults));

            // Perform TemplateTable initializations.
            await base.LoadControlsFromTemplateDBSortedByControlOrderAsync();

            // Condition 1: using old ddb template?
            if (false == templateSyncResults.UseTdbTemplate)
            {
                // Since we are using the ddb template, we don't have to do anything else here.
                return true;
            }

            // Since we are going to update things, we should try to create a backup.
            CreateBackupIfNeeded();

            // Update the database to match the template all-or-nothing, so that neither Timelapse nor any other program
            // ever sees a half-updated database, e.g., if a network glitch interrupts the update.
            while (true)
            {
                SqlOperationResult updateResult = await Database.RunAtomicallyAsync(
                    () => UpdateDatabaseToMatchTemplateAsync(templateDatabase, templateSyncResults)).ConfigureAwait(true);
                if (updateResult.Success)
                {
                    break;
                }

                // The database is unchanged, but the in-memory controls may reflect part of the abandoned update, so reload them
                AppLog.Error($"OnExistingDatabaseOpenedAsync: updating '{this.FilePath}' to match the template failed and was rolled back. {updateResult.ErrorMessage}", updateResult.Exception);
                await base.LoadControlsFromTemplateDBSortedByControlOrderAsync();
                await LoadMetadataControlsAndInfoFromTemplateTDBSortedByControlOrderAsync();

                TemplateUpdateFailedChoiceEnum choice = Dialogs.TemplateUpdateFailedDialog(GlobalReferences.MainWindow, this.FilePath, updateResult);
                if (choice == TemplateUpdateFailedChoiceEnum.TryAgain)
                {
                    // Repeat the update with the same wizard choices, which are all held in templateSyncResults
                    continue;
                }
                if (choice == TemplateUpdateFailedChoiceEnum.UseOriginalTemplate)
                {
                    templateSyncResults.UseTdbTemplate = false;
                    return true;
                }
                return false;
            }

            // Version 2.3.3.0 changed how recognition tables are managed.
            // Update those tables to their new format if needed.
            // This is outside the atomic update as it VACUUMs, which cannot be done inside a transaction.
            this.UpdateOldStyleRecognitionTablesIfNeeded();

            // Version 2.3
            this.RepairClassificationCategoriesIfNeeded();
            return true;
        }

        // Update the template, data and level tables in the database to match the template, as chosen in templateSyncResults.
        // This must only be run inside Database.RunAtomicallyAsync: a failure returns its result rather than showing a dialog,
        // and the atomic scope then rolls back everything done so far.
        private async Task<SqlOperationResult> UpdateDatabaseToMatchTemplateAsync(CommonDatabase templateDatabase, TemplateSyncResults templateSyncResults)
        {
            SqlOperationResult Failed(string context, SqlOperationResult result)
            {
                AppLog.Warning($"UpdateDatabaseToMatchTemplateAsync: {context}. {result.ErrorMessage}");
                return result;
            }

            // PART 1. Update the various template tables as needed

            // Condition 2: Using new template, where template and/metadata tables need updating
            // If directed to use the template / metadata templates found in the template database, replace those tables in the ddb
            // with the ones in the tdb. We do this by first dropping those tables, and then recreating the database. 
            // check and repair differences between the .tdb and .ddb template tables due to  missing or added controls 
            // If we don't replace the tables, then check to see if we should update the MetadataInfo table guids to make them
            // the same as in the new template. We only do this if the aliases and levels are the same and if at least one guid differs.
            bool isDatabaseRecreated = false;
            if (templateSyncResults.SyncRequiredAsDataLabelsDiffer)
            {
                // DataLabels between the TemplateTable in the .tdb and .ddb database differ.
                // Update the .ddb Template table by dropping the .ddb template tables and replacing it with the ones in the .tdb table.
                SqlOperationResult dropResult = Database.DropTable(DBTables.Template);
                if (!dropResult.Success)
                {
                    return Failed("DropTable failed in OnExistingDatabaseOpenedAsync (Template)", dropResult);
                }
                isDatabaseRecreated = true;
            }
            if (templateSyncResults.SyncRequiredAsFolderLevelsDiffer && false == templateSyncResults.InfoHierarchyIncompatibleDifferences)
            {
                SqlOperationResult dropMetaResult = Database.ExecuteNonQueryWithRollback(
                    [Sql.PragmaForeignKeysOff],
                    [
                        Sql.DropTableIfExists + DBTables.MetadataTemplate,
                        Sql.DropTableIfExists + DBTables.MetadataInfo
                    ],
                    [Sql.PragmaForeignKeysOn]);
                if (!dropMetaResult.Success)
                {
                    return Failed("DropTable failed in OnExistingDatabaseOpenedAsync (MetadataTemplate/MetadataInfo)", dropMetaResult);
                }
                isDatabaseRecreated = true;

            }
            else if (templateSyncResults.SyncRequiredToUpdateInfoTableGuids)
            {
                // We can keep the MetadataInfo table as is (as it hasn't been dropped), but we should update the guids to match what is in the template
                // since at least one guid differs but the aliases at each level are the same.
                if (null != templateDatabase.MetadataInfo)
                {
                    List<ColumnTuplesWithWhere> updateQueryList = [];
                    foreach (MetadataInfoRow row in templateDatabase.MetadataInfo)
                    {
                        ColumnTuplesWithWhere ctww = new();
                        ctww.SetWhere(new ColumnTuple(Control.Level, row.Level));
                        ctww.Columns.Add(new(Control.Guid, row.Guid)); // Populate the data 
                        updateQueryList.Add(ctww);
                    }
                    SqlOperationResult updateResult = Database.Update(DBTables.MetadataInfo, updateQueryList);
                    if (!updateResult.Success)
                    {
                        return Failed("The problem occurred in OnExistingDatabaseOpenedAsync (MetadataInfo update)", updateResult);
                    }
                }
            }

            if (isDatabaseRecreated)
            {
                // Since the template in the ddb has been completely replaced, there is no need to check if a sync is 
                // required by other differences between the controls
                await base.OnDatabaseCreatedAsync(templateDatabase).ConfigureAwait(true);

                // If a new Metadata level was added at the end, we have to create the table(s) representing it
                if (templateSyncResults.InfoHierarchyTdbDiffersOnlyWithAppendedLevels)
                {
                    CreateFolderMetadataTablesIfNeeded();
                }
            }
            // At this point, we should have the final filled-in tables, including the Template, FolderDataInfo, FolderDataTemplateTable, and actual Levels tables

            // PART 2. Update the various Data and Levels tables as needed if controls have changed

            // Condition 1: Deleted Controls (for the image level only)
            // The ddb template tables contain one or more controls not found in the tdb template tables.
            // That is, .ddb DataTable contain one or more columns that now have no corresponding control 
            // Action: Delete those data columns from the DataTable and/or Levels tables
            int countOfLevelTablesDeleted = 0;
            foreach (KeyValuePair<int, List<string>> kvp in templateSyncResults.DataLabelsToDeleteByLevel)
            {
                int level = kvp.Key;
                if (level == 0 && templateSyncResults.DataLabelsToDeleteByLevel.TryGetValue(level, out var value))
                {
                    // Image level: Handle deleted image data controls 
                    foreach (string dataLabel in value)
                    {
                        SqlOperationResult deleteColResult = Database.SchemaDeleteColumn(DBTables.FileData, dataLabel);
                        if (!deleteColResult.Success)
                        {
                            return Failed("SchemaDeleteColumn failed in OnExistingDatabaseOpenedAsync (FileData)", deleteColResult);
                        }

                        // Delete the markers column associated with this data label (if it exists) from the Markers table
                        // Note that we do this for all column types, even though only counters have an associated entry in the Markers table.
                        // This is because we can't get the type of the data label as it no longer exists in the Template.
                        if (Database.SchemaIsColumnInTable(DBTables.Markers, dataLabel))
                        {
                            SqlOperationResult deleteMarkerColResult = Database.SchemaDeleteColumn(DBTables.Markers, dataLabel);
                            if (!deleteMarkerColResult.Success)
                            {
                                return Failed("SchemaDeleteColumn failed in OnExistingDatabaseOpenedAsync (Markers)", deleteMarkerColResult);
                            }
                            // Delete any empty rows from the Marker Table
                            string where = string.Empty;
                            foreach (ControlRow controlRow in Controls.Where(x => x.Type == Control.Counter))
                            {
                                if (controlRow.Type == Control.Counter)
                                {
                                    if (where != string.Empty)
                                    {
                                        where += Sql.And;
                                    }

                                    where += controlRow.DataLabel + Sql.Equal + Sql.Quote(DatabaseValues.DefaultMarkerValue);
                                }
                            }
                            SqlOperationResult deleteRowsResult = Database.DeleteRows(DBTables.Markers, where);
                            if (!deleteRowsResult.Success)
                            {
                                return Failed("The problem occurred in OnExistingDatabaseOpenedAsync (DeleteRows Markers)", deleteRowsResult);
                            }
                        }
                    }
                }

                else if (false == templateSyncResults.InfoHierarchyIncompatibleDifferences
                         && templateSyncResults.DataLabelsToDeleteByLevel.TryGetValue(level, out var value1))
                {
                    // Metadata level: Handle deleted metadata controls by level
                    int deleteCount = value1.Count;
                    if (deleteCount > 0)
                    {
                        string tableName = MetadataComposeTableNameFromLevel(level);
                        int columnsInTable = Database.SchemaGetColumns(tableName).Count;
                        if (columnsInTable - deleteCount == 2)
                        {
                            // Drop this level's table as there are no longer any controls defined within it
                            SqlOperationResult dropLevelResult = Database.DropTable(tableName);
                            if (!dropLevelResult.Success)
                            {
                                return Failed("DropTable failed in OnExistingDatabaseOpenedAsync (level table)", dropLevelResult);
                            }
                            countOfLevelTablesDeleted++;
                        }
                        else
                        {
                            // Remove the control from the table
                            foreach (string dataLabel in templateSyncResults.DataLabelsToDeleteByLevel[level])
                            {
                                SqlOperationResult deleteMetaColResult = Database.SchemaDeleteColumn(tableName, dataLabel);
                                if (!deleteMetaColResult.Success)
                                {
                                    return Failed("SchemaDeleteColumn failed in OnExistingDatabaseOpenedAsync (metadata level)", deleteMetaColResult);
                                }
                            }
                        }
                    }
                }
            }


            // Condition 2a: Added controls.
            // The tdb template tables contains one or more datalabels not found in the ddb template tables
            // That is, the .tdb defines additional controls for one or more of the image controls and/or  levels controls 
            // Action: For each new control in the template table or level tables, 
            //           - add a corresponding data column in the ImageTable or level tables
            //           - if it is a counter, add a corresponding data column in the MarkerTable
            foreach (KeyValuePair<int, List<string>> kvp in templateSyncResults.DataLabelsToAddByLevel)
            {
                int level = kvp.Key;
                if (level == 0 && templateSyncResults.DataLabelsToAddByLevel.TryGetValue(level, out var value))
                {
                    // Image level: Handle additional image data controls 
                    foreach (string dataLabel in value)
                    {
                        long id = GetControlIDFromControls(dataLabel);
                        ControlRow control = Controls.Find(id);
                        SchemaColumnDefinition columnDefinition = CreateFileDataColumnDefinition(control);
                        SqlOperationResult addColResult = Database.SchemaAddColumnToEndOfTable(DBTables.FileData, columnDefinition);
                        if (!addColResult.Success)
                        {
                            return Failed("SchemaAddColumnToEndOfTable failed in OnExistingDatabaseOpenedAsync (FileData)", addColResult);
                        }

                        if (control.Type == Control.Counter)
                        {
                            SchemaColumnDefinition markerColumnDefinition = new(dataLabel, Sql.Text, DatabaseValues.DefaultMarkerValue);
                            SqlOperationResult addMarkerColResult = Database.SchemaAddColumnToEndOfTable(DBTables.Markers, markerColumnDefinition);
                            if (!addMarkerColResult.Success)
                            {
                                return Failed("SchemaAddColumnToEndOfTable failed in OnExistingDatabaseOpenedAsync (Markers)", addMarkerColResult);
                            }
                        }
                    }
                }

                else if (false == templateSyncResults.InfoHierarchyIncompatibleDifferences
                         && templateSyncResults.DataLabelsToAddByLevel.TryGetValue(level, out var value1))
                {
                    // Metadata levels: Handle additional metadata controls by level
                    foreach (string dataLabel in value1)
                    {
                        // As the table already exists, we just add the column definition
                        MetadataControlRow control = GetControlFromMetadataControls(dataLabel, level);
                        SchemaColumnDefinition columnDefinition = CreateFileDataColumnDefinition(control);
                        SqlOperationResult addMetaColResult = Database.SchemaAddColumnToEndOfTable(
                            MetadataComposeTableNameFromLevel(level),
                            columnDefinition);
                        if (!addMetaColResult.Success)
                        {
                            return Failed("SchemaAddColumnToEndOfTable failed in OnExistingDatabaseOpenedAsync (metadata level)", addMetaColResult);
                        }
                    }
                }
            }

            // Condition 2b
            // If all level tables were dropped,
            // we should clear the FolderDataInfo table, i.e., return it back to its virgin empty state.
            // Only if some were dropped: with no folder levels (0 == 0) there is nothing to clear, and clearing the empty
            // table anyway still rewrote the file (SQLite's truncate optimization), so every open modified the database.
            if (countOfLevelTablesDeleted > 0 && countOfLevelTablesDeleted == GetMetadataInfoTableLevels().Count)
            {
                SqlOperationResult deleteAllResult = Database.DeleteAllRowsInTables([DBTables.MetadataInfo]);
                if (!deleteAllResult.Success)
                {
                    return Failed("The problem occurred in OnExistingDatabaseOpenedAsync (DeleteAllRowsInTables MetadataInfo)", deleteAllResult);
                }
            }

            // Condition 3: Renamed Controls
            // The user indicated that the following controls (add/delete) are actually renamed controls
            // Action: Rename those data columns
            foreach (KeyValuePair<int, List<KeyValuePair<string, string>>> kvp in templateSyncResults.DataLabelsToRenameByLevel)
            {
                int level = kvp.Key;
                if (level == 0 && templateSyncResults.DataLabelsToRenameByLevel.TryGetValue(level, out var value))
                {
                    // Image level: Handle Renamed image data controls
                    foreach (KeyValuePair<string, string> dataLabelToRename in value)
                    {
                        // Rename the column associated with that data label from the FileData table
                        SqlOperationResult renameResult = Database.SchemaRenameColumn(DBTables.FileData, dataLabelToRename.Key, dataLabelToRename.Value);
                        if (!renameResult.Success)
                        {
                            return Failed("SchemaRenameColumn failed in OnExistingDatabaseOpenedAsync (FileData)", renameResult);
                        }

                        // Rename the markers column associated with this data label (if it exists) from the Markers table
                        // Note that we do this for all column types, even though only counters have an associated entry in the Markers table.
                        // This is because its easiest to code, as the function handles attempts to delete a column that isn't there (which also returns false).
                        if (Database.SchemaIsColumnInTable(DBTables.Markers, dataLabelToRename.Key))
                        {
                            SqlOperationResult renameMarkerResult = Database.SchemaRenameColumn(DBTables.Markers, dataLabelToRename.Key, dataLabelToRename.Value);
                            if (!renameMarkerResult.Success)
                            {
                                return Failed("SchemaRenameColumn failed in OnExistingDatabaseOpenedAsync (Markers)", renameMarkerResult);
                            }
                        }
                    }
                }

                else if (false == templateSyncResults.InfoHierarchyIncompatibleDifferences
                         && templateSyncResults.DataLabelsToRenameByLevel.TryGetValue(level, out var value1))
                {
                    // Metadata level: Handle Renamed metadata controls
                    foreach (KeyValuePair<string, string> dataLabelToRename in value1)
                    {
                        // Rename the column associated with that data label from the given Level table
                        SqlOperationResult renameMetaResult = Database.SchemaRenameColumn(
                            MetadataComposeTableNameFromLevel(level),
                            dataLabelToRename.Key, dataLabelToRename.Value);
                        if (!renameMetaResult.Success)
                        {
                            return Failed("SchemaRenameColumn failed in OnExistingDatabaseOpenedAsync (metadata level)", renameMetaResult);
                        }
                    }
                }
            }

            // Condition 4: Non-critical control updates. Sync individual controls, but only if they differ
            // If we have not replaced the various template tables, we need to check for
            // non-critical updates in the template's row (e.g., that only change the defaults or order or UI attributes as labels, tooltips, visibility, etc.). 
            // To do this, we compare all the template row values, one by one.
            // If there are any differences at all in a row, synchronize (update) that ddb control so that it is the same as the tdb control 
            if (false == isDatabaseRecreated)
            {
                // Image level: Compare Image data controls and sync each if needed
                // Refetch the data labels if needed, as they may have changed due to previous repairs
                List<string> dataLabels = GetDataLabelsExceptIDInSpreadsheetOrderFromControls();
                foreach (string dataLabel in dataLabels)
                {
                    ControlRow ddbControl = GetControlFromControls(dataLabel);
                    ControlRow tdbControl = templateDatabase.GetControlFromControls(dataLabel);

                    // If a control type has changed, we need to clear the search terms as it
                    // stores the current search term by its old value. We could, of course, try to change
                    // it to the new type but that could introduce complications with its stored search value.
                    if (ddbControl.Type != tdbControl.Type)
                    {
                        ColumnTuple columnToUpdate = new(Constant.DatabaseColumn.SearchTerms, string.Empty);
                        SqlOperationResult searchTermsResult = this.Database.Update(Constant.DBTables.ImageSet, columnToUpdate);
                        if (!searchTermsResult.Success)
                        {
                            return Failed("The problem occurred in OnExistingDatabaseOpenedAsync (ImageSet search terms update)", searchTermsResult);
                        }
                    }

                    // This does the ddb row update. 
                    if (ddbControl.TryUpdateThisControlRowToMatch(tdbControl))
                    {
                        // The control row was updated, so synchronize it to the database
                        SyncControlToDatabase(ddbControl);
                    }
                }

                // Metadata levels: Compare Level data controls and sync each if needed
                if (false == templateSyncResults.InfoHierarchyIncompatibleDifferences)
                {
                    await LoadMetadataControlsAndInfoFromTemplateTDBSortedByControlOrderAsync();
                    foreach (MetadataInfoRow row in MetadataInfo)
                    {
                        Dictionary<string, string> typedDataLabels = GetTypedDataLabelsExceptIDInSpreadsheetOrderFromMetadataControls(row.Level);
                        foreach (string dataLabel in typedDataLabels.Keys)
                        {
                            MetadataControlRow ddbControl = GetControlFromMetadataControls(dataLabel, row.Level);
                            MetadataControlRow tdbControl = templateDatabase.GetControlFromMetadataControls(dataLabel, row.Level);

                            // This does the ddb row update. 
                            if (ddbControl.TryUpdateThisControlRowToMatch(tdbControl))
                            {
                                // The control row was updated, so synchronize it to the database
                                SyncMetadataControlsToDatabase(ddbControl);
                            }
                        }
                    }
                }
            }

            // Helpers called above that return no result (e.g., SyncControlToDatabase) still fail the atomic scope on any error
            return SqlOperationResult.Ok();
        }

        // In the ClassificationCategories, update rows where the label is empty with a string unknownClassification for the first empty label,
        // and with the same string suffixed with an incrementing number for subsequent empty labels. and deleting the description field contents.
        private void RepairClassificationCategoriesIfNeeded()
        {
            if (this.DetectionsExists() && this.Database.TableExists(Constant.DBTables.ClassificationCategories))
            {
                string table = Constant.DBTables.ClassificationCategories;
                string label = $"{Constant.ClassificationCategoriesColumns.Label}";
                string description = $"{Constant.ClassificationCategoriesColumns.Description}";
                string newLabel = Sql.Quote(Constant.RecognizerValues.UnknownClassificationLabel);
                string emptyLabelWhereClause = $" {label} IS NULL OR TRIM({label}) = '' ";

                // Skip the write entirely if there's nothing to repair - avoids running an
                // (otherwise no-op) UPDATE, and the retry-dialog loop it's wrapped in, on every
                // single file open.
                string countQuery = $"{Sql.SelectCountStarFrom} {table} {Sql.Where} {emptyLabelWhereClause}";
                if (this.Database.ScalarGetScalarFromSelectAsInt(countQuery) == 0)
                {
                    return;
                }

                string query = $"WITH SequencedRows AS (SELECT rowid, ROW_NUMBER() OVER (ORDER BY rowid) as seq FROM {table}"
                               + $" WHERE {emptyLabelWhereClause} )"
                               + $" UPDATE {table} SET {label} = CASE "
                               + $" WHEN sr.seq = 1 THEN {newLabel} ELSE {newLabel} || sr.seq END,"
                               + $" {description} = '' FROM SequencedRows sr WHERE {table}.rowid = sr.rowid;";
                SqlOperationResult repairResult = this.Database.ExecuteNonQueryWithRollback(query);
                // ExecuteNonQueryWithRollback already retried automatically (short budget, ~2.5s)
                // before reporting failure. Keep offering Retry/Restart/Shut Down for as long as it
                // keeps failing - no separate fatal dialog is needed here.
                while (!repairResult.Success)
                {
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "repair classification category labels", repairResult, this.FilePath);
                    if (retryChoice != true)
                    {
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return;
                    }
                    repairResult = this.Database.ExecuteNonQueryWithRollback(query);
                }
            }
        }

        private static SchemaColumnDefinition CreateFileDataColumnDefinition(CommonControlRow control)
        {
            if (control.DataLabel == DatabaseColumn.DateTime)
            {
                if (DateTimeHandler.TryParseDatabaseDateTime(control.DefaultValue, out _))
                {
                    return new(control.DataLabel, "DATETIME", control.DefaultValue);
                }

                // The date/time is malformed, so just use the default. Not optimal, but...
                return new(control.DataLabel, "DATETIME", DateTimeHandler.ToStringDatabaseDateTime(ControlDefault.DateTimeDefaultValue));
            }

            if (control.Type == Control.IntegerPositive ||
                control.Type == Control.IntegerAny ||
                control.Type == Control.DecimalPositive ||
                control.Type == Control.DecimalAny)
            {
                // While it makes more sense to havve this be an SQL number-type, it breaks the DataRow. Text seems to work fine.
                return new(control.DataLabel, "TEXT", "");
            }

            if (string.IsNullOrWhiteSpace(control.DefaultValue))
            {
                return new(control.DataLabel, Sql.Text, string.Empty);
            }
            return new(control.DataLabel, Sql.Text, control.DefaultValue);
        }

        /// <summary>
        /// Create lookup tables that allow us to retrieve a key from a type and vice versa
        /// </summary>
        private bool PopulateDataLabelMaps()
        {
            foreach (ControlRow control in Controls)
            {
                FileTableColumn column = FileTableColumn.CreateColumnMatchingControlRowsType(control);
                if (column?.DataLabel == null || !FileTableColumnsByDataLabel.TryAdd(column.DataLabel, column))
                {
                    // this occurs if the control is not one of the recognized Type
                    return false;
                }

                // don't type map user defined controls as if there are multiple ones the key would not be unique
                if (IsCondition.IsStandardControlType(column.ControlType))
                {
                    DataLabelFromStandardControlType.Add(column.ControlType, column.DataLabel);
                }
            }
            return true;
        }
        #endregion

        #region Upgrade Databases and Templates
        // Returns the database (null if the file doesn't exist or failed its check) and the result of its integrity check,
        // so the caller can tell the user when it couldn't be opened because it was in use (Busy) rather than corrupt.
        // stopBeforeUpgrading (optional): asked once the database has passed its check and before anything can write to it; if it
        // returns true (the user cancelled opening the image set), the database is closed unchanged and the result is Cancelled.
        // quickCheckCancel (optional): if it can be cancelled, the integrity check (which reads the whole file, slow for large files on
        // slow drives) runs in the background so the user interface stays responsive, and cancelling it stops the check at once
        // (result Cancelled). The caller must only pass one while nothing has modified the database. Otherwise the check runs as always.
        // beforeFullCheck (optional): called just before the integrity check runs (not when it's skipped), e.g., to say so in the busy indicator.
        // afterFullCheck (optional): called once the integrity check has ended, however it ended, if beforeFullCheck was called.
        // skipFullCheck (optional): if cancelled while the integrity check runs (the user chose to skip it), the check stops at once and
        // the open carries on as if it had passed. That's safe, as the check only reads, but a skipped check isn't recorded as passed
        // (see DatabaseIntegrityRecord), so the next open runs it again. Unlike quickCheckCancel, it may be passed whatever the state
        // of the database, as the open continues rather than stopping.
        // askBeforeFullCheck (optional): asked before the integrity check runs when there's reason to think something may be wrong
        // (PossibleIssue, see DatabaseIntegrityRecord.CheckNeed), e.g., to tell the user and let them skip the check:
        // true to do it, false to skip it (also remembered as pending, so the next open asks again). Not asked for routine checks.
        public static async Task<(FileDatabase Database, QuickCheckResultEnum QuickCheckResult)> UpgradeDatabasesAndCompareTemplates(string filePath, CommonDatabase templateDatabase, TemplateSyncResults templateSyncResults,
            Func<Task<bool>> stopBeforeUpgrading = null, CancellationToken quickCheckCancel = default, Func<Task> beforeFullCheck = null,
            CancellationToken skipFullCheck = default, Action afterFullCheck = null, Func<DatabaseIntegrityRecord.CheckNeed, Task<bool>> askBeforeFullCheck = null)
        {
            // If the file doesn't exist, then no immediate action is needed
            if (!File.Exists(filePath))
            {
                // A new file is about to be created at this path: it hasn't been checked, whatever an earlier open here found
                DatabaseIntegrityRecord.Forget(filePath);
                return (null, QuickCheckResultEnum.Ok);
            }

            FileDatabase fileDatabase = new(filePath, false);
            SQLiteWrapper database = fileDatabase.Database;
            QuickCheckResultEnum quickCheckResult;
            DatabaseIntegrityRecord.CheckNeed checkNeed = DatabaseIntegrityRecord.DecideCheck(filePath);
            if (checkNeed == DatabaseIntegrityRecord.CheckNeed.Damaged)
            {
                // SQLite says the file is damaged or isn't a database: no check or question, just say it can't be opened
                fileDatabase.Dispose();
                return (null, QuickCheckResultEnum.Corrupt);
            }
            if (checkNeed == DatabaseIntegrityRecord.CheckNeed.None)
            {
                // The file is exactly as Timelapse left it at its last clean close, and a full check passed within the last 30 days,
                // so the check (which reads the whole file) can't find anything new. Skipped silently. See DatabaseIntegrityRecord.
                quickCheckResult = QuickCheckResultEnum.Ok;
            }
            else if (checkNeed != DatabaseIntegrityRecord.CheckNeed.Routine && askBeforeFullCheck != null
                     && false == await askBeforeFullCheck(checkNeed).ConfigureAwait(true))
            {
                // The user chose not to do the check: carry on as if it passed, but record it as pending, so the next open asks again
                DatabaseIntegrityRecord.FullCheckSkipped(filePath, checkNeed);
                quickCheckResult = QuickCheckResultEnum.Ok;
            }
            else
            {
                try
                {
                    if (beforeFullCheck != null)
                    {
                        await beforeFullCheck().ConfigureAwait(true);
                    }
                    if (quickCheckCancel.CanBeCanceled || skipFullCheck.CanBeCanceled)
                    {
                        // Either token stops the check; which one did is told apart below
                        using CancellationTokenSource stopCheck = CancellationTokenSource.CreateLinkedTokenSource(quickCheckCancel, skipFullCheck);
                        CancellationToken stopCheckToken = stopCheck.Token;
                        // The token isn't passed to Task.Run: a cancel before the task started would then throw, rather than return Cancelled
                        // ReSharper disable once MethodSupportsCancellation
                        quickCheckResult = await Task.Run(() => database.PragmaQuickCheck(stopCheckToken)).ConfigureAwait(true);
                    }
                    else
                    {
                        quickCheckResult = database.PragmaQuickCheck();
                    }
                }
                finally
                {
                    afterFullCheck?.Invoke();
                }

                if (quickCheckResult == QuickCheckResultEnum.Cancelled && skipFullCheck.IsCancellationRequested && false == quickCheckCancel.IsCancellationRequested)
                {
                    // The user chose to skip the check: carry on as if it passed, but record it as pending (not passed), so the next open
                    // runs it again
                    DatabaseIntegrityRecord.FullCheckSkipped(filePath, checkNeed);
                    quickCheckResult = QuickCheckResultEnum.Ok;
                }
                else if (quickCheckResult == QuickCheckResultEnum.Ok)
                {
                    // Remembered so the clean close can record it
                    DatabaseIntegrityRecord.FullCheckPassed(filePath);
                }
            }
            if (quickCheckResult != QuickCheckResultEnum.Ok)
            {
                // The database file is likely corrupt or otherwise unreadable (Corrupt), or another program has it locked (Busy)
                fileDatabase.Dispose();
                return (null, quickCheckResult);
            }
            if (fileDatabase.DoesTableExist(DBTables.FileData) == false)
            {
                // The database file is likely corrupt, possibly due to missing a key table, or is an empty file
                fileDatabase.Dispose();
                return (null, QuickCheckResultEnum.Corrupt);
            }

            // The upgrades below may write to the database, so this is the last moment opening can be cancelled with it unchanged
            if (stopBeforeUpgrading != null && await stopBeforeUpgrading().ConfigureAwait(true))
            {
                fileDatabase.Dispose();
                return (null, QuickCheckResultEnum.Cancelled);
            }

            await fileDatabase.UpgradeDatabasesAndCompareTemplatesAsync(templateDatabase, templateSyncResults).ConfigureAwait(true);
            return (fileDatabase, QuickCheckResultEnum.Ok);
        }

        protected async Task UpgradeDatabasesAndCompareTemplatesAsync(CommonDatabase templateDatabase, TemplateSyncResults templateSyncResults)
        {

            // Check the arguments for null 
            ThrowIf.IsNullArgument(templateDatabase, nameof(templateDatabase));
            ThrowIf.IsNullArgument(templateSyncResults, nameof(templateSyncResults));

            // This backup check forces Timelapse to create, if needed, special checkpoint files for both .ddb and .tdb files before any templates or databases are updated.
            // This is usually reserved for non-backwards compatable database changes, just in case.
            // Sample code to create a special backup file. Replace the version number with thedesired one.
            //if (this.TryGetImageSetVersionNumber(out string imageSetVersionNumber, false))
            //{
            //    string criticalVersionNumber = "2.2.5.0";
            //    if (VersionChecks.IsVersion1GreaterThanVersion2(criticalVersionNumber, imageSetVersionNumber))
            //    {
            //        // Create the special backups file
            //        string criticalVersionNumberFileAddition = "pre-v" + criticalVersionNumber;

            //        // the .ddb file
            //        FileBackup.TryCreateBackup(Path.GetDirectoryName(this.FilePath), Path.GetFileName(this.FilePath), false, criticalVersionNumberFileAddition);
            //        this.mostRecentBackup = DateTime.Now;

            //        // the .tdb file - note that this will have been upgraded. I'm not sure how to get the original version, but the updates shouldn't be critical to this purpose 
            //        FileBackup.TryCreateBackup(Path.GetDirectoryName(this.FilePath), Path.GetFileName(templateDatabase.FilePath), false, criticalVersionNumberFileAddition);
            //        templateDatabase.mostRecentBackup = DateTime.Now;
            //    }
            //}

            // Drop all detection-related tables if they are empty
            DropDetectionTablesIfEmpty();

            // Note that the templateDatabase are guaranteed to have the MetadataTables and their corresponding data structures included
            // as definded in the tdb, or as empty tables/datastructures if they are not present in the tdb file (e.g., an old format tdb)
            await UpgradeDatabasesForBackwardsCompatabilityAsync(templateDatabase).ConfigureAwait(true);

            // Note that at this point the ddb database from older to newer formats to preserve backwards compatability
            // At this point, the ddb database will include metadata template tables if they were missing. As well, their corresponding data structures
            // will be non-null and populated with any template metadata .

            // Perform TemplateTable initializations
            await base.LoadControlsFromTemplateDBSortedByControlOrderAsync();

            // Compare the image-level controls for differences between the tdb and the ddb templates
            await CompareImageControlsBetweenTemplates(templateDatabase, templateSyncResults);

            // Compare the folder hierarchy structure for differences between the tdb and the ddb templates
            // - To do that we need to load the Filedatabase's metadata data structures based from the .ddb template
            // - Prior code should guarantee that both metadata tables and their data structures
            //   exist for both the Filedatabase and the templateDatabase to reflect their respective template contents
            await LoadMetadataControlsAndInfoFromTemplateTDBSortedByControlOrderAsync();
            MetadataCompareLevelHierarchyStructureBetweenTemplates(templateDatabase, templateSyncResults);

            // Compare each folder-level data fields for differences between the tdb and the ddb templates
            await MetadataCompareCommonFolderLevelControlsBetweenTemplates(templateDatabase, templateSyncResults);
        }

        // Whether a FileData column's stored default (as PRAGMA table_info reports it) differs from the one UpgradeFileDBSchemaDefaultsFromTemplate
        // would give it, e.g., after its default was changed in the template editor. This compares with what the column is created with rather than
        // with the template's default, as they can differ (number fields are created without a default, and apostrophes are stored doubled);
        // comparing with the template's default made every open rebuild the FileData table (and recreate its indexes) whenever a number field had a default.
        // Columns that aren't data fields (e.g., ID) are never out of date.
        public bool IsFileDataColumnDefaultOutOfDate(string dataLabel, string storedDefault)
        {
            ControlRow control = GetControlFromControls(dataLabel);
            return control != null && Sql.Unquote(storedDefault) != (CreateFileDataColumnDefinition(control).DefaultValue ?? string.Empty);
        }

        // Only invoke this when we know the templateDBs are in sync, and the templateDB matches the FileDB (i.e., same control rows/columns) except for one or more defaults.
        public void UpgradeFileDBSchemaDefaultsFromTemplate()
        {
            // Initialize a schema 
            List<SchemaColumnDefinition> columnDefinitions = [new(DatabaseColumn.ID, Sql.CreationStringPrimaryKey)];

            // Add the schema for the columns from the FileDB table
            foreach (ControlRow control in Controls)
            {
                columnDefinitions.Add(CreateFileDataColumnDefinition(control));
            }

            // Replace the schema in the File DB table with the schema defined by the column definitions.
            SqlOperationResult alterResult = Database.SchemaAlterTableWithNewColumnDefinitions(DBTables.FileData, columnDefinitions);
            if (!alterResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow,
                    true, "SchemaAlterTableWithNewColumnDefinitions failed in UpgradeFileDBSchemaDefaultsFromTemplate", this.FilePath, alterResult);
            }
        }

        // Upgrade the database as needed from older to newer formats to preserve backwards compatability 
        private async Task UpgradeDatabasesForBackwardsCompatabilityAsync(CommonDatabase templateDatabase)
        {
            // Some comparisons are triggered by comparing
            // - the version number stored in the DB's ImageSetTable 
            // - the current Timelapse program version of the 
            // - particular version numbers where known changes occured 
            // Note: if we can't retrieve the version number from the image set, then set it to a very low version number to guarantee all checks will be made
            //if (false == this.TryGetImageSetVersionNumber(out string imageSetVersionNumber, true))
            //{
            //    imageSetVersionNumber = Constant.DatabaseValues.VersionNumberMinimum;
            //}
            //// Get the version of the current Timelapse program
            //string timelapseVersionNumberAsString = VersionChecks.GetTimelapseCurrentVersionNumber().ToString();

            // Code below checks and repairs backward compatability
            await Task.Run(() =>
            {
                // If the ExportToCSV column isn't in the template, it means we are opening up 
                // an old version of the template. Update the table by adding a new ExportToCSV column filled with the appropriate default
                AddExportToCSVColumnIfNeeded(Database);

                // If there is no TemplateInfo table or a single row within it, create one
                if (null != templateDatabase)
                {
                    AddTemplateInfoTableOrRowIfNeeded(templateDatabase.Database);
                }

                // If the Standards column isn't in the ImageSet table or in the template's TemplateInfo table, add it
                // Note: It should have been added previously to the template table
                if (null != templateDatabase)
                {
                    AddStandardToTemplateInfoColumnIfNeeded(templateDatabase.Database);
                }
                AddStandardToImageSetColumnIfNeeded(Database);
                AddFolderSearchTermsToImageSetColumnIfNeeded(Database);

                // If the BackwardsCompatibility column isn't in the ImageSet table or in the template's TemplateInfo table, add it
                // Note:  BackwardsCompatibility should have been added previously to the template table in DoCreateOrOpenAsync
                if (null != templateDatabase)
                {
                    AddBackwardsCompatibilityToTemplateInfoColumnIfNeeded(templateDatabase.Database);
                }
                AddBackwardsCompatibilityToImageSetColumnIfNeeded(Database);

                // If there are no metadata tables in the Ddb database, create them and their corresponding data structures
                // Note that this is specific to the metadata tables in the DDB database, which may differ from table contents (if any) that are present in the TDB database
                CreateEmptyMetadataTablesIfNeeded();

                // If the Detections Table is missing the frame_number column, add it.
                AddDetectionsVideoTableIfNeeded(Database);

                // If recognitions were imported from a file that numbers its detection categories from 0 (e.g., 0 = animal), repair them
                // Do this before the Custom Selection is restored, as the repair can change its detection category
                RepairZeroBasedDetectionCategoriesIfNeeded();

                // If a previous version's ResetIDsAndVacuum left this database stuck in WAL
                // mode, revert it — see SQLiteNeededFixes.md finding #11.
                RevertJournalModeFromWalIfNeeded(Database);

                // See pre-2.2.2.5 version for example code
            }).ConfigureAwait(true);
        }

        // Journal mode is a database-file-level property (unlike foreign_keys, synchronous,
        // temp_store, etc., which are per-connection and reset automatically when the
        // connection closes) — it's stored in the file itself and persists across every future
        // open until explicitly changed. A previous version of ResetIDsAndVacuum set
        // journal_mode = WAL and never reverted it, permanently leaving any database that ran
        // through it stuck in WAL mode. WAL is unreliable on network shares per SQLite's own
        // documentation, so check for and revert it here, on every open, going forward.
        // Cheap in the common case (already not WAL): one scalar read, then return.
        private static void RevertJournalModeFromWalIfNeeded(SQLiteWrapper database)
        {
            string currentMode = database.ScalarGetScalarFromSelectAsString(Sql.PragmaJournalMode);
            if (!string.Equals(currentMode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string revertedMode = database.ScalarGetScalarFromSelectAsString(Sql.PragmaJournalModeDelete);
            if (!string.Equals(revertedMode, "delete", StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Warning($"RevertJournalModeFromWalIfNeeded: could not revert journal_mode from WAL (still '{revertedMode}'). The database may be open elsewhere; it will be retried on the next open.");
            }
        }
        #endregion

        #region Add Files to the Database
        // Add file rows to the database. This generates an SQLite command in the form of:
        // INSERT INTO DataTable (columnnames) (imageRow1Values) (imageRow2Values)... for example,
        // INSERT INTO DataTable ( File, RelativePath, Folder, ... ) VALUES   
        // ( 'IMG_1.JPG', 'relpath', 'folderfoo', ...) ,  
        // ( 'IMG_2.JPG', 'relpath', 'folderfoo', ...)
        // ...
        // If the caller records the addition for undo itself (isRecordedForUndo, e.g., duplicating a record), the undo history is kept
        public void AddFiles(List<ImageRow> files, Action<ImageRow, int> onFileAdded, bool isRecordedForUndo = false)
        {
            if (files == null)
            {
                // Nothing to do
                return;
            }

            List<string> insertCommands = ComposeAddFilesCommands(files, onFileAdded);

            // Adding files isn't undoable, so earlier edits can no longer be undone either
            if (!isRecordedForUndo)
            {
                UndoHistory.Clear("Files were added");
            }
            // Execute all batches in one transaction — one fsync regardless of image count.
            CreateBackupIfNeeded();
            SqlOperationResult addFilesResult = Database.ExecuteNonQueryWithRollback(insertCommands);
            while (!addFilesResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "add these files to the database", addFilesResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                addFilesResult = Database.ExecuteNonQueryWithRollback(insertCommands);
            }
            InvalidateAllFoldersCache();
        }

        // The commands that insert these files, each with its current values if valid, or otherwise its default values.
        private List<string> ComposeAddFilesCommands(List<ImageRow> files, Action<ImageRow, int> onFileAdded)
        {
            StringBuilder queryColumns = new(Sql.InsertInto + DBTables.FileData + Sql.OpenParenthesis); // INSERT INTO DataTable (
            Dictionary<string, string> defaultValueLookup = GetDefaultControlValueLookup();

            // Create a comma-separated lists of column names
            // e.g., ... File, RelativePath, Folder, DateTime, ..., 
            foreach (string columnName in FileTable.ColumnNames)
            {
                if (columnName == DatabaseColumn.ID)
                {
                    // skip the ID column as it's not associated with a data label and doesn't need to be set as it's autoincrement
                    continue;
                }
                queryColumns.Append(columnName);
                queryColumns.Append(Sql.Comma);
            }

            queryColumns.Remove(queryColumns.Length - 2, 2); // Remove trailing ", "
            queryColumns.Append(Sql.CloseParenthesis + Sql.Values);

            // We should now have a partial SQL expression in the form of: INSERT INTO DataTable ( File, RelativePath, Folder, DateTime, ... )  VALUES
            // Build all INSERT commands first (each covering up to RowsPerInsert rows to stay within SQLite's
            // variable limit), then execute them all in a single transaction. This avoids one fsync per batch,
            // which is especially costly when the database is on a network file server.
            // Progress is reported during command building so the progress bar advances smoothly.
            int fileCount = files.Count;
            List<string> insertCommands = new(fileCount / DatabaseValues.RowsPerInsert + 1);
            for (int image = 0; image < fileCount; image += DatabaseValues.RowsPerInsert)
            {
                StringBuilder queryValues = new();

                // This loop creates a dataline containing this image's property values, e.g., ( 'IMG_1.JPG', 'relpath', 'folderfoo', ...) ,  
                for (int insertIndex = image; (insertIndex < (image + DatabaseValues.RowsPerInsert)) && (insertIndex < fileCount); insertIndex++)
                {
                    queryValues.Append(Sql.OpenParenthesis);

                    foreach (string columnName in FileTable.ColumnNames)
                    {
                        // Fill up each column in order
                        if (columnName == DatabaseColumn.ID)
                        {
                            // don't specify an ID in the insert statement as it's an autoincrement primary key
                            continue;
                        }

                        // If a control's field already has a value in it, use that. Otherwise populate it with its default value.

                        string controlType = FileTableColumnsByDataLabel[columnName].ControlType;
                        ImageRow imageProperties = files[insertIndex];
                        switch (controlType)
                        {
                            case DatabaseColumn.File:
                                // The File should always be filled in, so use that.
                                queryValues.Append($"{Sql.Quote(imageProperties.File)}{Sql.Comma}");
                                break;

                            case DatabaseColumn.RelativePath:
                                // The RelativePath should always be filled in, so use that.
                                queryValues.Append($"{Sql.Quote(imageProperties.RelativePath)}{Sql.Comma}");
                                break;

                            case DatabaseColumn.DateTime:
                                // The DateTime should always be filled in, so use that.
                                Debug.Print(imageProperties.File);
                                queryValues.Append($"{Sql.Quote(DateTimeHandler.ToStringDatabaseDateTime(imageProperties.DateTime))}{Sql.Comma}");
                                break;

                            case DatabaseColumn.DeleteFlag:
                                string dataLabel = DataLabelFromStandardControlType[DatabaseColumn.DeleteFlag];
                                string deleteFlagValue = imageProperties.GetValueDisplayString(columnName);
                                if (null != deleteFlagValue && deleteFlagValue != defaultValueLookup[columnName] && Boolean.TryParse(deleteFlagValue, out _))
                                {
                                    // use the current value, if it exists
                                    queryValues.Append($"{Sql.Quote(deleteFlagValue)}{Sql.Comma}");
                                }
                                else
                                {
                                    // Default as specified in the template file, which should be "false"
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[dataLabel])}{Sql.Comma}");
                                }
                                break;

                            case Control.Flag:
                                string flagValue = imageProperties.GetValueDisplayString(columnName);
                                if (null != flagValue && flagValue != defaultValueLookup[columnName] && Boolean.TryParse(flagValue, out _))
                                {
                                    // use the current value, if it exists and is valid
                                    queryValues.Append($"{Sql.Quote(flagValue)}{Sql.Comma}");
                                }
                                else
                                {
                                    // Default as specified in the template file, which should be "false"
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            // Find and then add the customizable types, populating it with their default values.

                            case Control.Note:
                            case Control.MultiLine:
                                // use the current text value, if it exists and is valid
                                string value = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(value) && value != defaultValueLookup[columnName])
                                {
                                    // Use the current value, if it exists
                                    queryValues.Append($"{Sql.Quote(imageProperties.GetValueDisplayString(columnName))}{Sql.Comma}");
                                }
                                else
                                {
                                    // Use its defaults
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            // Find and then add the customizable types, populating it with their default values.
                            case Control.AlphaNumeric:
                                // use the current alphanumeric value, if it exists and is valid
                                string alphaNumericValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(alphaNumericValue) && alphaNumericValue != defaultValueLookup[columnName] && IsCondition.IsAlphaNumeric(alphaNumericValue))
                                {
                                    // Use the current value, if it exists
                                    queryValues.Append($"{Sql.Quote(imageProperties.GetValueDisplayString(columnName))}{Sql.Comma}");
                                }
                                else
                                {
                                    // Use its defaults
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            case Control.FixedChoice:
                            case Control.MultiChoice:
                                // Initialize choices to its values
                                string choiceValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(choiceValue) && choiceValue != defaultValueLookup[columnName])
                                {
                                    // Use the current value, if it exists
                                    queryValues.Append($"{Sql.Quote(choiceValue)}{Sql.Comma}");
                                }
                                else
                                {
                                    // Use its defaults
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            case Control.IntegerAny:
                                // Initialize an intAny field to its values
                                string intAnyValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(intAnyValue) && intAnyValue != defaultValueLookup[columnName] && IsCondition.IsInteger(intAnyValue))
                                {
                                    // Use the current value, if it exists and is valid
                                    queryValues.Append($"{Sql.Quote(intAnyValue)}{Sql.Comma}");
                                }
                                else
                                {
                                    // Use its defaults
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            case Control.Counter:
                            case Control.IntegerPositive:
                                // Initialize an intPositive field to its values
                                string intPositiveValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(intPositiveValue) && intPositiveValue != defaultValueLookup[columnName] && IsCondition.IsIntegerPositive(intPositiveValue))
                                {
                                    // Use the current value, if it exists and is valid
                                    // Note that we didn't do the positive/negative test! 
                                    queryValues.Append($"{Sql.Quote(intPositiveValue)}{Sql.Comma}");
                                }
                                else
                                {
                                    // Use its defaults
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            case Control.DecimalAny:
                                // Initialize a number field to its values
                                string decimalAnyValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(decimalAnyValue) && decimalAnyValue != defaultValueLookup[columnName] && IsCondition.IsDecimal(decimalAnyValue))
                                {
                                    // Use the current value, if it exists and is valid
                                    queryValues.Append($"{Sql.Quote(decimalAnyValue)}{Sql.Comma}");
                                }
                                else
                                {
                                    // Use its defaults
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;
                            case Control.DecimalPositive:
                                // Initialize a number field to its values
                                string decimalPositive = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(decimalPositive) && decimalPositive != defaultValueLookup[columnName] && IsCondition.IsDecimalPositive(decimalPositive))
                                {
                                    // Use the current value, if it exists and is valid

                                    queryValues.Append($"{Sql.Quote(decimalPositive)}{Sql.Comma}");
                                }
                                else
                                {
                                    // Use its defaults
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            // All Date conditions are identical except for the check to ensure that the current value (if any) is in the valid DateTime/Date/Time format
                            case Control.DateTime_:
                                string dateTimeValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(dateTimeValue) && dateTimeValue != defaultValueLookup[columnName] && IsCondition.IsDateTime(dateTimeValue))
                                {
                                    // Use the current value, if it exists and is valid
                                    queryValues.Append($"{Sql.Quote(imageProperties.GetValueDisplayString(columnName))}{Sql.Comma}");
                                }
                                else
                                {
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;
                            case Control.Date_:
                                string dateValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(dateValue) && dateValue != defaultValueLookup[columnName] && IsCondition.IsDate(dateValue))
                                {
                                    // Use the current value, if it exists and is valid
                                    queryValues.Append($"{Sql.Quote(imageProperties.GetValueDisplayString(columnName))}{Sql.Comma}");
                                }
                                else
                                {
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;
                            case Control.Time_:
                                string timeValue = imageProperties.GetValueDisplayString(columnName);
                                if (false == string.IsNullOrWhiteSpace(timeValue) && timeValue != defaultValueLookup[columnName] && IsCondition.IsTime(timeValue))
                                {
                                    // Use the current value, if it exists and is valid
                                    queryValues.Append($"{Sql.Quote(imageProperties.GetValueDisplayString(columnName))}{Sql.Comma}");
                                }
                                else
                                {
                                    queryValues.Append($"{Sql.Quote(defaultValueLookup[columnName])}{Sql.Comma}");
                                }
                                break;

                            default:
                                TracePrint.PrintMessage($"Unhandled control type '{controlType}' in AddImages.");
                                break;
                        }
                    }

                    // Remove trailing commam then add " ) ,"
                    queryValues.Remove(queryValues.Length - 2, 2); // Remove ", "
                    queryValues.Append(Sql.CloseParenthesis + Sql.Comma);
                }

                // Remove trailing comma.
                queryValues.Remove(queryValues.Length - 2, 2); // Remove ", "

                // Collect this batch's INSERT statement; execution is deferred until all batches are ready.
                insertCommands.Add(queryColumns + queryValues.ToString());

                // Report progress now (during command preparation) so the progress bar advances
                // incrementally. The actual database write follows as a single transaction below.
                if (onFileAdded != null)
                {
                    int lastImageInserted = Math.Min(fileCount - 1, image + DatabaseValues.RowsPerInsert);
                    onFileAdded.Invoke(files[lastImageInserted], lastImageInserted);
                }
            }
            return insertCommands;
        }

        /// <summary>
        /// Returns a dictionary populated with control default values based on the control data label.
        /// </summary>
        private Dictionary<string, string> GetDefaultControlValueLookup()
        {
            Dictionary<string, string> results = [];
            foreach (ControlRow control in Controls)
            {
                if (!results.ContainsKey(control.DataLabel))
                {
                    results.Add(control.DataLabel, control.DefaultValue);
                }
            }
            return results;
        }
        #endregion

        #region Get the ID of the last row inserted into the database
        public long GetValueFromLastInsertedRow(string datatable, string intfield)
        {
            return Database.ScalarGetMaxValueAsLong(datatable, intfield);
        }
        #endregion

        #region Get the file ID of the DataTable entry defined by the RelativePath and File.
        // Return 0 if there is no such entry
        public long GetFileIDFromRelativePathAndFile(string relativePath, string file)
        {
            return Database.ScalarGetScalarFromSelectAsLong(
                $"SELECT {DatabaseColumn.ID} FROM {DBTables.FileData}" +
                $"{Sql.Where}{DatabaseColumn.RelativePath}{Sql.Equal}{Sql.Quote(relativePath ?? string.Empty)}" +
                $"{Sql.And}{DatabaseColumn.File}{Sql.Equal}{Sql.Quote(file)}");
        }

        // Return the RelativePath and File for the DataTable entry with the given ID,
        // or (null, null) if no such entry exists.
        public (string relativePath, string file) GetRelativePathAndFileFromID(long id)
        {
            DataTable result = Database.GetDataTableFromSelect(
                $"SELECT {DatabaseColumn.RelativePath}, {DatabaseColumn.File} FROM {DBTables.FileData}" +
                $"{Sql.Where}{DatabaseColumn.ID}{Sql.Equal}{id}");
            if (result?.Rows.Count == 1)
            {
                return (result.Rows[0][DatabaseColumn.RelativePath] as string,
                        result.Rows[0][DatabaseColumn.File] as string);
            }
            return (null, null);
        }
        #endregion

        #region Exists (all return true or false)
        /// <summary>
        /// Return true/false if the relativePath and filename exist in the Database DataTable  
        /// </summary>
        /// <param name="relativePath"></param>
        /// <param name="filename"></param>
        /// <returns></returns>
        public bool ExistsRelativePathAndFileInDataTable(string relativePath, string filename)
        {
            // Form: Select Exists(Select 1 from DataTable where RelativePath='cameras\Camera1' AND File='IMG_001.JPG')
            string query = Sql.SelectExists + Sql.OpenParenthesis + Sql.SelectOne + Sql.From + DBTables.FileData;
            query += Sql.Where + DatabaseColumn.RelativePath + Sql.Equal + Sql.Quote(relativePath);
            query += Sql.And + DatabaseColumn.File + Sql.Equal + Sql.Quote(filename) + Sql.CloseParenthesis;
            return Database.ScalarBoolFromOneOrZero(query);
        }
        #endregion

        #region Return a new sorted list containing the distinct relative paths in the database
        // Cache for GetFoldersFromRelativePaths() below - computing it requires a DB query plus
        // O(n) ancestor-folder synthesis, and it's consumed by UI that can be opened repeatedly in a
        // session (the Select menu's folder submenu, the Custom Selection dialog's RelativePath picker).
        // Invalidated only by InvalidateAllFoldersCache(), called from operations that actually add,
        // delete, or rename RelativePath-bearing rows - NOT from plain reselection/resort, so switching
        // between selections repeatedly doesn't discard it. See InvalidateAllFoldersCache for the full
        // list of call sites that must call it.
        private List<string> allFoldersFromRelativePathsCache;

        // Clears the cache above. Call this from any operation that inserts, deletes, or renames
        // FileData rows in a way that could change the set of distinct RelativePath values in the
        // whole database: AddFiles, DeleteFilesAndMarkers, MoveFolderPath (folder
        // editor rename/move), the database merge/checkin path (MergeCheckinDatabaseFiles.xaml.cs, which
        // inserts rows via raw SQL rather than AddFiles), and the "find missing file/folder" repair
        // handlers (TimelapseMenuEdit.cs, TimelapseCheckAndCorrectFolders.cs, which call the generic
        // UpdateFiles(...) rather than a RelativePath-specific method). Deliberately NOT called from
        // ResetAfterPossibleRelativePathChanges()/SelectFilesAsync - that fires on every reselection
        // (including ones that don't touch folders at all, e.g. switching to "Files marked for
        // deletion"), which would defeat the point of caching this.
        public void InvalidateAllFoldersCache()
        {
            allFoldersFromRelativePathsCache = null;
        }

        // Return a new sorted list containing the distinct relative paths in the database,
        // and the (unique) parents of each relative path entry.
        // For example, if the relative paths were a/b, a/b/c, a/b/d and d/c it would return
        // a | a/b | a/b/c, a/b/d | d | d/c
        public List<string> GetFoldersFromRelativePaths()
        {
            return allFoldersFromRelativePathsCache ??= ComputeFoldersFromRelativePaths();
        }

        private List<string> ComputeFoldersFromRelativePaths()
        {
            List<object> relativePathList = GetDistinctValuesInColumn(DBTables.FileData, DatabaseColumn.RelativePath);
            List<string> allPaths = [];
            foreach (string relativePath in relativePathList.Cast<String>())
            {
                allPaths.Add(relativePath);
                string parent = string.IsNullOrEmpty(relativePath) ? string.Empty : Path.GetDirectoryName(relativePath);
                while (!string.IsNullOrWhiteSpace(parent))
                {
                    if (!allPaths.Contains(parent))
                    {
                        allPaths.Add(parent);
                    }
                    parent = Path.GetDirectoryName(parent);
                }
            }
            allPaths.Sort();
            return allPaths;
        }

        // GetRelativePaths Async wrapper so we can show progress for a long-running operation
        public async Task<List<string>> AsyncGetRelativePaths()
        {
            // Get the relative paths from the database
            return await Task.Run(GetRelativePaths);
        }

        // Get only the distinct and complete relative paths associated with images
        public List<string> GetRelativePaths()
        {
            List<object> relativePathList = GetDistinctValuesInColumn(DBTables.FileData, DatabaseColumn.RelativePath);
            List<string> allPaths = [];
            foreach (string relativePath in relativePathList.Cast<String>())
            {
                allPaths.Add(relativePath);
            }
            allPaths.Sort();
            return allPaths;
        }
        #endregion

        #region Get Distinct Values
        public List<object> GetDistinctValuesInColumn(string table, string columnName)
        {
            return Database.GetDistinctValuesInColumn(table, columnName);
        }

        // Return all distinct values from a column in the file table, used for autocompletion
        // Note that this returns distinct values only in the SELECTED files
        // PERFORMANCE - the issue here is that there may be too many distinct entries, which slows down autocompletion. This should thus restrict entries, perhaps by:
        // - check matching substrings before adding, to avoid having too many entries?
        // - only store the longest version of a string. But this would involve more work when adding entries, so likely not worth it.
        public Dictionary<string, string> GetDistinctValuesInSelectedFileTableColumn(string dataLabel, int minimumNumberOfRequiredCharacters)
        {
            Dictionary<string, string> distinctValues = [];
            foreach (ImageRow row in FileTable)
            {
                // An empty (NULL) value is read as null
                string value = row.GetValueDatabaseString(dataLabel);
                if (value == null || value.Length < minimumNumberOfRequiredCharacters)
                {
                    continue;
                }
                if (distinctValues.ContainsKey(value) == false)
                {
                    distinctValues.Add(value, string.Empty);
                }
            }
            return distinctValues;
        }

        // Get a list of RelativePath,File where that combination is duplicated in the database, i.e.,
        // a list of duplicate RelativePath,File(s).
        // Form: SELECT RelativePath, File FROM DataTable GROUP BY RelativePath, File HAVING COUNT(*) > 1
        public List<string> GetDistinctRelativePathFileCombinationsDuplicates()
        {
            List<string> listOfDuplicatePaths = [];
            string relativePathFile = DatabaseColumn.RelativePath + Sql.Comma + DatabaseColumn.File;
            string query = Sql.Select + relativePathFile
                + Sql.From + DBTables.FileData
                + Sql.GroupBy + relativePathFile + Sql.Having + Sql.CountStar + Sql.GreaterThan + "1";
            DataTable dataTable = Database.GetDataTableFromSelect(query);
            for (int i = 0; i < dataTable.Rows.Count; i++)
            {
                listOfDuplicatePaths.Add(Path.Combine(((string)dataTable.Rows[i].ItemArray[0])!, ((string)dataTable.Rows[i].ItemArray[1])!));
            }
            return listOfDuplicatePaths;
        }
        #endregion

        #region Refresh various datatables (markers,detections, classifications)
        // Refresh the Markers DataTable
        public void RefreshMarkers()
        {
            MarkersLoadRowsFromDatabase();
        }

        // Refresh the Detections DataTable (sync and async)
        public void RefreshDetectionsDataTable()
        {
            // This query joins all Detections and DetectionsVideo into a single table. If there is no corresponding DetectionsVideo entry, frame rate / number will be null
            string query = $"{Sql.SelectStarFrom} {DBTables.Detections} {Sql.LeftJoin} {DBTables.DetectionsVideo} {Sql.Using} {Sql.OpenParenthesis} {DetectionColumns.DetectionID} {Sql.CloseParenthesis}";
            detectionDataTable = Database.GetDataTableFromSelect(query);
        }
        public async Task RefreshDetectionsDataTableAsync()
        {
            // This query joins all Detections and DetectionsVideo into a single table. If there is no corresponding DetectionsVideo entry, frame rate / number will be null
            string query = $"{Sql.SelectStarFrom} {DBTables.Detections} {Sql.LeftJoin} {DBTables.DetectionsVideo} {Sql.Using} {Sql.OpenParenthesis} {DetectionColumns.DetectionID} {Sql.CloseParenthesis}";
            detectionDataTable = await Database.GetDataTableFromSelectAsync(query);
        }
        #endregion

        #region Deletions
        // How many IDs each DELETE statement lists (well under SQLite's limits on a statement's length)
        private const int DeleteIdsPerStatement = 500;

        // Delete the data (including markers associated with the images identified by the list of IDs.
        // Returns false if the deletion couldn't be saved (the user gave up retrying).
        // If the caller records the deletion for undo itself (isRecordedForUndo, e.g., Delete data), the undo history is kept.
        public bool DeleteFilesAndMarkers(List<long> fileIDs, bool isRecordedForUndo = false)
        {
            // Check the arguments for null 
            ThrowIf.IsNullArgument(fileIDs, nameof(fileIDs));

            if (fileIDs.Count < 1)
            {
                // nothing to do
                return true;
            }

            // Deleting isn't undoable (unless recorded by the caller), so earlier edits can no longer be undone either
            if (!isRecordedForUndo)
            {
                UndoHistory.Clear("Files were deleted");
            }
            // Delete FileData and Markers rows in one transaction so both succeed or both fail.
            // The rows are deleted in batches (WHERE ID IN (...)) rather than one statement per row, which is much faster for many files.
            CreateBackupIfNeeded();
            List<string> deleteStatements = [];
            foreach (long[] chunk in fileIDs.Chunk(DeleteIdsPerStatement))
            {
                string whereClause = $"{DatabaseColumn.ID} IN ({string.Join(",", chunk)})";
                deleteStatements.Add(Sql.DeleteFrom + DBTables.FileData + Sql.Where + whereClause + "; ");
                deleteStatements.Add(Sql.DeleteFrom + DBTables.Markers + Sql.Where + whereClause + "; ");
            }
            if (deleteStatements.Count > 0)
            {
                // Always invoked from a background thread (DeleteImages' DoDeleteFilesAsync), so it's
                // safe to opt into the extended BUSY/LOCKED retry budget for network-share resilience.
                SqlOperationResult deleteResult = Database.ExecuteNonQueryWithRollback(deleteStatements, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs);
                while (!deleteResult.Success)
                {
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "delete these files", deleteResult, this.FilePath);
                    if (retryChoice != true)
                    {
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return false;
                    }
                    deleteResult = Database.ExecuteNonQueryWithRollback(deleteStatements, ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs);
                }
                InvalidateAllFoldersCache();
            }
            return true;
        }
        #endregion

        #region Schema retrieval
        public Dictionary<string, string> SchemaGetColumnsAndDefaultValues(string tableName)
        {
            return Database.SchemaGetColumnsAndDefaultValues(tableName);
        }

        // ReSharper disable once UnusedMember.Global
        public List<string> SchemaGetColumns(string tableName)
        {
            return Database.SchemaGetColumns(tableName);
        }

        // Returns DataLabels defined in the TemplateTable that are missing as columns in the FileData table.
        public List<string> GetDataLabelsMissingFromFileDataTable()
        {
            Dictionary<string, string> actualColumns = SchemaGetColumnsAndDefaultValues(DBTables.FileData);
            if (actualColumns == null) return [];
            List<string> expectedLabels = GetDataLabelsExceptIDInSpreadsheetOrderFromControls();
            return [.. expectedLabels.Where(label => !actualColumns.ContainsKey(label))];
        }

        // Returns column names in the FileData table that have no matching DataLabel in the TemplateTable.
        public List<string> GetExtraColumnsInFileDataTable()
        {
            Dictionary<string, string> actualColumns = SchemaGetColumnsAndDefaultValues(DBTables.FileData);
            if (actualColumns == null) return [];
            HashSet<string> expectedSet = [.. GetDataLabelsExceptIDInSpreadsheetOrderFromControls(), DatabaseColumn.ID];
            return [.. actualColumns.Keys.Where(col => !expectedSet.Contains(col))];
        }

        // Adds a column to FileData (and Markers for Counters) for each label in missingLabels.
        // Returns true if all additions succeeded.
        public bool TryRepairMissingFileDataColumns(List<string> missingLabels)
        {
            foreach (string dataLabel in missingLabels)
            {
                ControlRow control = GetControlFromControls(dataLabel);
                if (control == null) continue;
                if (!Database.SchemaAddColumnToEndOfTable(DBTables.FileData, CreateFileDataColumnDefinition(control)).Success)
                    return false;
                if (control.Type == Control.Counter)
                {
                    SchemaColumnDefinition markerCol = new(dataLabel, Sql.Text, DatabaseValues.DefaultMarkerValue);
                    if (!Database.SchemaAddColumnToEndOfTable(DBTables.Markers, markerCol).Success)
                        return false;
                }
            }
            return true;
        }

        // Deletes each column in extraColumns from FileData, and from Markers if the column exists there.
        // Returns true if all deletions succeeded.
        public bool TryRepairExtraFileDataColumns(List<string> extraColumns)
        {
            List<string> markerColumns = Database.SchemaGetColumns(DBTables.Markers) ?? [];
            foreach (string col in extraColumns)
            {
                if (!Database.SchemaDeleteColumn(DBTables.FileData, col).Success)
                    return false;
                if (markerColumns.Contains(col))
                {
                    if (!Database.SchemaDeleteColumn(DBTables.Markers, col).Success)
                        return false;
                }
            }
            return true;
        }

        // Renames each column in FileData from OldName to NewName, and likewise in Markers if the column exists there.
        // Returns true if all renames succeeded.
        public bool TryRepairRenamedFileDataColumns(List<(string OldName, string NewName)> renames)
        {
            List<string> markerColumns = Database.SchemaGetColumns(DBTables.Markers) ?? [];
            foreach ((string oldName, string newName) in renames)
            {
                if (!Database.SchemaRenameColumn(DBTables.FileData, oldName, newName).Success)
                    return false;
                if (markerColumns.Contains(oldName))
                {
                    if (!Database.SchemaRenameColumn(DBTables.Markers, oldName, newName).Success)
                        return false;
                }
            }
            return true;
        }
        #endregion

        #region Counts entries with the given relative path

        public int CountAllFilesMatchingRelativePath(string RelativePath)
        {
            string query = Sql.SelectCountStarFrom + DBTables.FileData + Sql.Where + DatabaseColumn.RelativePath + Sql.Equal + Sql.Quote(RelativePath);
            return Database.ScalarGetScalarFromSelectAsInt(query);
        }

        /// <summary>
        /// The relative paths of the folders that have folder data: a row, even with no values filled in, in the table of the folder's own level.
        /// The root folder is "". Empty if folder levels aren't used. Used to mark these folders' icons in the folder editor and analyzer.
        /// A folder's level is one more than the number of parts in its relative path, as level 1 is the root folder.
        /// </summary>
        public HashSet<string> GetFoldersWithFolderData()
        {
            HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
            if (MetadataInfo is not { RowCount: > 0 } || MetadataTablesByLevel == null)
            {
                return paths;
            }
            foreach ((int level, DataTableBackedList<MetadataRow> rows) in MetadataTablesByLevel)
            {
                if (rows == null || rows.RowCount == 0)
                {
                    continue;
                }
                if (level == 1)
                {
                    paths.Add(string.Empty);
                    continue;
                }
                foreach (MetadataRow row in rows)
                {
                    string path = row[DatabaseColumn.FolderDataPath];
                    if (false == string.IsNullOrEmpty(path) && path.Split(Path.DirectorySeparatorChar).Length + 1 == level)
                    {
                        paths.Add(path);
                    }
                }
            }
            return paths;
        }

        // The names of the files Timelapse has in a folder (not its sub-folders), regardless of capitalization
        // (used to recognize a missing folder that was renamed by its files - see FilesFolders.TryGetMissingFolders)
        public HashSet<string> GetFileNamesInRelativePath(string relativePath)
        {
            string query = $"SELECT {DatabaseColumn.File} FROM {DBTables.FileData} WHERE {DatabaseColumn.RelativePath} = {Sql.Quote(relativePath)}";
            HashSet<string> fileNames = new(StringComparer.OrdinalIgnoreCase);
            using DataTable dataTable = Database.GetDataTableFromSelect(query);
            if (dataTable != null)
            {
                foreach (DataRow row in dataTable.Rows)
                {
                    if (row[0] is string fileName)
                    {
                        fileNames.Add(fileName);
                    }
                }
            }
            return fileNames;
        }
        #endregion

        #region Exists matching files  
        // Return true if there is at least one file matching the fileSelection condition in the entire database
        // Form examples
        // - Select EXISTS  ( SELECT 1   FROM DataTable WHERE DeleteFlag='true')
        // -     SELECT EXISTS  ( SELECT 1  FROM DataTable WHERE  (RelativePath= 'Station1' OR RelativePath GLOB 'Station1\*') AND DeleteFlag = 'TRUE' COllate nocase)
        // - SELECT EXISTS  ( SELECT 1  FROM DataTable WHERE  (  ( RelativePath='Station1\\Deployment2' OR RelativePath GLOB 'Station1\\Deployment2\\*' )  AND DeleteFlag='true' )) 
        // The performance of this query depends upon how many rows in the table has to be searched
        // before the first exists appears. If there are no matching rows, the performance is more or
        // less equivalent to COUNT as it has to go through every row. 
        public bool ExistsRowThatMatchesSelectionForAllFilesOrConstrainedRelativePathFiles(FileSelectionEnum fileSelection)
        {
            // Create a term that will be used, if needed, to account for a constrained relative path
            // Term form is: ( RelativePath='relpathValue' OR DataTable.RelativePath GLOB 'relpathValue\*' )
            string constrainToRelativePathTerm = GlobalReferences.MainWindow.Arguments.ConstrainToRelativePath
                    ? CustomSelection.RelativePathGlobToIncludeSubfolders(DatabaseColumn.RelativePath, GlobalReferences.MainWindow.Arguments.RelativePath)
                    : string.Empty;
            string selectionTerm;
            // Common query folderPrefix: SELECT EXISTS  ( SELECT 1  FROM DataTable WHERE 
            string query = Sql.SelectExists + Sql.OpenParenthesis + Sql.SelectOne + Sql.From + DBTables.FileData + Sql.Where;


            // Count the number of deleteFlags
            if (fileSelection == FileSelectionEnum.MarkedForDeletion)
            {
                // Term form is: DeleteFlag = 'TRUE' COllate nocase
                selectionTerm = DatabaseColumn.DeleteFlag + Sql.Equal + Sql.Quote("true") + Sql.CollateNocase;
            }
            else
            {
                // Shouldn't get here, as this should only be used with MarkedForDeletion, Ok, or Dark
                // so essentially a noop
                return false;
            }
            if (string.IsNullOrWhiteSpace(constrainToRelativePathTerm))
            {
                // Form after this:  SELECT EXISTS  (  SELECT 1  FROM DataTable WHERE   DeleteFlag = 'TRUE' COllate nocase )
                query += selectionTerm + Sql.CloseParenthesis;
            }
            else
            {
                // Form after this: SELECT EXISTS  ( SELECT 1  FROM DataTable WHERE  (RelativePath= 'Station1' OR RelativePath GLOB 'Station1\*') AND DeleteFlag = 'TRUE' COllate nocase)
                query += constrainToRelativePathTerm + Sql.And + selectionTerm + Sql.CloseParenthesis;
            }

            // Debug.Print("ExistsRowThatMatchesExactSelection: " + query);
            return Database.ScalarBoolFromOneOrZero(query);
        }
        #endregion

        #region Find: By Filename 
        // Find by file name, forwards and backwards with wrapping
        public int FindByFileName(int currentRow, bool isForward, string filename)
        {
            int rowIndex;

            if (isForward)
            {
                // Find forwards with wrapping
                rowIndex = FindByFileNameForwards(currentRow + 1, CountAllCurrentlySelectedFiles, filename);
                return rowIndex == -1 ? FindByFileNameForwards(0, currentRow - 1, filename) : rowIndex;
            }

            // Find backwards  with wrapping
            rowIndex = FindByFileNameBackwards(currentRow - 1, 0, filename);
            return rowIndex == -1 ? FindByFileNameBackwards(CountAllCurrentlySelectedFiles, currentRow + 1, filename) : rowIndex;
        }

        // Helper for FindByFileName
        private int FindByFileNameForwards(int from, int to, string filename)
        {
            for (int rowIndex = from; rowIndex <= to; rowIndex++)
            {
                if (FileRowContainsFileName(rowIndex, filename) >= 0)
                {
                    return rowIndex;
                }
            }
            return -1;
        }

        // Helper for FindByFileName
        private int FindByFileNameBackwards(int from, int downto, string filename)
        {
            for (int rowIndex = from; rowIndex >= downto; rowIndex--)
            {
                if (FileRowContainsFileName(rowIndex, filename) >= 0)
                {
                    return rowIndex;
                }
            }
            return -1;
        }

        // Helper for FindByFileName
        private int FileRowContainsFileName(int rowIndex, string filename)
        {
            CultureInfo culture = new("en");
            if (IsFileRowInRange(rowIndex) == false)
            {
                return -1;
            }
            return culture.CompareInfo.IndexOf(FileTable[rowIndex].File, filename, CompareOptions.IgnoreCase);
        }
        #endregion

        #region Find first image that begins with this RelativePath prefix or that matches this relative path
        public int FindFirstImageWithRootRelativePath(string relativePathPrefix)
        {
            int index = -1;
            foreach (ImageRow row in this.FileTable)
            {
                index++;
                if (row.RelativePath == relativePathPrefix || row.RelativePath.StartsWith(relativePathPrefix + Path.DirectorySeparatorChar))
                {
                    return index;
                }
            }

            return -1;
        }
        #endregion

        #region Find: Displayable
        // Convenience routine for checking to see if the image in the given row is displayable (i.e., not corrupted or missing)
        public bool IsFileDisplayable(int rowIndex)
        {
            if (IsFileRowInRange(rowIndex) == false)
            {
                return false;
            }
            return FileTable[rowIndex].IsDisplayable(RootPathToImages);
        }

        // Find the next displayable file at or after the provided row in the current image set.
        // If there is no next displayable file, then find the closest previous file before the provided row that is displayable.
        // ReSharper disable once UnusedMember.Global
        public int GetCurrentOrNextDisplayableFile(int startIndex)
        {
            int countAllCurrentlySelectedFiles = CountAllCurrentlySelectedFiles;
            for (int index = startIndex; index < countAllCurrentlySelectedFiles; index++)
            {
                if (IsFileDisplayable(index))
                {
                    return index;
                }
            }
            for (int index = startIndex - 1; index >= 0; index--)
            {
                if (IsFileDisplayable(index))
                {
                    return index;
                }
            }
            return -1;
        }
        #endregion

        #region Find: By Row Index
        // Check if index is within the file row range
        public bool IsFileRowInRange(int imageRowIndex)
        {
            return (imageRowIndex >= 0) && (imageRowIndex < CountAllCurrentlySelectedFiles);
        }

        // Find the image whose ID is closest to the provided ID  in the current image set
        // If the ID does not exist, then return the image row whose ID is just greater than the provided one. 
        // However, if there is no greater ID (i.e., we are at the end) return the last row. 
        public int FindClosestImageRow(long fileID)
        {
            int countAllCurrentlySelectedFiles = CountAllCurrentlySelectedFiles;
            for (int rowIndex = 0, maxCount = countAllCurrentlySelectedFiles; rowIndex < maxCount; ++rowIndex)
            {
                if (FileTable[rowIndex].ID >= fileID)
                {
                    return rowIndex;
                }
            }
            return countAllCurrentlySelectedFiles - 1;
        }

        // Find the file whose ID is closest to the provided ID in the current image set
        // If the ID does not exist, then return the file whose ID is just greater than the provided one. 
        // However, if there is no greater ID (i.e., we are at the end) return the last row. 
        public int GetFileOrNextFileIndex(long fileID)
        {
            // try primary key lookup first as typically the requested ID will be present in the data table
            // (ideally the caller could use the ImageRow found directly, but this doesn't compose with index based navigation)
            ImageRow file = FileTable.Find(fileID);
            if (file != null)
            {
                return FileTable.IndexOf(file);
            }

            // when sorted by ID ascending so an inexact binary search works
            // Sorting by datetime is usually identical to ID sorting in single camera image sets 
            // But no datetime seed is available if direct ID lookup fails.  Thw API can be reworked to provide a datetime hint
            // if this proves too troublesome.
            int firstIndex = 0;
            int lastIndex = CountAllCurrentlySelectedFiles - 1;
            int countAllCurrentlySelectedFiles = CountAllCurrentlySelectedFiles;
            while (firstIndex <= lastIndex)
            {
                int midpointIndex = (firstIndex + lastIndex) / 2;
                file = FileTable[midpointIndex];
                long midpointID = file.ID;

                if (fileID > midpointID)
                {
                    // look at higher index partition next
                    firstIndex = midpointIndex + 1;
                }
                else if (fileID < midpointID)
                {
                    // look at lower index partition next
                    lastIndex = midpointIndex - 1;
                }
                else
                {
                    // found the ID closest to fileID
                    return midpointIndex;
                }
            }

            // all IDs in the selection are smaller than fileID
            if (firstIndex >= countAllCurrentlySelectedFiles)
            {
                return countAllCurrentlySelectedFiles - 1;
            }

            // all IDs in the selection are larger than fileID
            return firstIndex;
        }
        #endregion

        #region Binding the data grid
        // Bind the data grid to an event, using boundGrid and the onFileDataTableRowChanged event 

        // Convenience form that knows which datagrid to use
        public void BindToDataGrid()
        {
            FileTable?.BindDataGrid(boundGrid, onFileDataTableRowChanged);
        }

        // Generalized form of the above
        public void BindToDataGrid(DataGrid dataGrid, DataRowChangeEventHandler onRowChanged)
        {
            if (FileTable == null)
            {
                return;
            }
            boundGrid = dataGrid;
            onFileDataTableRowChanged = onRowChanged;
            FileTable.BindDataGrid(dataGrid, onRowChanged);
        }

        // Let go of the file table bound to the data grid (e.g., before a new selection is loaded). BindToDataGrid binds it again.
        public void UnbindDataGrid()
        {
            if (boundGrid != null)
            {
                boundGrid.ItemsSource = null;
                boundGrid.DataContext = null;
            }
        }
        #endregion

        #region File retrieval and manipulation
        public void RenameFileDatabase(string newFileName)
        {
            if (File.Exists(Path.Combine(RootPathToDatabase, FileName)))
            {
                // SAULXXX Should really check for failure, as TryMove will return true/false
                FilesFolders.TryMoveFileIfExists(
                     Path.Combine(RootPathToDatabase, FileName),
                     Path.Combine(RootPathToDatabase, newFileName));  // Change the file name to the new file name
                FileName = newFileName; // Store the file name
                Database = new(Path.Combine(RootPathToDatabase, newFileName));          // Recreate the database connecction
            }
        }

        // Insert one or more rows into a table
        // ReSharper disable once UnusedMember.Local
        private void InsertRows(string table, List<List<ColumnTuple>> insertionStatements)
        {
            CreateBackupIfNeeded();
            SqlOperationResult insertRowsResult = Database.Insert(table, insertionStatements);
            if (!insertRowsResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in InsertRows", this.FilePath, insertRowsResult);
            }
        }
        #endregion

        #region Markers
        /// <summary>
        /// Get all markers for the specified file.
        /// This is done by getting the marker list associated with all counters representing the current row
        /// It will have a MarkerCounter for each control, even if there may be no metatags in it
        /// </summary>
        public List<MarkersForCounter> MarkersGetMarkersForCurrentFile(long fileID)
        {
            List<MarkersForCounter> markersForAllCounters = [];

            // Get the current row number of the id in the marker table
            MarkerRow markersForImage = Markers.Find(fileID);
            if (markersForImage == null)
            {
                return markersForAllCounters;
            }

            // Iterate through the columns, where we create a MarkersForCounter for each control and add it to the MarkersForCounter list
            foreach (string dataLabel in markersForImage.DataLabels)
            {
                // create a marker for each point and add it to the counter 
                MarkersForCounter markersForCounter = new(dataLabel);
                string pointList;
                try
                {
                    pointList = markersForImage[dataLabel];
                }
                catch (Exception exception)
                {
                    TracePrint.PrintMessage($"Read of marker failed for dataLabel '{dataLabel}'. {exception}");
                    pointList = string.Empty;
                }
                markersForCounter.ParsePointList(pointList);
                markersForAllCounters.Add(markersForCounter);
            }
            return markersForAllCounters;
        }

        // Get all markers from the Markers table and load it into the data table
        private void MarkersLoadRowsFromDatabase()
        {
            string markersQuery = Sql.SelectStarFrom + DBTables.Markers;
            Markers = new(Database.GetDataTableFromSelect(markersQuery), row => new(row));
        }

        // Add an empty new row to the marker list if it isnt there. Return true if we added it, otherwise false 
        public bool MarkersTryInsertNewMarkerRow(long imageID)
        {
            if (Markers.Find(imageID) != null)
            {
                // There should already be a row for this, so don't create one
                return false;
            }
            List<ColumnTuple> columns = [new(DatabaseColumn.ID, imageID.ToString())];

            // Set each marker value to its default
            foreach (ControlRow controlRow in Controls)
            {
                if (controlRow.Type == Control.Counter)
                {
                    columns.Add(new(controlRow.DataLabel, DatabaseValues.DefaultMarkerValue));
                }
            }

            List<List<ColumnTuple>> insertionStatements = [columns];
            SqlOperationResult insertMarkerResult = Database.Insert(DBTables.Markers, insertionStatements);
            while (!insertMarkerResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "add a marker", insertMarkerResult, this.FilePath);
                if (retryChoice != true)
                {
                    UndoHistory.Clear("A marker change could not be saved");
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return false;
                }
                insertMarkerResult = Database.Insert(DBTables.Markers, insertionStatements);
            }
            // Recorded for undo: the new row (see UndoRecordMarkerRowChange)
            UndoRecordMarkerRowChange(imageID, null, columns.ToDictionary(column => column.Name, column => column.Value));

            // PERFORMANCE: This is inefficient, as it rereads the entire Markers table from the database
            MarkersLoadRowsFromDatabase(); // Update the markers list to include this new row

            return true;
        }

        /// <summary>
        /// Set the list of marker points on the current row in the marker table. 
        /// </summary>
        public void MarkersUpdateMarkerRow(long imageID, MarkersForCounter markersForCounter)
        {
            // Check the arguments for null 
            ThrowIf.IsNullArgument(markersForCounter, nameof(markersForCounter));

            // Find the current row number
            MarkerRow marker = Markers.Find(imageID);
            if (marker == null)
            {
                TracePrint.PrintMessage($"Image ID {imageID} missing in markers table.");
                return;
            }

            // Update the database and datatable
            // Note that I repeated the null check here, as for some reason it was still coming up as a CA1062 warning
            ThrowIf.IsNullArgument(markersForCounter, nameof(markersForCounter));
            string oldPointList = marker[markersForCounter.DataLabel];
            string newPointList = markersForCounter.GetPointList();
            marker[markersForCounter.DataLabel] = newPointList;
            if (UpdateSyncMarkerToDatabase(marker))
            {
                // Recorded for undo: only this counter's point list changed, although the whole row is written
                UndoRecordMarkerRowChange(imageID,
                    new() { [markersForCounter.DataLabel] = oldPointList },
                    new() { [markersForCounter.DataLabel] = newPointList });
            }
        }

        /// <summary>
        /// Set the list of marker points on the current row in the marker table. 
        /// </summary>
        public void MarkersRemoveMarkerRow(long imageID)
        {
            // Find the current row number
            MarkerRow marker = Markers.Find(imageID);
            if (marker == null)
            {
                TracePrint.PrintMessage($"Image ID {imageID} missing in markers table.");
                return;
            }
            // Recorded for undo once removed: the whole row as it was
            Dictionary<string, string> removedRow = new() { [DatabaseColumn.ID] = imageID.ToString() };
            foreach (string dataLabel in marker.DataLabels)
            {
                removedRow[dataLabel] = marker[dataLabel];
            }
            Markers.RemoveAt(Markers.IndexOf(marker));
            // Update the database and datatable
            // Note that I repeated the null check here, as for some reason it was still coming up as a CA1062 warning
            List<string> whereClauses = [DatabaseColumn.ID + Sql.Equal + imageID];
            SqlOperationResult deleteMarkerResult = Database.Delete(DBTables.Markers, whereClauses);
            while (!deleteMarkerResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "remove a marker", deleteMarkerResult, this.FilePath);
                if (retryChoice != true)
                {
                    UndoHistory.Clear("A marker change could not be saved");
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                deleteMarkerResult = Database.Delete(DBTables.Markers, whereClauses);
            }
            UndoRecordMarkerRowChange(imageID, removedRow, null);
        }
        #endregion

        #region FolderMetadata Schema Creation
        public void CreateFolderMetadataTablesIfNeeded()
        {
            // Either is null if its folder data table couldn't be read (e.g., it is missing because creating it failed),
            // in which case there are no levels to create tables for
            if (MetadataInfo == null || MetadataControlsByLevel == null)
            {
                return;
            }
            foreach (MetadataInfoRow row in MetadataInfo)
            {
                string tableName = MetadataComposeTableNameFromLevel(row.Level);
                if (Database.TableExists(tableName))
                {
                    // A table representing that level already exists, so no need to do anything
                    continue;
                }
                // A table representing that level does not exist, so we can skip it
                if (false == MetadataControlsByLevel.ContainsKey(row.Level))
                {
                    // TracePrint.PrintMessage($"Key {row.ID} is not present in MetadataControlsByLevel, but its not.");
                    continue;
                }
                TryGenerateFolderMetadataTable(tableName, MetadataControlsByLevel[row.Level]);
            }
        }

        private void TryGenerateFolderMetadataTable(string tableName, DataTableBackedList<MetadataControlRow> metadataControlRows)
        {
            // We don't create empty tables
            if (0 == metadataControlRows.RowCount)
            {
                return;
            }

            // Create the table from the template
            // These columns are common to all FolderMetadataTables
            List<SchemaColumnDefinition> schemaColumnDefinitions =
            [
                new(DatabaseColumn.ID, Sql.CreationStringPrimaryKey), // It begins with the ID integer primary key
                new(DatabaseColumn.FolderDataPath, Sql.Text)
            ];


            foreach (MetadataControlRow controlRow in metadataControlRows)
            {
                // Create a column  as defined by each MetadataControlRow, but invoked using the base CommonControlRow class 
                schemaColumnDefinitions.Add(CreateFileDataColumnDefinition(controlRow));
            }
            SqlOperationResult createFolderMetadataResult = Database.CreateTable(tableName, schemaColumnDefinitions);
            if (!createFolderMetadataResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, $"The problem occurred in TryGenerateFolderMetadataTable ({tableName} CreateTable)", this.FilePath, createFolderMetadataResult);
            }
        }
        #endregion

        #region Metadata data structure manipulation
        // Get all Metadata for the various metadata tables, by level, and load it into the data table
        public void MetadataTableLoadRowsFromDatabase()
        {
            MetadataTablesByLevel = [];
            if (null == MetadataInfo)
            {
                // Nothing to load, as there is no MetadataInfo table. 
                return;
            }
            foreach (MetadataInfoRow metadataInfoRow in MetadataInfo)
            {
                // Populate this level's metadata struture from its corresponding table (if the table exists)
                string tableName = MetadataComposeTableNameFromLevel(metadataInfoRow.Level);
                if (Database.TableExists(tableName))
                {
                    string metadataQuery = Sql.SelectStarFrom + tableName;
                    MetadataTablesByLevel.Add(metadataInfoRow.Level, new(Database.GetDataTableFromSelect(metadataQuery), row => new(row)));
                }
            }
        }

        public void MetadataTableLoadRowsFromDatabase(int level)
        {
            // Clear that level (works even if it doesn't exist
            MetadataTablesByLevel.Remove(level);

            // Populate this level's metadata struture from its corresponding table (if the table exists)
            string tableName = MetadataComposeTableNameFromLevel(level);
            if (Database.TableExists(tableName))
            {
                string metadataQuery = Sql.SelectStarFrom + tableName;
                MetadataTablesByLevel.Add(level, new(Database.GetDataTableFromSelect(metadataQuery), row => new(row)));
            }
        }

        public void MetadataTablesAndDatabaseUpsertRow(int level, string relativePathToCurrentImage, Dictionary<string, string> dataLabelsAndValues)
        {
            // Creating the folder's row is recorded for undo (see UndoRecordFolderRowAdded). The panel that creates it groups this with
            // any values it then fills in (see MetadataDataEntryPanel.AddMetadata_OnClick), so they are undone together.
            string tableName = MetadataComposeTableNameFromLevel(level);
            string query = $"{Sql.SelectStarFrom} {tableName} {Sql.Where} {DatabaseColumn.FolderDataPath} {Sql.Equal} {Sql.Quote(relativePathToCurrentImage)}";
            DataTable dataTable = Database.GetDataTableFromSelect(query);

            List<ColumnTuple> columnTupleList = [];
            foreach (KeyValuePair<string, string> kvp in dataLabelsAndValues)
            {
                columnTupleList.Add(new(kvp.Key, kvp.Value));
            }


            if (dataTable.Rows.Count == 0)
            {
                // The row doesn't exist, so insert it
                // Create a list matching fields we need to update
                List<List<ColumnTuple>> newTableTuples = [columnTupleList];
                SqlOperationResult insertUpsertResult = Database.Insert(tableName, newTableTuples);
                while (!insertUpsertResult.Success)
                {
                    bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save this folder's metadata", insertUpsertResult, this.FilePath);
                    if (retryChoice != true)
                    {
                        if (retryChoice == false)
                        {
                            Application.Current.Shutdown();
                        }
                        return;
                    }
                    insertUpsertResult = Database.Insert(tableName, newTableTuples);
                }

                // Now add it to the metadataTable
                MetadataTableLoadRowsFromDatabase(level);
                UndoRecordFolderRowAdded(level, relativePathToCurrentImage);
                return;
            }

            // If we get to here, then the row exists. So we just need to update it instead
            ColumnTuplesWithWhere ctww = new(columnTupleList, (long)dataTable.Rows[0][DatabaseColumn.ID]);
            SqlOperationResult updateUpsertResult = Database.Update(tableName, ctww);
            while (!updateUpsertResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save this folder's metadata", updateUpsertResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                updateUpsertResult = Database.Update(tableName, ctww);
            }
        }

        // Set a value in the metadata table and the database for the folder at this level. Returns false if that folder has no metadata row.
        public bool MetadataTablesAndDatabaseUpdateValue(int level, string relativePathPart, string dataLabel, string value)
        {
            MetadataRow row = MetadataTablesGetRow(level, relativePathPart);
            if (row == null)
            {
                return false;
            }
            string oldValue = row[dataLabel];
            ColumnTuplesWithWhere columnToUpdate = new();
            columnToUpdate.Columns.Add(new(dataLabel, value));
            columnToUpdate.SetWhere(new ColumnTuple(DatabaseColumn.FolderDataPath, relativePathPart));
            SqlOperationResult updateResult = Database.Update(MetadataComposeTableNameFromLevel(level), columnToUpdate);
            if (false == updateResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in MetadataTablesAndDatabaseUpdateValue", FilePath, updateResult);
                return false;
            }
            row[dataLabel] = value;
            UndoRecordFolderDataChange(level, relativePathPart, dataLabel, dataLabel, oldValue, value);
            return true;
        }

        public void MetadataUpdateFolderDataPath(int level, string oldpath, string newPath)
        {
            string tableName = MetadataComposeTableNameFromLevel(level);
            if (false == Database.TableExists(tableName))
            {
                return;
            }
            UndoHistory.Clear("Folder data was changed");
            Dictionary<string, string> currentAndNewValuePairs = new()
            {
                { oldpath, newPath }
            };
            SqlOperationResult updatePathResult = Database.UpdateParticularColumnValuesWithNewValues(tableName, DatabaseColumn.FolderDataPath, currentAndNewValuePairs);
            if (!updatePathResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in MetadataUpdateFolderDataPath", this.FilePath, updatePathResult);
            }
        }

        public Dictionary<string, string> MetadataGetDataLabels(int level)
        {
            return MetadataGetDataLabels(level, string.Empty);
        }
        public Dictionary<string, string> MetadataGetDataLabels(int level, string orderByString)
        {
            Dictionary<string, string> dataLabelsAndTypes = [];
            string query = string.IsNullOrWhiteSpace(orderByString)
                ? $"{Sql.Select} {Control.DataLabel} {Sql.Comma} {Control.Type}{Sql.From} {DBTables.MetadataTemplate} {Sql.Where} {Control.Level} {Sql.Equal} {level}"
                : $"{Sql.Select} {Control.DataLabel} {Sql.Comma} {Control.Type}{Sql.From} {DBTables.MetadataTemplate} {Sql.Where} {Control.Level} {Sql.Equal} {level} {Sql.OrderBy} {orderByString}";

            DataTable datatable = Database.GetDataTableFromSelect(query);
            for (int i = 0; i < datatable.Rows.Count; i++)
            {
                // Dictionary entry is datalabel, type
                dataLabelsAndTypes.Add((string)datatable.Rows[i][0], (string)datatable.Rows[i][1]);
            }
            return dataLabelsAndTypes;
        }

        // Return a dictionary comprised of datalabel, type pairs
        public Dictionary<string, string> MetadataGetDataLabelsInSpreadsheetOrder(int level)
        {
            return MetadataGetDataLabels(level, Control.SpreadsheetOrder);
        }

        // Return a dictionary comprised of datalabel, type pairs but only for rows with its Export flag on
        public Dictionary<string, string> MetadataGetDataLabelsInSpreadsheetOrderForExport(int level)
        {
            Dictionary<string, string> allDataLabelsAndTypes = MetadataGetDataLabelsInSpreadsheetOrder(level);
            Dictionary<string, string> dataLabelsAndTypesForExport = [];
            foreach (string key in allDataLabelsAndTypes.Keys)
            {
                MetadataControlRow row = GetControlFromMetadataControls(key, level);
                if (row.ExportToCSV)
                {
                    // We only include rows that are flagged for export
                    dataLabelsAndTypesForExport.Add(key, allDataLabelsAndTypes[key]);
                }
            }
            return dataLabelsAndTypesForExport;
        }


        public MetadataRow MetadataTablesGetRow(int level, string relativePathPart)
        {
            DataTableBackedList<MetadataRow> metadataRows = MetadataTablesByLevel[level];
            if (null == metadataRows || metadataRows.RowCount == 0)
            {
                return null;
            }

            foreach (MetadataRow row in metadataRows)
            {
                if (row[DatabaseColumn.FolderDataPath] == relativePathPart)
                {
                    return row;
                }
            }
            return null;
        }
        // Return whether a metadata level exists in the MetadataTables data structure
        public bool MetadataTablesIsLevelPresent(int level)
        {
            return MetadataTablesByLevel.ContainsKey(level);
        }

        // Unused but keep for now in case it becomes useful at some point
        // Return whether a metadata level both exists and is populated in the MetadataTables data structure
        //public bool MetadataTablesIsLevelPopulated(int level)
        //{
        //    return MetadataTablesIsLevelPresent(level) && MetadataTablesByLevel[level].RowCount > 0;
        //}

        public bool MetadataTablesIsLevelAndRelativePathPresent(int level, string relativePathPart)
        {
            if (false == MetadataTablesIsLevelPresent(level))
            {
                return false;
            }
            DataTableBackedList<MetadataRow> metadataRows = MetadataTablesByLevel[level];
            if (null == metadataRows || metadataRows.RowCount == 0)
            {
                return false;
            }

            foreach (MetadataRow row in metadataRows)
            {
                if (row[DatabaseColumn.FolderDataPath] == relativePathPart)
                {
                    return true;
                }
            }
            return false;
        }

        public static string MetadataComposeTableNameFromLevel(int level)
        {
            return $"Level{level}";
        }

        // Return true iff our folder level structure appears to be a CamtrapDP standard.
        // We may want to put in more checks, e.g., to see if some of the required CamtrapDP fields are in a level
        public bool MetadataTablesIsCamtrapDPStandard()
        {
            // Check if the template was created using the CamtrapDP standard
            if (string.IsNullOrEmpty(ImageSet.Standard) || ImageSet.Standard != Constant.Standards.CamtrapDPStandard)
            {
                return false;
            }

            // Just in case, do a few other checks to see if it (sort of) conforms to the CamtrapDP standard.
            // We could make this more robust by checking to see if all the required fields are present, but that is something to do later.
            if (null == MetadataInfo || MetadataInfo.RowCount != 2)
            {
                // Needs to be a metadata table with two levels
                return false;
            }

            bool dataPackagePresent = false;
            bool deploymentPresent = false;

            foreach (MetadataInfoRow row in MetadataInfo)
            {
                if (row.Level == 1 && row.Alias == CamtrapDPConstants.ResourceLevels.DataPackage)
                {
                    dataPackagePresent = true;
                }
                else if (row.Level == 2 && row.Alias == CamtrapDPConstants.ResourceLevels.Deployments)
                {
                    deploymentPresent = true;
                }
            }
            return dataPackagePresent && deploymentPresent;
        }
        #endregion

        #region ImageSet manipulation
        private void ImageSetLoadFromDatabase()
        {
            string imageSetQuery = Sql.SelectStarFrom + DBTables.ImageSet + Sql.Where + DatabaseColumn.ID + Sql.Equal + DatabaseValues.ImageSetRowID;
            DataTable imageSetTable = Database.GetDataTableFromSelect(imageSetQuery);
            ImageSet = new(imageSetTable.Rows[0]);
            imageSetTable.Dispose();
        }
        #endregion

        #region Detections - Populate the Database (with progress bar)
        // To help determine periodic updates to the progress bar 
        private DateTime lastRefreshDateTime = DateTime.Now;
        public bool ReadyToRefresh()
        {
            TimeSpan intervalFromLastRefresh = DateTime.Now - lastRefreshDateTime;
            if (intervalFromLastRefresh > ThrottleValues.ProgressBarRefreshInterval)
            {
                lastRefreshDateTime = DateTime.Now;
                return true;
            }
            return false;
        }

        private void PStream_BytesRead(object sender, ProgressStreamReportEventArgs args)
        {
            Progress<ProgressBarArguments> progressHandler = new(value =>
            {
                UpdateProgressBar(GlobalReferences.BusyCancelIndicator, value.PercentDone, value.Message, value.IsCancelEnabled, value.IsIndeterminate);
            });
            IProgress<ProgressBarArguments> progress = progressHandler;

            long current = args.StreamPosition;
            long total = args.StreamLength;
            double p = current / ((double)total);
            if (ReadyToRefresh())
            {
                // Update the progress bar
                progress.Report(new((int)(100 * p), "Reading the recognition file...", true, false));
            }
        }
        public static void UpdateProgressBar(BusyCancelIndicator busyCancelIndicator, int percent, string message, bool isCancelEnabled, bool isIndeterminate)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                // Code to run on the GUI thread.
                // Check the arguments for null 
                ThrowIf.IsNullArgument(busyCancelIndicator, nameof(busyCancelIndicator));

                // Set it as a progressive or indeterminate bar
                busyCancelIndicator.IsIndeterminate = isIndeterminate;

                // Set the progress bar position (only visible if determinate)
                busyCancelIndicator.Percent = percent;

                // Update the text message
                busyCancelIndicator.Message = message;

                // Update the cancel button to reflect the cancelEnabled argument
                busyCancelIndicator.CancelButtonIsEnabled = isCancelEnabled;
                busyCancelIndicator.CancelButtonText = isCancelEnabled ? "Cancel" : "Updating the database ...";
            });
        }
        public void InsertDetection(List<List<ColumnTuple>> detectionInsertionStatements)
        {
            SqlOperationResult insertDetectionResult = Database.Insert(DBTables.Detections, detectionInsertionStatements);
            while (!insertDetectionResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "import recognition data", insertDetectionResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                insertDetectionResult = Database.Insert(DBTables.Detections, detectionInsertionStatements);
            }
        }

        public void InsertDetectionsVideo(List<List<ColumnTuple>> detectionsVideoInsertionStatements)
        {
            SqlOperationResult insertDetVideoResult = Database.Insert(DBTables.DetectionsVideo, detectionsVideoInsertionStatements);
            while (!insertDetVideoResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "import recognition data", insertDetVideoResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return;
                }
                insertDetVideoResult = Database.Insert(DBTables.DetectionsVideo, detectionsVideoInsertionStatements);
            }
        }

        // Try to read the recognition data from the Json file into the Recognizer structure,
        // where we trim detections/classifications below a certain confidence level and only keep the best classification
        // A progress bar is displayed
        // Success: returns a filled in Recognizer structure
        // Failure: returns null
        public async Task<Recognizer> JsonDeserializeRecognizerFileAsync(string path)
        {
            if (File.Exists(path) == false)
            {
                return null;
            }

            Recognizer jsonRecognizer = null;
            await using ProgressStream ps = new(File.OpenRead(path), GlobalReferences.CancelTokenSource);
            ps.BytesRead += PStream_BytesRead;

            using TextReader sr = new StreamReader(ps);
            TextReader capturedSr = sr;
            await Task.Run(() =>
            {
                try
                {
                    using JsonReader reader = new JsonTextReader(capturedSr);
                    JsonSerializer serializer = new();
                    jsonRecognizer = serializer.Deserialize<Recognizer>(reader);

                    // Timelapse reserves detection category 0 for Empty. If the file numbers its detection categories from 0 (e.g., 0 = animal), shift them all up by 1
                    if (jsonRecognizer.ShiftZeroBasedDetectionCategoriesIfNeeded())
                    {
                        AppLog.Warning($"JsonDeserializeRecognizerFileAsync: {path} numbers its detection categories from 0, so they were all shifted up by 1.");
                    }

                    // Fix a known but rare recognition bug where no classification label is provided
                    // Replaces buggy classification category with a label "unknownClassification" and removes the corresponding description (if any)
                    jsonRecognizer.CorrectForEmpyClassificationLabels();

                    // trim detections/ classifications below a certain confidence level and only keep the best classification
                    jsonRecognizer.TrimAndSortRecognitionsAsNeeded();
                }

                catch (Exception e)
                {
                    if (e is TaskCanceledException)
                    {
                        // Signal cancellation by returning a non-null recognizer whose info is null.
                        // Do NOT replace GlobalReferences.CancelTokenSource here — this runs on a
                        // background thread and would race the UI thread. The caller always reaches
                        // BusyCancelIndicator.Reset() on the UI thread, which replaces the token
                        // source correctly at the right time.
                        jsonRecognizer = new();
                    }
                    else
                    {
                        jsonRecognizer = null;
                    }
                }
            }).ConfigureAwait(true);

            return jsonRecognizer;
        }

        public async Task<RecognizerImportResultEnum> PopulateRecognitionTablesFromRecognizerAsync(Recognizer jsonRecognizer, List<string> foldersInDBListButNotInJSon, List<string> foldersInJsonButNotInDB, List<string> foldersInBoth, bool tryMerge, IProgress<ProgressBarArguments> progress, CancellationTokenSource cancelTokenSource)
        {
            // Check the arguments for null 
            ThrowIf.IsNullArgument(foldersInDBListButNotInJSon, nameof(foldersInDBListButNotInJSon));
            ThrowIf.IsNullArgument(foldersInJsonButNotInDB, nameof(foldersInJsonButNotInDB));
            ThrowIf.IsNullArgument(foldersInBoth, nameof(foldersInBoth));

            // Importing recognitions isn't undoable, so earlier edits can no longer be undone either
            UndoHistory.Clear("Recognitions were imported");
            RecognizerImportResultEnum result = await Task.Run(() =>
            {
                try
                {
                    progress.Report(new(0, "Examining database recognitions...", true, true));

                    // Fill in the jsonRecognizer info structure as needed to ensure it is filled in with reasonable values
                    PopulateRecognizerInfoWithDefaultValuesAsNeeded(jsonRecognizer.info);

                    // flag indicating if the detections database already exists

                    bool clearDBRecognitionData = true;

                    // the starting index to be used for inserts using the DetectionID
                    long dbStartingDetectionID = 1;

                    // Resetting these tables to null will force reading the new values into them
                    // TODO: Put this somewhere else in case the user aborts the update!
                    // Also Update this comment: Resetting these tables to null will force reading the new values into them
                    detectionDataTable = null; // to force repopulating the data structure if it already exists.
                    detectionCategoriesDictionary = null;

                    // If we were told to tryMerge and detections exist, we merge the json file detections with the db detections. If so, we also have to do some error checking and possibly updates
                    // for the detection and classification categories and the info structure
                    bool mergeDetections = tryMerge && DetectionsExists();
                    if (mergeDetections)
                    {
                        // Generate several dictionaries reflecting the contents of several detection tables as currently held in the database
                        Dictionary<string, string> dbDetectionCategories = [];
                        Dictionary<string, string> dbClassificationCategories = [];
                        Dictionary<string, string> dbClassificationDescriptions = [];
                        Dictionary<string, object> dbInfoDictionary = [];
                        RecognitionUtilities.GenerateRecognitionDictionariesFromDB(Database, dbInfoDictionary, dbDetectionCategories, dbClassificationCategories, dbClassificationDescriptions);

                        //
                        // INFO structures
                        //

                        // Step 1. Generate a new info structure that is a best effort combination of the db and json info structure,
                        //         and then update the jsonRecognizer to match that. Note the we do it even if no update is really needed, as its lightweight
                        Dictionary<string, object> newInfoDict = RecognitionUtilities.GenerateBestRecognitionInfoFromTwoInfos(dbInfoDictionary, jsonRecognizer.info);
                        jsonRecognizer.info.detector = (string)newInfoDict[InfoColumns.Detector];
                        jsonRecognizer.info.detector_metadata.megadetector_version = (string)newInfoDict[InfoColumns.DetectorVersion];
                        jsonRecognizer.info.detection_completion_time = (string)newInfoDict[InfoColumns.DetectionCompletionTime];
                        jsonRecognizer.info.classifier = (string)newInfoDict[InfoColumns.Classifier];
                        jsonRecognizer.info.classification_completion_time = (string)newInfoDict[InfoColumns.ClassificationCompletionTime];
                        jsonRecognizer.info.detector_metadata.typical_detection_threshold = (float)newInfoDict[InfoColumns.TypicalDetectionThreshold];
                        jsonRecognizer.info.detector_metadata.conservative_detection_threshold = (float)newInfoDict[InfoColumns.ConservativeDetectionThreshold];
                        jsonRecognizer.info.classifier_metadata.typical_classification_threshold = (float)newInfoDict[InfoColumns.TypicalClassificationThreshold];

                        if (cancelTokenSource.Token.IsCancellationRequested)
                        {
                            return RecognizerImportResultEnum.Cancelled;
                        }


                        // Step 2.DETECTIONS categories: Merge the DB and Json detection categories if they are compatable
                        // Remove the 0 works even if that key doesn't exist: Empty key/value pair, as that is artificially generated by timelapse and is not in the JSON
                        dbDetectionCategories.Remove("0");

                        // Get a Dictionary that indicates if we need to remap the json detection category [key] to a dbDetectionCategory [value]
                        if (RemapAndReplaceCategoryNumbersIfNeeded(dbDetectionCategories, jsonRecognizer.detection_categories,
                                out Dictionary<string, string> remappedCategoryDict, out Dictionary<string, string> detectionCategoryLookupMappingDict))
                        {
                            // 1st: Replace the json detection category numbers with the new mapping
                            jsonRecognizer.detection_categories = remappedCategoryDict;

                            // 2nd: for each image identified in the recognition file,
                            //      remap (if needed) the json detection category numbers to the new mapping identified in the lookup table
                            //      Each detection is looked up once, as remapping one mapping at a time would chain them (e.g., 0->1 then 1->2 would turn a 0 into a 2)
                            foreach (image image in jsonRecognizer.images)
                            {
                                if (image.detections == null)
                                {
                                    // The json file may actually report some detections as null rather than an empty list, in which case we just skip it.
                                    continue;
                                }
                                foreach (detection detection in image.detections)
                                {
                                    if (detection.category != null && detectionCategoryLookupMappingDict.TryGetValue(detection.category, out string newCategoryNumber))
                                    {
                                        detection.category = newCategoryNumber;
                                    }
                                }
                            }
                        }

                        // 3rd. Merge the DB and Json detection categories
                        if (Dictionaries.MergeDictionaries(dbDetectionCategories, jsonRecognizer.detection_categories, out Dictionary<string, string> mergedDetectionCategories, out _))
                        {
                            // Debug.Print("merged succeeded for detection categories");
                            jsonRecognizer.detection_categories = new(mergedDetectionCategories);
                        }
                        else
                        {
                            // Debug.Print("merged failed for detection categories");
                            return RecognizerImportResultEnum.IncompatibleDetectionCategories;
                        }


                        // Step 3. CLASSIFICATION categories: Merge the DB and Json classificaton categories if they are compatable

                        // Get a Dictionary that indicates if we need to remap the json classification category [key] to a dbClassificationCategory [value]
                        // and another lookup dictionary containing old/new category number pairs
                        if (RemapAndReplaceCategoryNumbersIfNeeded(dbClassificationCategories, jsonRecognizer.classification_categories,
                                out Dictionary<string, string> remappedClassificationCategoryDict, out Dictionary<string, string> classificationCategoryLookupMappingDict))
                        {
                            // 1st: Replace the classification_categories with the new mapping
                            jsonRecognizer.classification_categories = remappedClassificationCategoryDict;

                            // 2nd: Update the classification_category_descriptions (if it exists) to those new numbers as well 
                            if (null != jsonRecognizer.classification_category_descriptions)
                            {
                                Dictionary<string, string> newClassification_category_descriptions = [];
                                foreach (KeyValuePair<string, string> kvp in jsonRecognizer.classification_category_descriptions)
                                {
                                    // remapped: generate a new item with the new key
                                    newClassification_category_descriptions.Add(
                                        classificationCategoryLookupMappingDict.TryGetValue(kvp.Key, out var newCategoryNumber)
                                            ? newCategoryNumber
                                            : kvp.Key, kvp.Value);
                                }

                                jsonRecognizer.classification_category_descriptions = newClassification_category_descriptions;
                            }

                            // 3rd: remap the actual json classification numbers to the new updated category numbers if needed
                            foreach (image image in jsonRecognizer.images)
                            {
                                if (image.detections == null)
                                {
                                    // The json file may actually report some detections as null rather than an empty list, in which case we just skip it.
                                    continue;
                                }
                                foreach (detection detection in image.detections)
                                {
                                    foreach (object[] classification in detection.classifications)
                                    {
                                        if (classificationCategoryLookupMappingDict.TryGetValue((string)classification[0], out string newCategoryNumber))
                                        {
                                            classification[0] = newCategoryNumber;
                                        }
                                    }
                                }
                            }
                        }

                        // 4th. Merge the DB and Json clasification categories if they are compatable
                        // Check if the new classfication categories are the same or at least a subset of the old ones.
                        // If they are, then we can just use the existing DB categories as they will apply to the new categories.
                        // Note that this check is jsut here for safety, as the classificaiton categories should always be mergable.
                        if (Dictionaries.MergeDictionaries(dbClassificationCategories, jsonRecognizer.classification_categories, out Dictionary<string, string> mergedClassificationCategories, out _))
                        {
                            // Debug.Print("merged succeeded for classification categories");
                            jsonRecognizer.classification_categories = new(mergedClassificationCategories);
                        }
                        else
                        {
                            // Should not happen
                            return RecognizerImportResultEnum.IncompatibleClassificationCategories;
                        }

                        // 5th. Merge the DB and Json classification_category_descriptions if they are compatible
                        jsonRecognizer.classification_category_descriptions = Dictionaries.MergeDictionariesPreferringNonEmptyValues(
                            dbClassificationDescriptions, jsonRecognizer.classification_category_descriptions);

                        clearDBRecognitionData = false; // just to make it more readable

                        progress.Report(new(0, "Retrieving recognitions from the database. Please wait...", true, true));
                        if (cancelTokenSource.Token.IsCancellationRequested)
                        {
                            return RecognizerImportResultEnum.Cancelled;
                        }
                        DataTable dbDetectionTable = Database.GetDataTableFromSelect(
                                    Sql.Select + DatabaseColumn.File + Sql.Comma
                                    + DatabaseColumn.RelativePath + Sql.Comma
                                    + DBTables.Detections + ".*"
                                    + Sql.From + DBTables.Detections
                                    + Sql.InnerJoin + DBTables.FileData + Sql.On
                                    + DBTables.FileData + Sql.Dot + DatabaseColumn.ID
                                    + Sql.Equal
                                    + DBTables.Detections + Sql.Dot + DatabaseColumn.ID);
                        if (cancelTokenSource.Token.IsCancellationRequested)
                        {
                            return RecognizerImportResultEnum.Cancelled;
                        }

                        // As we will be inserting records, get the max DetectionID, and add 1 to it. This will be the starting detectionID for insertions

                        long i = 0;
                        long count = dbDetectionTable.Rows.Count;
                        foreach (DataRow dr in dbDetectionTable.Rows)
                        {
                            dbStartingDetectionID = Math.Max(Convert.ToInt64(dr["detectionID"]), dbStartingDetectionID);
                            if (i % 10000 == 0)
                            {
                                if (cancelTokenSource.Token.IsCancellationRequested)
                                {
                                    return RecognizerImportResultEnum.Cancelled;
                                }
                                int percent = Convert.ToInt32(i * 100.0 / count);
                                progress.Report(new(percent,
                                    $"Examining your existing recognitions ({i:N2}/{count:N2})...", true, false));
                            }
                            i++;
                        }
                        dbStartingDetectionID++;

                        // Foreach  detection, check if it exists in the database detection table.
                        // If it does, delete all references to that file (via the ID) in the database
                        progress.Report(new(0, "Comparing recognitions. Please wait...", true, true));
                        if (cancelTokenSource.Token.IsCancellationRequested)
                        {
                            return RecognizerImportResultEnum.Cancelled;
                        }
                        List<string> queries = [];

                        foreach (image image in jsonRecognizer.images)
                        {
                            // check whether the image file in the json exists in the recognizer table.
                            string file = Path.GetFileName(image.file);
                            string relativePath = Path.GetDirectoryName(image.file);

                            DataRow[] rows = dbDetectionTable.Select(DatabaseColumn.File + Sql.Equal + Sql.Quote(file) + Sql.And + DatabaseColumn.RelativePath + Sql.Equal + Sql.Quote(relativePath));
                            if (rows.Length > 0)
                            {
                                // As the file exists in the detections database, delete all instances of its entry via its ID.
                                // We only need to retrieve the ID in the first row, as all others will be the same for that file. 
                                // Note that:
                                // - new entries for that file will be created later from the json
                                // - other existing entries in the DB will remain as is
                                DataRow row = rows[0];
                                // create an query where we delete detections with the file's ID from the database
                                // Form: Delete From Detections Where ID = 'the id of that file'
                                string query = Sql.DeleteFrom + DBTables.Detections + Sql.Where + DatabaseColumn.ID + Sql.Equal + row[DatabaseColumn.ID];
                                queries.Add(query);
                            }
                        }

                        if (queries.Count > 0)
                        {
                            // If the index wasn't created previously, make sure its there as otherwise its painfully slow.
                            IndexCreateForDetectionsIfNeeded();
                            // Delete these detections and classifications
                            SqlOperationResult removeResult = Database.ExecuteNonQueryWithRollback(queries, progress, "Removing unneeded recognitions. Please wait...", 500);
                            while (!removeResult.Success)
                            {
                                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "remove unneeded recognition data", removeResult, this.FilePath);
                                if (retryChoice != true)
                                {
                                    if (retryChoice == false)
                                    {
                                        Application.Current.Shutdown();
                                    }
                                    return RecognizerImportResultEnum.Failure;
                                }
                                removeResult = Database.ExecuteNonQueryWithRollback(queries, progress, "Removing unneeded recognitions. Please wait...", 500);
                            }
                        }
                        // At this point, we have deleted the detections and classifications from those images that are both in the
                        // db and the json, which means were are ready to replace them. 
                    }

                    // At this point the db no longer contains detections for images referenced in the json file

                    // PERFORMANCE This check is likely somewhat slow. Check it on large detection files / dbs 
                    if (CompareRecognizerAndDBFolders(jsonRecognizer, foldersInDBListButNotInJSon, foldersInJsonButNotInDB, foldersInBoth) == false)
                    {
                        // No folders in the detections match folders in the databases. Abort without doing anything.
                        return RecognizerImportResultEnum.Failure;
                    }

                    // Prepare the various detection tables. 
                    RecognitionDatabases.PrepareRecognitionTablesAndColumns(Database, DetectionsExists(), clearDBRecognitionData);

                    // PERFORMANCE This method does two things:
                    // - it walks through the jsonRecognizer data structure to construct sql insertion statements
                    // - it invokes the actual insertion in the database.
                    // Both steps are very slow with a very large JSON of detections that matches folders of images.
                    // (e.g., 225 seconds for 2,000,000 images and their detections). Note that I batch insert 50,000 statements at a time. 

                    // Populate the detection tables, which includes it own progress bar indicator
                    RecognitionDatabases.PopulateTables(jsonRecognizer, this, Database, string.Empty, dbStartingDetectionID, progress, 1000);
                    // DetectionExists needs to be primed if it is to save its DetectionExists state
                    DetectionsExists(true);

                    // The above may have altered the two category dictionaries, so lets update them
                    this.detectionCategoriesDictionary = null;
                    CreateDetectionCategoriesDictionaryIfNeeded();
                    this.classificationCategoriesDictionary = null;
                    this.classificationDescriptionsDictionary = null;
                    CreateClassificationCategoriesDictionaryIfNeeded();
                    return RecognizerImportResultEnum.Success;
                }
                catch (Exception ex)
                {
                    AppLog.Error("RecognizerImport: Failed to import recognizer data.", ex);
                    return RecognizerImportResultEnum.Failure;
                }
            }).ConfigureAwait(true);
            return result;
        }

        //Remap and replace CategoryNumbers
        // - The values (category names) of dict2 are compared to dict1.
        // - If they are the same, then we check if the category number is the same
        // - if they differ,
        //    return a dictionary (dict2) that remaps the category number of dict2  <Key> to the correct category number of dict1 <Value>
        //    also return a dictionary (dictNewMapping) that maps the old numbers to the new nubmers e.g., 2,6 means 2 is now remapped to 6
        public static bool RemapAndReplaceCategoryNumbersIfNeeded(Dictionary<string, string> dict1, Dictionary<string, string> dict2, out Dictionary<string, string> dict2Remapped, out Dictionary<string, string> dict1To2lookupMapping)
        {
            dict2Remapped = [];
            dict1To2lookupMapping = [];

            if (dict1 == null || dict1.Count == 0 || dict2 == null || dict2.Count == 0)
            {
                // At least one of the dictionaries is null or empty
                // so no mapping needed
                return false;
            }

            // Get the maximum category number in dict1, and increment it to use in case we have to remap an unseen category from dict2 
            int maxCategoryNumber = -1;
            foreach (KeyValuePair<string, string> kvp in dict1)
            {
                if (Int32.TryParse(kvp.Key, out int keyAsInt) & keyAsInt > maxCategoryNumber)
                {
                    maxCategoryNumber = keyAsInt;
                }
            }
            maxCategoryNumber++;

            Dictionary<string, string> dict1Flipped = [];
            Dictionary<string, string> dict2Flipped = [];

            // Flip the keys and values, as its just easier to work with
            foreach (KeyValuePair<string, string> kvp in dict1)
            {
                if (string.IsNullOrWhiteSpace(kvp.Value))
                {
                    // Skip empty keys
                    continue;
                }
                dict1Flipped.Add(kvp.Value, kvp.Key);
            }

            foreach (KeyValuePair<string, string> kvp in dict2)
            {
                if (string.IsNullOrWhiteSpace(kvp.Value))
                {
                    // Skip empty keys
                    continue;
                }
                dict2Flipped.Add(kvp.Value, kvp.Key);
            }

            foreach (KeyValuePair<string, string> kvp in dict2Flipped)
            {
                // Check and remap if needed how dict2's category numbers maps to dict 1's category number
                if (dict1Flipped.TryGetValue(kvp.Key, out var dict1CategoryNumber))
                {
                    // use dict1's category number which may be the same or different than dict2's category number
                    dict2Remapped.Add(dict1CategoryNumber, kvp.Key);

                    if (dict1CategoryNumber != kvp.Value)
                    {
                        // If it differs, then its a remapped number
                        dict1To2lookupMapping.Add(kvp.Value, dict1CategoryNumber);
                    }
                }
                else
                {
                    // The category label exists in dict1, so just use dict1's category number
                    // This remaps the number if it is different
                    // generate a new dict2 category number as it doesn't exist in dict1
                    dict2Remapped.Add(maxCategoryNumber.ToString(), kvp.Key);
                    dict1To2lookupMapping.Add(kvp.Value, maxCategoryNumber.ToString());
                    maxCategoryNumber++;
                }
            }
            return dict1To2lookupMapping.Count != 0;
        }

        public static void RemapAndReplaceDescriptonNumbersIfNeeded(
            Dictionary<string, string> sourceDescriptions,
            Dictionary<string, string> classificationLookupMapping,
            out Dictionary<string, string> remappedClassificationDescriptionsDict)
        {
            remappedClassificationDescriptionsDict = [];
            if (null == sourceDescriptions || sourceDescriptions.Count == 0 || null == classificationLookupMapping || classificationLookupMapping.Count == 0)
            {
                return;
            }
            foreach (KeyValuePair<string, string> kvp in sourceDescriptions)
            {
                // The category label does not exist in sourceDescriptions, so just copy the unaltered pair
                // use the remapped
                remappedClassificationDescriptionsDict.Add(
                    classificationLookupMapping.TryGetValue(kvp.Key, out string newCategoryNumber)
                        ? newCategoryNumber
                        : kvp.Key, kvp.Value);
            }
        }
        #endregion

        #region Update Json with default values as needed
        // Update the jsonRecognizer info table as needed to ensure it is filled in with reasonable values
        private static void PopulateRecognizerInfoWithDefaultValuesAsNeeded(info info)
        {
            // If there is no info field in the json file, create a new structure
            // which will eventually be filled in with various default values.
            info ??= new();

            // Set the jsonRecognizer to the MD version based upon the contents of the read-in
            // value for it (which is just the jsonRecognizer's file name). That file name value gives a 
            // reasonable hint as to what jsonRecognizer is currently in use.

            // just to insert a reasonable value into this, just in case
            info.detector ??= RecognizerValues.MDVersionUnknown;

            if (info.detector_metadata == null)
            {
                // If its not set, this will fill it with reasonable default values,
                // e.g., its likely MD4 with the MD4 defaults, as later versions of MD
                // should fill this field in.
                info.detector_metadata = new();
            }
            else
            {
                // check for null fields or empty fields in this structure, setting them to defaults if needed
                if (string.IsNullOrWhiteSpace(info.detector_metadata.megadetector_version))
                {
                    info.detector_metadata.megadetector_version = RecognizerValues.MDVersionUnknown;
                }
                info.detector_metadata.typical_detection_threshold ??= RecognizerValues.DefaultTypicalDetectionThresholdIfUnknown;
                info.detector_metadata.conservative_detection_threshold ??= RecognizerValues.DefaultConservativeDetectionThresholdIfUnknown;
            }

            if (info.classifier_metadata == null)
            {
                info.classifier_metadata = new();
            }
            else
            {
                if (info.classifier_metadata.typical_classification_threshold == null)
                {
                    // If its not set, this will fill it with reasonable default values,
                    // e.g., its likely MD4 with the MD4 defaults, as later versions of MD
                    // should fill this field in.
                }
            }

        }
        #endregion

        #region Detections
        // Return true if there is at least one match between a jsonRecognizer folder and a DB folder
        // Return a list of folder paths missing in the DB but present in the jsonRecognizer file
        private bool CompareRecognizerAndDBFolders(Recognizer recognizer, List<string> foldersInDBListButNotInJSon, List<string> foldersInJsonButNotInDB, List<string> foldersInBoth)
        {
            if (recognizer.images.Count <= 0)
            {
                // No point continuing if there are no jsonRecognizer entries
                return false;
            }

            // Get all distinct folders in the database
            // This operation could b somewhat slow, but ...
            List<string> FoldersInDBList = [.. GetDistinctValuesInColumn(DBTables.FileData, DatabaseColumn.RelativePath).Select(i => i.ToString())];
            if (FoldersInDBList.Count == 0)
            {
                // No point continuing if there are no folders in the database (i.e., no images)
                return false;
            }

            // Get all distinct folders in the Recognizer 
            // We add a closing slash onto the imageFilePath to terminate any matches
            // e.g., A/B  would also match A/Buzz, which we don't want. But A/B/ won't match that.
            SortedSet<string> foldersInRecognizerList = [];
            foreach (image image in recognizer.images)
            {
                string folderpath = Path.GetDirectoryName(image.file);
                if (folderpath == null)
                {
                    // Null if its a root folder e.g. C:\\
                    TracePrint.NullException(nameof(folderpath));
                    return false;
                }
                if (!string.IsNullOrEmpty(folderpath))
                {
                    folderpath += "\\";
                }
                foldersInRecognizerList.Add(folderpath);
            }

            // Compare each folder in the DB against the folders in the jsonRecognizer );
            foreach (string originalFolderDB in FoldersInDBList)
            {
                // Add a closing slash to the folderDB for the same reasons described above
                string modifiedFolderDB = string.Empty;
                if (!string.IsNullOrEmpty(originalFolderDB))
                {
                    modifiedFolderDB = originalFolderDB + "\\";
                }

                if (foldersInRecognizerList.Contains(modifiedFolderDB))
                {
                    // this folder path is in both the jsonRecognizer file and the image set
                    foldersInBoth.Add(modifiedFolderDB);
                }
                else
                {
                    foldersInDBListButNotInJSon.Add(string.IsNullOrEmpty(originalFolderDB)
                        ? "<root folder>"       // An empty strng is the root folder, so make sure we add it
                        : originalFolderDB);    // This folder is in the image set but NOT in the jsonRecognizer
                }
            }
            List<string> tempList = [.. foldersInRecognizerList.Except(foldersInBoth)];
            foreach (string s in tempList)
            {
                foldersInJsonButNotInDB.Add(s);
            }
            // if there is at least one folder in both, it means that we have some recognition data that we can import.
            return foldersInBoth.Count > 0;
        }

        // Get the detections associated with the current file, if any
        // As part of this, create a DetectionTable in memory that mirrors the database table
        public DataRow[] GetDetectionsFromFileID(long fileID)
        {
            if (detectionDataTable == null)
            {
                // PERFORMANCE 0 or more detections can be associated with every image. THus we should expect the number of detections could easily be two or three times the 
                // number of images. With very large databases, retrieving the datatable of detections can be very slow (and can consume significant memory). 
                // While this operation is only done once per image set session, it is still expensive. I suppose I could get it from the database on the fly, but 
                // its important to show detection data (including bounding boxes) as rapidly as possible, such as when a user is quickly scrolling through images.
                // So I am not clear on how to optimize this (although I suspect a thread running in the background when Timelapse is loaded could perhaps do this)
                RefreshDetectionsDataTable();
            }
            // Retrieve the detection from the in-memory datatable.
            // Note that because IDs are in the database as a string, we convert it
            // PERFORMANCE: This takes a bit of time, not much... but could be improved. Not sure if there is an index automatically built on it. If not, do so.
            if (detectionDataTable == null)
            {
                // Shouldn't happen as the above should reset it
                TracePrint.NullException(nameof(detectionDataTable));
                return null;
            }
            return detectionDataTable.Select(DatabaseColumn.ID + Sql.Equal + fileID);
        }

        // Get the detections associated with the current file, if any
        // As part of the, create a DetectionTable in memory that mirrors the database table
        public async Task<DataRow[]> GetDetectionsFromFileIDAsync(long fileID)
        {
            if (detectionDataTable == null)
            {
                // PERFORMANCE 0 or more detections can be associated with every image. THus we should expect the number of detections could easily be two or three times the 
                // number of images. With very large databases, retrieving the datatable of detections can be very slow (and can consume significant memory). 
                // While this operation is only done once per image set session, it is still expensive. I suppose I could get it from the database on the fly, but 
                // its important to show detection data (including bounding boxes) as rapidly as possible, such as when a user is quickly scrolling through images.
                // So I am not clear on how to optimize this (although I suspect a thread running in the background when Timelapse is loaded could perhaps do this)
                await RefreshDetectionsDataTableAsync();
            }
            // Retrieve the detection from the in-memory datatable.
            // Note that because IDs are in the database as a string, we convert it
            // PERFORMANCE: This takes a bit of time, not much... but could be improved. Not sure if there is an index automatically built on it. If not, do so.
            if (detectionDataTable == null)
            {
                // Shouldn't happen as the above should reset it
                TracePrint.NullException(nameof(detectionDataTable));
                return null;
            }
            return await Task.Run(() => detectionDataTable.Select(DatabaseColumn.ID + Sql.Equal + fileID));
        }

        // Return the label that matches the detection category 
        public string GetDetectionLabelFromCategory(string category)
        {
            CreateDetectionCategoriesDictionaryIfNeeded();
            return detectionCategoriesDictionary.TryGetValue(category, out string value) ? value : string.Empty;

        }

        // Get the TypicalDetectionThreshold from the Detection Info table. 
        // If we cannot, return the default value.
        public float GetTypicalDetectionThreshold()
        {
            float? x = null;
            try
            {
                if (Database.TableExists(DBTables.Info) && Database.SchemaIsColumnInTable(DBTables.Info, InfoColumns.TypicalDetectionThreshold))
                {
                    x = Database.ScalarGetFloatValue(DBTables.Info, InfoColumns.TypicalDetectionThreshold);
                }
                return x ?? RecognizerValues.DefaultTypicalDetectionThresholdIfUnknown;
            }
            catch
            {
                return RecognizerValues.DefaultTypicalDetectionThresholdIfUnknown;
            }
        }

        // If we have a detection table but its emtpy, then delete all detection-related tables
        public void DropDetectionTablesIfEmpty()
        {
            if (Database.TableExists(Constant.DBTables.Detections) && false == Database.TableHasContent(Constant.DBTables.Detections))
            {
                // Empty detection tables — drop failures leave orphan empty tables, which is harmless
                void LogIfFailed(SqlOperationResult result, string tableName)
                {
                    if (!result.Success) AppLog.Warning($"DropDetectionTablesIfEmpty: failed to drop empty table {tableName} (harmless, leaves an orphan empty table). {result.ErrorMessage}");
                }
                LogIfFailed(Database.DropTable(Constant.DBTables.DetectionCategories), Constant.DBTables.DetectionCategories);
                LogIfFailed(Database.DropTable(Constant.DBTables.Detections), Constant.DBTables.Detections);
                LogIfFailed(Database.DropTable(Constant.DBTables.DetectionsVideo), Constant.DBTables.DetectionsVideo);
                LogIfFailed(Database.DropTable(Constant.DBTables.ClassificationCategories), Constant.DBTables.ClassificationCategories);
                LogIfFailed(Database.DropTable(Constant.DBTables.Classifications), Constant.DBTables.Classifications);
            }
            detectionExists = false;
        }

        // Unused but keep for now in case it becomes useful at some point
        // Get the GetTypicalClassificationThreshold from the Detection Info table. 
        // If we cannot, return the default value
        //public float GetTypicalClassificationThreshold()
        //{
        //    float? x = null;
        //    try
        //    {
        //        if (Database.TableExists(DBTables.Info) && Database.SchemaIsColumnInTable(DBTables.Info, InfoColumns.TypicalClassificationThreshold))
        //        {
        //            x = Database.ScalarGetFloatValue(DBTables.Info, InfoColumns.TypicalClassificationThreshold);
        //        }
        //        return x ?? RecognizerValues.DefaultTypicalClassificationThresholdIfUnknown;
        //    }
        //    catch
        //    {
        //        return RecognizerValues.DefaultTypicalClassificationThresholdIfUnknown;
        //    }
        //}

        // Get the ConservativeDetectionThreshold from the Detection Info table. 
        // If we cannot, return the default value
        public float GetConservativeDetectionThreshold()
        {
            float? x = null;
            try
            {
                if (Database.TableExists(DBTables.Info) && Database.SchemaIsColumnInTable(DBTables.Info, InfoColumns.ConservativeDetectionThreshold))
                {
                    x = Database.ScalarGetFloatValue(DBTables.Info, InfoColumns.ConservativeDetectionThreshold);
                }
                return x ?? RecognizerValues.DefaultConservativeDetectionThresholdIfUnknown;
            }
            catch
            {
                return RecognizerValues.DefaultConservativeDetectionThresholdIfUnknown;
            }
        }

        public void CreateDetectionCategoriesDictionaryIfNeeded()
        {
            // Null means we have never tried to create the dictionary. Try to do so.
            if (detectionCategoriesDictionary == null)
            {
                detectionCategoriesDictionary = [];
                try
                {
                    if (this.DoesTableExist(Constant.DBTables.DetectionCategories) == false)
                    {
                        return;
                    }

                    using DataTable dataTable = Database.GetDataTableFromSelect(Sql.SelectStarFrom + DBTables.DetectionCategories);
                    int dataTableRowCount = dataTable.Rows.Count;
                    for (int i = 0; i < dataTableRowCount; i++)
                    {
                        DataRow row = dataTable.Rows[i];
                        detectionCategoriesDictionary.Add((string)row[DetectionCategoriesColumns.Category], (string)row[DetectionCategoriesColumns.Label]);
                    }
                }
                catch
                {
                    // Should never really get here, but just in case.
                }
            }
        }

        // Unused but keep for now in case it becomes useful at some point
        // Create the detection category dictionary to mirror the detection table
        //public string GetDetectionCategoryFromLabel(string label)
        //{
        //    try
        //    {
        //        CreateDetectionCategoriesDictionaryIfNeeded();
        //        // A lookup dictionary should now exists, so just return the category value.
        //        string myKey = detectionCategoriesDictionary.FirstOrDefault(x => x.Value == label).Key;
        //        return myKey ?? string.Empty;
        //    }
        //    catch
        //    {
        //        // Should never really get here, but just in case.
        //        return string.Empty;
        //    }
        //}

        // Unused but keep for now in case it becomes useful at some point
        //public List<string> GetDetectionLabels()
        //{
        //    List<string> labels = new List<string>();
        //    CreateDetectionCategoriesDictionaryIfNeeded();
        //    foreach (KeyValuePair<string, string> entry in detectionCategoriesDictionary)
        //    {
        //        labels.Add(entry.Value);
        //    }
        //    return labels;
        //}

        // Create the classification category dictionary to mirror the detection table
        public void CreateClassificationCategoriesDictionaryIfNeeded()
        {
            // Null means we have never tried to create the dictionary. Try to do so.
            if (classificationCategoriesDictionary == null)
            {
                classificationCategoriesDictionary = [];
                try
                {
                    if (this.DoesTableExist(Constant.DBTables.ClassificationCategories) == false)
                    {
                        return;
                    }

                    using DataTable dataTable = Database.GetDataTableFromSelect(Sql.SelectStarFrom + DBTables.ClassificationCategories);
                    int dataTableRowCount = dataTable.Rows.Count;
                    for (int i = 0; i < dataTableRowCount; i++)
                    {
                        DataRow row = dataTable.Rows[i];
                        classificationCategoriesDictionary.Add((string)row[ClassificationCategoriesColumns.Category], (string)row[ClassificationCategoriesColumns.Label]);
                    }
                }
                catch
                {
                    // Should never really get here, but just in case.
                }
            }
            // Also try to create the corresponding classification descriptions dictionary
            CreateClassificationDescriptionsDictionaryIfNeeded();
        }

        // Create the classification category dictionary to mirror the detection table
        public void CreateClassificationDescriptionsDictionaryIfNeeded()
        {
            // Null means we have never tried to create the dictionary. Try to do so.
            if (classificationDescriptionsDictionary == null)
            {
                classificationDescriptionsDictionary = [];
                try
                {
                    if (this.DoesTableExist(Constant.DBTables.ClassificationCategories) == false)
                    {
                        return;
                    }

                    using DataTable dataTable = Database.GetDataTableFromSelect(Sql.SelectStarFrom + DBTables.ClassificationCategories);
                    int dataTableRowCount = dataTable.Rows.Count;
                    for (int i = 0; i < dataTableRowCount; i++)
                    {
                        DataRow row = dataTable.Rows[i];
                        string description = (string)row[ClassificationCategoriesColumns.Description];
                        if (string.IsNullOrEmpty(description))
                        {
                            continue;
                        }
                        classificationDescriptionsDictionary.Add((string)row[ClassificationCategoriesColumns.Category], (string)row[ClassificationCategoriesColumns.Description]);
                    }
                }
                catch
                {
                    // Should never really get here, but just in case.
                }
            }
        }

        // Unused but keep for now in case it becomes useful at some point
        //public List<string> GetClassificationLabels()
        //{
        //    List<string> labels = new List<string>();
        //    CreateClassificationCategoriesDictionaryIfNeeded();
        //    foreach (KeyValuePair<string, string> entry in classificationCategoriesDictionary)
        //    {
        //        labels.Add(entry.Value);
        //    }
        //    labels = labels.OrderBy(q => q).ToList();
        //    return labels;
        //}

        // return the label that matches the detection category 
        public string GetClassificationLabelFromCategory(string category)
        {
            try
            {
                CreateClassificationCategoriesDictionaryIfNeeded();
                // A lookup dictionary should now exists, so just return the category value.
                return classificationCategoriesDictionary.TryGetValue(category, out string value) ? value : string.Empty;
            }
            catch
            {
                // Should never really get here, but just in case.
                return string.Empty;
            }
        }

        // Unused but keep for now in case it becomes useful at some point
        //public string GetClassificationCategoryFromLabel(string label)
        //{
        //    try
        //    {
        //        CreateClassificationCategoriesDictionaryIfNeeded();
        //        // At this point, a lookup dictionary already exists, so just return the category number.
        //        string myKey = classificationCategoriesDictionary.FirstOrDefault(x => x.Value == label).Key;
        //        return myKey ?? string.Empty;
        //    }
        //    catch
        //    {
        //        // Should never really get here, but just in case.
        //        return string.Empty;
        //    }
        //}

        // See if detections exist in this instance. We test once, and then save the state (unless forceQuery is true)
        private bool? detectionExists;
        /// <summary>
        /// Return if a non-empty detections table exists. If forceQuery is true, then we always do this via an SQL query vs. refering to previous checks
        /// </summary>
        /// <returns></returns>
        public bool DetectionsExists()
        {
            return DetectionsExists(false);
        }
        public bool DetectionsExists(bool forceQuery)
        {
            if (forceQuery || detectionExists == null)
            {
                detectionExists = Database.TableExistsAndNotEmpty(DBTables.Detections);
            }
            return detectionExists == true;
        }

        /// <summary>
        /// Return if the recognition data includes classification categories (i.e., a non-empty classification categories table exists)
        /// </summary>
        public bool ClassificationCategoriesExist()
        {
            return DetectionsExists() && Database.TableExistsAndNotEmpty(DBTables.ClassificationCategories);
        }
        #endregion

        #region BoundingBox Thresholds

        public bool TrySetBoundingBoxDisplayThreshold(float threshold)
        {
            if (false == Database.SchemaIsColumnInTable(DBTables.ImageSet, DatabaseColumn.BoundingBoxDisplayThreshold))
            {
                return false;
            }
            SqlOperationResult thresholdResult = Database.Update(DBTables.ImageSet, new ColumnTuple(DatabaseColumn.BoundingBoxDisplayThreshold, threshold));
            while (!thresholdResult.Success)
            {
                bool? retryChoice = Dialogs.TimelapseOperationRetryDialog(GlobalReferences.MainWindow, "save the bounding box display threshold", thresholdResult, this.FilePath);
                if (retryChoice != true)
                {
                    if (retryChoice == false)
                    {
                        Application.Current.Shutdown();
                    }
                    return false;
                }
                thresholdResult = Database.Update(DBTables.ImageSet, new ColumnTuple(DatabaseColumn.BoundingBoxDisplayThreshold, threshold));
            }
            return true;
        }

        public bool TryGetBoundingBoxDisplayThreshold(out float threshold)
        {
            threshold = RecognizerValues.Undefined;
            if (false == Database.SchemaIsColumnInTable(DBTables.ImageSet, DatabaseColumn.BoundingBoxDisplayThreshold))
            {
                return false;
            }

            float? fthreshold = Database.ScalarGetFloatValue(DBTables.ImageSet, DatabaseColumn.BoundingBoxDisplayThreshold);
            if (fthreshold == null)
            {
                // Shouldn't happen
                TracePrint.NullException(nameof(fthreshold));
                return false;
            }
            threshold = (float)fthreshold;
            return true;
        }
        #endregion

        #region Quickpaste retrieval
        public static string TryGetQuickPasteJSONFromDatabase(string filePath)
        {
            // Open the database if it exists
            SQLiteWrapper sqliteWrapper = new(filePath);
            if (sqliteWrapper.SchemaIsColumnInTable(DBTables.ImageSet, DatabaseColumn.QuickPasteTerms) == false)
            {
                // The column isn't in the table, so give up
                return string.Empty;
            }

            List<object> listOfObjects = sqliteWrapper.GetDistinctValuesInColumn(DBTables.ImageSet, DatabaseColumn.QuickPasteTerms);
            if (listOfObjects.Count == 1)
            {
                return (string)listOfObjects[0];
            }
            return string.Empty;
        }
        #endregion

        #region CustomSelection: Restoring from JSon
        // Restore the custom selection from the two Json entries stored in the image set table
        public FileSelectionEnum GetCustomSelectionFromJSON()
        {
            FileSelectionEnum selection = GetCustomSelectionFromSearchTermsJSON();
            CustomSelection.FolderMetadata = GetFolderMetadataSelectionFromJSON();
            return CustomSelection.FolderMetadata.IsInUse() ? FileSelectionEnum.Custom : selection;
        }

        // The folder metadata terms for the current folder template, with no terms in use
        public FolderMetadataSelection CreateFolderMetadataSelection()
        {
            FolderMetadataSelection selection = new();
            if (MetadataInfo == null || MetadataControlsByLevel == null)
            {
                return selection;
            }
            foreach (MetadataInfoRow info in MetadataInfo.OrderBy(row => row.Level))
            {
                // A level without any controls has nothing to search
                if (false == MetadataControlsByLevel.TryGetValue(info.Level, out DataTableBackedList<MetadataControlRow> controls) || controls.RowCount == 0)
                {
                    continue;
                }

                // The top level's values apply to all files, so searching on them would have no effect
                if (info.Level == 1)
                {
                    selection.TopLevelName = MetadataUI.CreateTemporaryAliasIfNeeded(info.Level, info.Alias);
                }
                else
                {
                    selection.AddLevel(info.Level, info.Alias, controls, Database.TableExistsAndNotEmpty(MetadataComposeTableNameFromLevel(info.Level)));
                }
            }
            return selection;
        }

        // Metadata can be created for a folder at any time, so this has to be checked again before showing the terms
        public void FolderMetadataSelectionUpdateLevelsWithMetadata(FolderMetadataSelection selection)
        {
            foreach (FolderLevelSearchTerms level in selection.Levels)
            {
                level.HasMetadata = Database.TableExistsAndNotEmpty(MetadataComposeTableNameFromLevel(level.Level));
            }
            selection.ClearUsesWithoutMetadata();
        }

        // A problem with the saved folder metadata terms should only affect those terms, not the rest of the selection
        private FolderMetadataSelection GetFolderMetadataSelectionFromJSON()
        {
            FolderMetadataSelection selection = CreateFolderMetadataSelection();
            try
            {
                if (false == string.IsNullOrWhiteSpace(ImageSet.FolderSearchTermsAsJSON))
                {
                    selection.KeepSettingsFrom(JsonConvert.DeserializeObject<FolderMetadataSelection>(ImageSet.FolderSearchTermsAsJSON));
                }
            }
            catch (JsonException ex)
            {
                AppLog.Error("CustomSelectionRestore: Failed to deserialize folder metadata terms; they were not restored.", ex);
            }
            return selection;
        }

        private FileSelectionEnum GetCustomSelectionFromSearchTermsJSON()
        {
            this.ResetAfterPossibleRelativePathChanges();
            // We put this in a try/catch. If anything fails, we just revert to the default custom selection (All)
            try
            {
                // Get the stored custom selection, and determine custom selection state (all, relativepath or custom).
                // If there is a problem in the customSelectionFromJson (eg if its null or has no search terms), it will return ALL
                CustomSelection customSelectionFromJson = JsonConvert.DeserializeObject<CustomSelection>(ImageSet.SearchTermsAsJSON);

                // Various checks (including null and several settings that could be confusing to the user)
                if (customSelectionFromJson == null ||
                    customSelectionFromJson.SearchTerms == null ||
                    customSelectionFromJson.SearchTerms.Count == 0)
                //|||| customSelectionFromJson.RandomSample != 0 ||
                //customSelectionFromJson.ShowMissingDetections ||
                //customSelectionFromJson.EpisodeShowAllIfAnyMatch)
                {
                    // Didn't pass the test. Use the default
                    CustomSelection = new(Controls);
                    return FileSelectionEnum.All;
                }

                // Reset both RandomSample and ShowMissingDetections so they are not enabled.
                customSelectionFromJson.RandomSample = 0;
                customSelectionFromJson.ShowMissingDetections = false;

                // At this point, customSelectionFromJson should have a valid value
                List<SearchTerm> stlFromJson = customSelectionFromJson.SearchTerms;

                // Remove the marker that makes older versions select all files (see CustomSelection.ToJsonForSaving).
                // A term saved with an equivalent operator that older versions know gets its real operator back (see SearchTerm.UseOperatorOlderVersionsKnow)
                stlFromJson.RemoveAll(stFromJson => stFromJson.DataLabel == CustomSelection.OlderVersionsSelectAllMarker);
                foreach (SearchTerm stFromJson in stlFromJson)
                {
                    stFromJson.RestoreSavedOperator();
                }

                // Check various recognition settings.
                // If the JSON says recognition is enabled and being used, check if the recognition data is actually there for us
                if (customSelectionFromJson.RecognitionSelections is { AllDetections: true })
                {
                    // Just ensures that the All detection category number is correctly set if we are trying to use All detections
                    // This arises as sometimes the detection category number isn't saved properly in the DB on close, but I couldn't figure out where that was. So a bit of a hack fix.
                    customSelectionFromJson.RecognitionSelections.DetectionCategoryNumber = Constant.RecognizerValues.AllDetectionCategoryNumber;
                }
                int detectionCategoryAsInt = Int32.MaxValue;
                bool parseResultDetectionCategory = null != customSelectionFromJson.RecognitionSelections?.DetectionCategoryNumber && Int32.TryParse(customSelectionFromJson.RecognitionSelections.DetectionCategoryNumber, out detectionCategoryAsInt);

                //bool parseResultClassificationCategory = null != customSelectionFromJson.RecognitionSelections?.ClassificationCategoryNumber && Int32.TryParse(customSelectionFromJson.RecognitionSelections.ClassificationCategoryNumber, out classificationCategoryAsInt);
                if (null == customSelectionFromJson.RecognitionSelections?.UseRecognition ||
                      (customSelectionFromJson.RecognitionSelections.UseRecognition &&
                       false == DetectionsExists()) ||
                        parseResultDetectionCategory == false ||
                        detectionCategoryAsInt >= detectionCategoriesDictionary?.Count
                        )
                {
                    // Didn't pass the test. Use the default
                    CustomSelection = new(Controls);
                    return FileSelectionEnum.All;
                }

                // Check that all data labels match. 
                // If they don't, return the default custom selection
                List<string> dataLabelsFromJson = [];
                List<string> dataLabelsFromControls = [];
                foreach (SearchTerm stFromJson in stlFromJson)
                {
                    if (false == dataLabelsFromJson.Contains(stFromJson.DataLabel))
                    {
                        dataLabelsFromJson.Add(stFromJson.DataLabel);
                    }
                }
                foreach (ControlRow control in Controls)
                {
                    dataLabelsFromControls.Add(control.DataLabel);
                }
                List<string> firstNotSecond = [.. dataLabelsFromJson.Except(dataLabelsFromControls)];
                List<string> secondNotFirst = [.. dataLabelsFromControls.Except(dataLabelsFromJson)];
                if (firstNotSecond.Count != 0 || secondNotFirst.Count != 0)
                {
                    // Didn't pass the test as that data label is not present. Use the default
                    CustomSelection = new(Controls);
                    return FileSelectionEnum.All;
                }

                // Now check various database values to make sure they are permitted.
                // On the way, see if we are only using the relative path
                bool relativePathIsUsed = false;
                bool deleteFlagIsUsed = false;
                int numberSearchTermsUsed = 0;
                foreach (SearchTerm stFromJson in stlFromJson)
                {
                    // Track whether we are only using the relative path search term
                    if (stFromJson.UseForSearching)
                    {
                        numberSearchTermsUsed++;
                        if (stFromJson.DataLabel == DatabaseColumn.DeleteFlag)
                        {
                            deleteFlagIsUsed = true;
                        }
                        else if (stFromJson.DataLabel == DatabaseColumn.RelativePath)
                        {
                            relativePathIsUsed = true;
                        }
                    }

                    // Fixed choice lists must match, and the value must be in the list 
                    if (stFromJson.ControlType == Control.FixedChoice ||
                        stFromJson.ControlType == Control.MultiChoice)
                    {
                        ControlRow row = GetControlFromControls(stFromJson.DataLabel);
                        Choices choices = Choices.ChoicesFromJson(row.List);

                        if (stFromJson.List.Count != 0 && choices.IncludeEmptyChoice)
                        {
                            // Add an empty item.
                            // Note that if the Json list is empty, then that's the same as allowing an empty string
                            choices.ChoiceList.Add(string.Empty);
                        }

                        // Only the non-empty items are compared: the saved list always starts with an empty item (see the CustomSelection constructor),
                        // which the template's list only has if it includes an empty choice. Otherwise a selection on a field without one was never restored.
                        firstNotSecond = [.. stFromJson.List.Where(item => item != string.Empty).Except(choices.ChoiceList)];
                        secondNotFirst = [.. choices.ChoiceList.Where(item => item != string.Empty).Except(stFromJson.List)];
                        // We check:
                        // - for different lists
                        // - for an empty databaseValue when we shouldn't include an empty choice
                        // - for a non empty databaseValue that isn't in the list
                        // except for a value listing several items (a non-empty MultiChoice value, or a Fixed Choice 'is any of' value):
                        // each item must be in the list, or be the (empty) item
                        bool isListOfItems = (stFromJson.ControlType == Control.FixedChoice && stFromJson.Operator == SearchTermOperator.IsAnyOf) ||
                                             (stFromJson.ControlType == Control.MultiChoice && false == string.IsNullOrEmpty(stFromJson.DatabaseValue));
                        bool isValueValid = isListOfItems
                            ? CustomSelection.SplitIntoChoiceItems(stFromJson.DatabaseValue, choices.ChoiceList)
                                .All(item => item == SearchTermOperator.EmptyChoiceItem || choices.ChoiceList.Contains(item))
                            : false == ((stFromJson.DatabaseValue == string.Empty && false == choices.IncludeEmptyChoice) ||
                                        (stFromJson.DatabaseValue != string.Empty && false == choices.ChoiceList.Contains(stFromJson.DatabaseValue)));
                        if (firstNotSecond.Count != 0 || secondNotFirst.Count != 0 || false == isValueValid)
                        {
                            // Didn't pass the test as some list items or its defaults don't match whats in the template.  Use the default
                            CustomSelection = new(Controls);
                            return FileSelectionEnum.All;
                        }

                        // The check above (Except) only compares set membership, not order, so a
                        // user who merely reordered - rather than added or removed - choices in the
                        // template would otherwise keep showing this search term's stale, pre-reorder
                        // list here. Refresh it to match the current template's order, built the same
                        // way CustomSelection's own constructor does (fresh choices, then an empty
                        // item prepended if non-empty) - not by reusing "choices" above, which has an
                        // empty item appended at the end instead, conditionally on IncludeEmptyChoice,
                        // just for the Except comparisons.
                        List<string> currentOrderList = [.. Choices.ChoicesFromJson(row.List).ChoiceList];
                        if (currentOrderList.Count > 0)
                        {
                            currentOrderList.Insert(0, string.Empty);
                        }
                        stFromJson.List = currentOrderList;
                    }
                }

                // We have a valid custom selection from the Json, so let's use it.
                CustomSelection = customSelectionFromJson;

                // Set the FileSelectionEnum state
                if (CustomSelection.RecognitionSelections.UseRecognition)
                {
                    // Recognition is always custom
                    return FileSelectionEnum.Custom;
                }

                if (numberSearchTermsUsed > 1 && CustomSelection.TermCombiningOperator != CustomSelectionOperatorEnum.And)
                {
                    // the operator only matters if more than  one term being used
                    return FileSelectionEnum.Custom;
                }

                if (relativePathIsUsed && numberSearchTermsUsed == 1)
                {
                    // As only the relative path is set, we must be using folders
                    return FileSelectionEnum.Folders;
                }

                if (deleteFlagIsUsed && numberSearchTermsUsed == 1)
                {
                    // As only the DeleteFlag is set, we must be using MarkedForDeletion
                    return FileSelectionEnum.MarkedForDeletion;
                }

                if (numberSearchTermsUsed > 0)
                {
                    // Ok, we are at custom.
                    return FileSelectionEnum.Custom;
                }
                // If we get here, then we are All
                return FileSelectionEnum.All;
            }

            catch (Exception ex)
            {
                // Something blew up. Use the default
                AppLog.Error("CustomSelectionRestore: Failed to deserialize custom selection; reverted to All.", ex);
                CustomSelection = new(Controls);
                return FileSelectionEnum.All;
            }
        }
        #endregion

        #region Reset after a selection

        private void ResetAfterPossibleRelativePathChanges()
        {
            this.GetRelativePathsInCurrentSelection = null;
        }
        #endregion

        #region Update Old-style Classification table
        // Timelapse version 2.3.2.9 changed how recognition tables were managed. 
        // Prior versions includef a separate detection and classification table.
        // The new version merges the classification data into the detection table
        // As this breaks backwards compatability, pre2.3.3.0 versions will not be able to open these databases.
        public void UpdateOldStyleRecognitionTablesIfNeeded()
        {
            // First, update the Detection table to include the new columns
            if (this.Database.TableExists(DBTables.Detections))
            {
                // Add the two column to the detection table if they don't exist
                if (false == this.Database.SchemaIsColumnInTable(DBTables.Detections, DetectionColumns.Classification))
                {
                    SqlOperationResult addClassResult = this.Database.SchemaAddColumnToEndOfTable(DBTables.Detections, new(DetectionColumns.Classification, Sql.Text));
                    if (!addClassResult.Success)
                    {
                        Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow,
                            true, "SchemaAddColumnToEndOfTable failed in UpdateOldStyleRecognitionTablesIfNeeded (Classification)", this.FilePath, addClassResult);
                        return;
                    }
                }
                if (false == this.Database.SchemaIsColumnInTable(DBTables.Detections, Constant.DetectionColumns.ClassificationConf))
                {
                    SqlOperationResult addClassConfResult = this.Database.SchemaAddColumnToEndOfTable(DBTables.Detections, new(DetectionColumns.ClassificationConf, Sql.Real));
                    if (!addClassConfResult.Success)
                    {
                        Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow,
                            true, "SchemaAddColumnToEndOfTable failed in UpdateOldStyleRecognitionTablesIfNeeded (ClassificationConf)", this.FilePath, addClassConfResult);
                        return;
                    }
                }

                if (false == this.Database.SchemaIsColumnInTable(DBTables.ClassificationCategories, Constant.ClassificationCategoriesColumns.Description))
                {
                    SqlOperationResult addCatDescResult = this.Database.SchemaAddColumnToEndOfTable(DBTables.ClassificationCategories, new(ClassificationCategoriesColumns.Description, Sql.Text, string.Empty));
                    if (!addCatDescResult.Success)
                    {
                        Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow,
                            true, "SchemaAddColumnToEndOfTable failed in UpdateOldStyleRecognitionTablesIfNeeded (ClassificationCategories)", this.FilePath, addCatDescResult);
                        return;
                    }
                }
            }

            // Now check to see if there are any classifications to update table
            if (this.Database.TableExists(DBTables.Classifications) == false)
            {
                // No need to do anything if the table doesn't exist
                return;
            }

            if (false == this.Database.TableHasContent(DBTables.Classifications))
            {
                // Just delete the classifications table as it has no content, which means there is nothing to update
                // Drop failure leaves an empty orphan table, which is harmless
                SqlOperationResult dropEmptyClassificationsResult = this.Database.DropTable(DBTables.Classifications);
                if (!dropEmptyClassificationsResult.Success) AppLog.Warning($"UpdateOldStyleRecognitionTablesIfNeeded: failed to drop empty Classifications table (harmless, leaves an orphan empty table). {dropEmptyClassificationsResult.ErrorMessage}");
                return;
            }

            // The classification table has content.We need to update the detection table columns
            // To do this, for each detection we get its maximum classification confidence (if any) and update the detection table with those values
            string query = $"{Sql.Select} {Constant.ClassificationColumns.ClassificationID}, {Constant.ClassificationColumns.Category}, " +
                           $"{Sql.Max}({Constant.ClassificationColumns.Conf}), {Constant.DetectionColumns.DetectionID} " +
                           $"{Sql.From} {DBTables.Classifications} {Sql.GroupBy}({Constant.DetectionColumns.DetectionID})";
            DataTable dataTable = this.Database.GetDataTableFromSelect(query);

            // Now update each detection as needed
            int dataTableRowCount = dataTable.Rows.Count;
            List<ColumnTuplesWithWhere> columnsTuplesWithWhereList = [];    // holds columns which have changed for the current control
            string newConfColumnName = $"MAX ({ClassificationColumns.Conf})";
            for (int i = 0; i < dataTableRowCount; i++)
            {
                DataRow row = dataTable.Rows[i];
                if (row[ClassificationColumns.Category] == DBNull.Value) continue;
                if (row[newConfColumnName] == DBNull.Value) continue;
                string category = (string)row[ClassificationColumns.Category];
                float conf = (float)(double)row[newConfColumnName];
                long detectionID = (long)row[Constant.DetectionColumns.DetectionID];
                List<ColumnTuple> columnTupleList =
                [
                    new(DetectionColumns.Classification, category),
                    new(DetectionColumns.ClassificationConf, conf)
                ];

                ColumnTuplesWithWhere columnTupleWithWhere = new(columnTupleList, new ColumnTuple(Constant.DetectionColumns.DetectionID, detectionID));
                columnsTuplesWithWhereList.Add(columnTupleWithWhere);
            }
            SqlOperationResult updateRecogResult = Database.Update(DBTables.Detections, columnsTuplesWithWhereList);
            if (!updateRecogResult.Success)
            {
                Dialogs.TimelapseNeedsToShutDownAsSQLErrorDialog(GlobalReferences.MainWindow, true, "The problem occurred in UpdateOldStyleRecognitionTablesIfNeeded", this.FilePath, updateRecogResult);
                return;
            }

            // Versions prior to 2.3.3.0 will not be able to access the classification data as it is being dropped.
            //  as it crashes if the custom select tries to use classifications.
            // This is why we don't allow versions at or after 2.3.3.0 to open earlier databases.
            // Drop/Vacuum failures here are survivable: Classifications is now redundant, and Vacuum is space-reclaim only
            SqlOperationResult dropClassificationsResult = this.Database.DropTable(DBTables.Classifications);
            if (!dropClassificationsResult.Success) AppLog.Warning($"UpdateOldStyleRecognitionTablesIfNeeded: failed to drop redundant Classifications table (harmless, leaves an orphan table). {dropClassificationsResult.ErrorMessage}");
            SqlOperationResult vacuumResult = this.Database.Vacuum();
            if (!vacuumResult.Success) AppLog.Warning($"UpdateOldStyleRecognitionTablesIfNeeded: Vacuum failed after recognition migration (harmless, database just retains its pre-vacuum size). {vacuumResult.ErrorMessage}");
        }
        #endregion

        #region Disposing
        protected override void Dispose(bool disposing)
        {
            if (disposed)
            {
                return;
            }

            if (disposing)
            {
                FileTable?.Dispose();
                Markers?.Dispose();
                detectionDataTable?.Dispose();
            }

            base.Dispose(disposing);
            disposed = true;
        }

        public void DisposeAsNeeded()
        {
            try
            {
                // Release the file table
                FileTable?.DisposeAsNeeded(onFileDataTableRowChanged);
                FileTable = null;
                Markers?.DisposeAsNeeded(null);
                Markers = null;
                Controls?.DisposeAsNeeded(null);

                // Release various data tables
                detectionDataTable?.Clear();
                detectionDataTable = null;

                // Release the bound grid
                if (boundGrid != null)
                {
                    boundGrid.DataContext = null;
                    boundGrid.ItemsSource = null;
                    boundGrid = null;
                }

                // Release various dictionaries
                classificationCategoriesDictionary = null;
                detectionCategoriesDictionary = null;
            }
            catch
            {
                Debug.Print("Failed in FileDatabase:DisposeAsNeeded");
            }
        }
        #endregion

    }
}
