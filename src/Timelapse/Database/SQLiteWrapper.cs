using JetBrains.Annotations;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.SQLite;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Timelapse.Controls;
using Timelapse.DataStructures;
using Timelapse.DebuggingSupport;
using Timelapse.Enums;
using Timelapse.Util;
using File = System.IO.File;

namespace Timelapse.Database
{
    // A C# wrapper to interface with SQLite
    // It is NOT a completely generalized wrapper to all SQLite commands, as there is much in SQLite that Timelapse does not use (although these can be added as needed).
    // Importantly, the wrapper is agnostic to the particular schema used by Timelapse i.e., it is a reusable SQL interface.
    // Typically, the FileDatabase acts as an intermediary between Timelapse and this wrapper, where FileDatabase creates the Timelapse-specific queries
    // and invokes them using this SQLite wrapper

    // Note. Some methods set an error state, others return an error, which can be examined from a calling method far up the stack.
    // The issue is doing it in the right place, as dialogs and other actions lower down the stack may be triggered.
    // Thus we need to do it quite selectively.
    // This is an example of how we can check it far up the stack
    // if (SqlErrorState.HasError)
    //{
    //    SqlOperationResult.GenerateExceptionDialog(SqlErrorState.SqlOperationResult, "MenuItemLoadImages_ClickAsync");
    //    SqlErrorState.Reset();
    //}
    // This is an example of how we can check it from a returned value
    //SqlOperationResult result = Database.Update(DBTables.FileData, Constant.DatabaseColumn.ID, listOfIDs, dataLabel, value);
    //if (!result.Success)
    //{
    //    SqlOperationResult.GenerateExceptionDialog(result, methodName);
    //}
public class SQLiteWrapper
    {
        // A connection string identifying the  database file. Takes the form:
        // "Data Source=filepath" 
        public string ConnectionString { get; }
        public string FilePath { get; }

        /// <summary>
        /// Optional callback invoked when a read method catches an exception.
        /// Parameters: context (method name), failing SQL statement (may be null).
        /// Subscribers can record the failure for later reporting (e.g. via <see cref="Database.SqlErrorState"/>).
        /// Subscribers can record the failure for later reporting (e.g. via <see cref="Database.SqlErrorState"/>).
        /// </summary>
        public static Action<string, SqlOperationResult> OnReadError { get; set; }

        /// <summary>
        /// Optional callback invoked once, the first time a retry loop below catches a transient
        /// error and is about to back off before trying again. Lets a caller show a transient
        /// "retrying..." notice so a multi-second automatic-retry pause doesn't look like a hang -
        /// without this class taking any dependency on UI/notification types.
        /// Parameters: a message describing what's being retried; and whether the notice should be
        /// anchored to the cursor (appropriate when the retry was triggered by something the user
        /// just directly interacted with) or shown in a general/centered position (appropriate for
        /// retries not tied to a specific on-screen action, e.g. database-open-time checks).
        /// The notice has no auto-close timer of its own - the actual retry duration varies with
        /// how slow each failing attempt is (not just the sleep between attempts), so guessing a
        /// timeout risked the notice vanishing while retries were still silently in progress.
        /// <see cref="OnRetryEnd"/> is the sole, authoritative signal to dismiss it.
        /// </summary>
        public static Action<string, bool> OnRetryBegin { get; set; }

        /// <summary>
        /// Optional callback invoked at every exit point (success or final failure) of a retry
        /// loop below, so a caller can dismiss whatever <see cref="OnRetryBegin"/> showed. Safe to
        /// invoke unconditionally - implementations should no-op if nothing is currently shown.
        /// </summary>
        public static Action OnRetryEnd { get; set; }

        /// <summary>
        /// Optional hook that performs the backoff delay between retry attempts, in place of a
        /// bare Thread.Sleep(delayMs). When a retry loop below runs synchronously on the UI thread
        /// (e.g. a plain field edit), an opaque Thread.Sleep blocks that thread completely - so a
        /// notice shown by <see cref="OnRetryBegin"/> can render once but then can't update again
        /// (e.g. a cursor-tracking timer can't tick) until the whole retry sequence concludes. A
        /// UI-layer implementation can instead pump its dispatcher in short bursts for the
        /// duration, keeping the notice responsive; it must still block the calling thread for
        /// approximately delayMs before returning. Falls back to a plain Thread.Sleep if not set,
        /// or if the caller is on a background thread not managed by the hook.
        /// </summary>
        public static Action<int> OnRetryDelay { get; set; }

        // Waits delayMs between retry attempts, routing through OnRetryDelay (if set) so a
        // UI-layer subscriber can keep a "retrying..." notice alive throughout the wait, rather
        // than an opaque Thread.Sleep that freezes it until the whole retry sequence concludes.
        private static void RetryDelay(int delayMs)
        {
            if (OnRetryDelay != null)
            {
                OnRetryDelay(delayMs);
            }
            else
            {
                Thread.Sleep(delayMs);
            }
        }

        // Ensures only the first SQL read error across all concurrent threads raises the dialog.
        private static int _errorFired;

        /// <summary>
        /// Resets the read-error-fired guard and <see cref="SqlErrorState"/> so that new read
        /// errors can be reported after a previous error has been acknowledged and handled.
        /// Always call this instead of <see cref="SqlErrorState.Reset"/> alone — the two fields
        /// must be reset together or a future read error may fire <see cref="OnReadError"/> while
        /// <see cref="SqlErrorState"/> still holds stale data from a prior error.
        /// </summary>
        public static void ResetAllReadErrorState()
        {
            Interlocked.Exchange(ref _errorFired, 0);
            SqlErrorState.Reset();
        }

        #region Constructor
        /// <summary>
        /// Constructor: Create a database file if it does not exist, and then create a connection string to that file
        /// If the database file does not exist,iIt will be created
        /// </summary>
        /// <param name="inputFile">the file containing the database</param>
        public SQLiteWrapper(string inputFile)
        {
            if (!File.Exists(inputFile))
            {
                SQLiteConnection.CreateFile(inputFile);
            }
            SQLiteConnectionStringBuilder connectionStringBuilder = new()
            {
                DataSource = inputFile,
                DateTimeKind = DateTimeKind.Utc,
                ForeignKeys = true // Enable foreign keys
            };
            ConnectionString = connectionStringBuilder.ConnectionString;
            FilePath = inputFile;
        }
        #endregion

        #region Atomic scope
        // An atomic scope makes a whole sequence of database operations all-or-nothing, e.g., updating a .ddb to match
        // a changed template. While the scope's work runs, every method of this wrapper (or of any other wrapper on the
        // same file) called from that work, including from tasks it starts, shares one connection and one transaction.
        // Later reads thus see earlier writes, and existing methods need no changes to take part.
        // If anything fails, the whole transaction is rolled back and the file is left exactly as it was.
        // The scope belongs to the async flow that started it (AsyncLocal), so unrelated code running at the same time
        // keeps using its own connections: its reads still work, but its writes wait on (and may fail on) the scope's lock.
        private static readonly AsyncLocal<AtomicScope> currentAtomicScope = new();

        private sealed class AtomicScope(string connectionString, SQLiteConnection connection)
        {
            public string ConnectionString { get; } = connectionString;
            public SQLiteConnection Connection { get; } = connection;

            // The first failure in the scope. Once set, no further operations are allowed and the scope rolls back.
            public SqlOperationResult Failure { get; set; }

            // False once the scope has ended. A task or timer started by the work can outlive the scope while still
            // carrying it in its AsyncLocal, so the scope must also be checked for this, not just for null.
            public bool IsActive { get; set; } = true;
        }

        // The current flow's atomic scope, or null if there is none or it has ended
        private static AtomicScope ActiveAtomicScope => currentAtomicScope.Value is { IsActive: true } scope ? scope : null;

        // True if the calling code is running inside an atomic scope (on any database)
        public static bool IsInAtomicScope => ActiveAtomicScope != null;

        // Inside an atomic scope, record the failure so the whole scope rolls back, even if the caller ignores the result.
        // Returns the result unchanged, so it can wrap a return statement.
        public static SqlOperationResult RecordFailureInAtomicScope(SqlOperationResult result)
        {
            AtomicScope scope = ActiveAtomicScope;
            if (scope != null && result is { Success: false })
            {
                scope.Failure ??= result;
            }
            return result;
        }

        /// <summary>
        /// Run work so that all its changes to this database are committed together, or not at all.
        /// The work returns a failure result (or throws) to abandon the changes; any failed database operation
        /// inside it also abandons them, even if the work ignores that operation's result.
        /// Foreign keys are off for the whole scope, as the work may drop and rebuild tables that others reference.
        /// Scopes cannot be nested, and the work must not VACUUM or change journal_mode (neither works inside a transaction).
        /// </summary>
        /// <returns>Ok if the changes were committed; otherwise the first failure, where nothing was changed.</returns>
        public async Task<SqlOperationResult> RunAtomicallyAsync(Func<Task<SqlOperationResult>> work)
        {
            ThrowIf.IsNullArgument(work, nameof(work));
            if (ActiveAtomicScope != null)
            {
                throw new InvalidOperationException("Atomic scopes cannot be nested.");
            }

            SQLiteConnection connection = GetNewSqliteConnection(ConnectionString);
            SQLiteTransaction transaction = null;
            try
            {
                SqlOperationResult openFailure = OpenConnectionWithRetry(connection, "RunAtomicallyAsync");
                if (openFailure != null)
                {
                    return openFailure;
                }

                // PRAGMA foreign_keys is ignored inside a transaction, so it must be set before BEGIN.
                // The default (serializable) transaction is BEGIN IMMEDIATE: it takes the write lock now,
                // so another program writing to the file makes the scope fail here, before any work is done.
                PragmaSetForeignKeys(connection, false);
                transaction = connection.BeginTransaction();

                AtomicScope scope = new(ConnectionString, connection);
                currentAtomicScope.Value = scope;
                SqlOperationResult workResult;
                try
                {
                    workResult = await work().ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    workResult = SqlOperationResult.Fail("Unexpected error during an atomic database update", exception);
                }
                finally
                {
                    scope.IsActive = false;
                    currentAtomicScope.Value = null;
                }

                SqlOperationResult failure = scope.Failure
                                             ?? (workResult is { Success: true } ? null : workResult ?? SqlOperationResult.Fail("An atomic database update returned no result"));
                if (failure == null && connection.AutoCommit)
                {
                    // SQLite ends a transaction itself after some errors (e.g., an I/O error), and anything run after that
                    // would have been committed piecemeal. Operations check for this (see OpenConnection), so this is a backstop.
                    failure = SqlOperationResult.Fail("The atomic database update's transaction was ended unexpectedly by SQLite");
                }
                if (failure != null)
                {
                    RollbackQuietly(transaction);
                    AppLog.Warning($"RunAtomicallyAsync: rolled back, so the database is unchanged. {failure.ErrorMessage}" +
                                   (string.IsNullOrEmpty(failure.FailingStatement) ? string.Empty : $" SQL: {failure.FailingStatement}"),
                                   failure.Exception);
                    return failure;
                }

                transaction.Commit();
                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                // Most likely the BEGIN or the COMMIT failed (e.g., another program holds a lock, or an I/O error).
                // If the commit was interrupted, SQLite rolls the file back from its journal the next time it is opened.
                RollbackQuietly(transaction);
                AppLog.Warning("RunAtomicallyAsync: failed to begin or commit, so the database is unchanged.", exception);
                return SqlOperationResult.Fail("Failure beginning or committing an atomic database update", exception);
            }
            finally
            {
                // System.Data.SQLite has no truly asynchronous dispose, so DisposeAsync would gain nothing
                // ReSharper disable once MethodHasAsyncOverload
                transaction?.Dispose();
                connection.Dispose();
            }
        }

        private static void RollbackQuietly(SQLiteTransaction transaction)
        {
            try
            {
                if (transaction?.Connection != null)
                {
                    transaction.Rollback();
                }
            }
            catch
            {
                // The connection may already be broken; SQLite then rolls back from the journal when the file is next opened
            }
        }

        // True if the calling code is in an atomic scope on this database file, returning that scope
        private bool IsInAtomicScopeOfThisDatabase(out AtomicScope scope)
        {
            scope = ActiveAtomicScope;
            if (scope != null && string.Equals(scope.ConnectionString, ConnectionString, StringComparison.Ordinal))
            {
                return true;
            }
            scope = null;
            return false;
        }

        // Throws if the scope can no longer be used: an earlier operation failed, or SQLite ended the transaction itself
        private static void ThrowIfAtomicScopeUnusable(AtomicScope scope)
        {
            if (scope.Failure != null)
            {
                throw new InvalidOperationException($"An earlier step of this atomic database update failed: {scope.Failure.ErrorMessage}");
            }
            if (scope.Connection.AutoCommit)
            {
                scope.Failure = SqlOperationResult.Fail("The atomic database update's transaction was ended unexpectedly by SQLite");
                throw new InvalidOperationException(scope.Failure.ErrorMessage);
            }
        }

        // A connection for a single operation: the atomic scope's shared connection when the calling code is in a scope
        // on this database (left open on disposal), otherwise a newly opened connection (closed on disposal).
        private readonly struct ConnectionLease(SQLiteConnection connection, bool isOwned) : IDisposable
        {
            public SQLiteConnection Connection { get; } = connection;

            public void Dispose()
            {
                if (isOwned)
                {
                    Connection.Dispose();
                }
            }
        }

        private ConnectionLease OpenConnection()
        {
            if (IsInAtomicScopeOfThisDatabase(out AtomicScope scope))
            {
                ThrowIfAtomicScopeUnusable(scope);
                return new(scope.Connection, false);
            }
            SQLiteConnection connection = GetNewSqliteConnection(ConnectionString);
            try
            {
                connection.Open();
            }
            catch
            {
                connection.Dispose();
                throw;
            }
            return new(connection, true);
        }

        // Begins a transaction on the connection, or returns null inside an atomic scope, where the work is already
        // in the scope's transaction. Callers use transaction?.Commit() and transaction?.Rollback().
        private SQLiteTransaction BeginTransactionUnlessInAtomicScope(SQLiteConnection connection)
        {
            return IsInAtomicScopeOfThisDatabase(out _) ? null : connection.BeginTransaction();
        }

        // ExecuteNonQueryWithRollbackCore's form inside an atomic scope: no transaction of its own, no retries
        // (a retry could not undo what an error did to the scope's transaction), and no pre/post statements
        // (these are only foreign_keys and journal_mode pragmas, which do nothing or fail inside a transaction).
        private static SqlOperationResult ExecuteNonQueryInAtomicScope(AtomicScope scope, IReadOnlyList<string> statements)
        {
            string mostRecentStatement = null;
            try
            {
                ThrowIfAtomicScopeUnusable(scope);
                using SQLiteCommand command = new(scope.Connection);
                foreach (string statement in statements)
                {
                    mostRecentStatement = statement;
                    command.CommandText = statement;
                    command.ExecuteNonQuery();
                }
                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                string excerpt = mostRecentStatement?.Length > 500
                    ? mostRecentStatement[..500] + "…"
                    : mostRecentStatement ?? "(none)";
                TracePrint.PrintMessage($"Failure near executing statement '{excerpt}' in an atomic scope: {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail($"Failure near executing statement '{excerpt}'", exception, mostRecentStatement));
            }
        }

        // Reports a failed read: inside an atomic scope it fails the scope (whose owner reports it),
        // otherwise it raises OnReadError, but only for the first read error across all threads.
        private static void ReportReadError(string context, SqlOperationResult result)
        {
            if (IsInAtomicScope)
            {
                RecordFailureInAtomicScope(result);
                return;
            }
            if (Interlocked.Exchange(ref _errorFired, 1) == 0)
            {
                OnReadError?.Invoke(context, result);
            }
        }
        #endregion

        #region Create Table
        // A simplified table creation routine. It expects the column definitions to be supplied
        // as a column_name, data type key value pair. 
        // The table creation syntax supported is:
        // CREATE TABLE table_name (
        //     column1name datatype,       e.g.,   Id INT PRIMARY KEY OT NULL,
        //     column2name datatype,               NAME TEXT NOT NULL,
        //     ...                                 ...
        //     columnNname datatype);              SALARY REAL);
        public SqlOperationResult CreateTable(string tableName, List<SchemaColumnDefinition> columnDefinitions)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnDefinitions, nameof(columnDefinitions));

            // Just in case the table exists, we will want to remove it before trying to create it.
            if (TableExists(tableName))
            {
                SqlOperationResult dropResult = DropTable(tableName);
                if (!dropResult.Success) return dropResult;
            }

            string query = $"{Sql.CreateTable} {tableName} {Sql.OpenParenthesis} {Environment.NewLine}"; // CREATE TABLE <tablename> (
            foreach (SchemaColumnDefinition column in columnDefinitions)
            {
                query += $"{column} {Sql.Comma}{Environment.NewLine}";                                 // "columnname TEXT DEFAULT 'value',\n" or similar
            }
            query = query.Remove(query.Length - Sql.Comma.Length - Environment.NewLine.Length);          // remove last comma / new line
            query += $"{Sql.CloseParenthesis} {Sql.Semicolon}";                                          // );
            return ExecuteNonQueryWithRollback(query);
        }
        #endregion

        #region Indexes: Create or Drop (Public)
        // Creates or drops various indexes in table tableName named index name to the column names

        // ReSharper disable once UnusedMember.Global
        public bool IndexExists(string indexName)
        {
            return 0 != ScalarGetScalarFromSelectAsInt(Sql.SelectCountFromSqliteMasterWhereTypeEqualIndexAndNameEquals + Sql.Quote(indexName));
        }

        // Drop a single index named indexName if it exists
        // ReSharper disable once UnusedMember.Global
        public void IndexDropIfExists(string indexName)
        {
            // Form: DROP INDEX IF EXISTS indexName
            string query = Sql.DropIndex + Sql.IfExists + indexName;
            _ = ExecuteNonQueryWithRollback(query);
        }

        // Create a single index named indexName if it doesn't already exist
        public void IndexCreateIfNotExists(string indexName, string tableName, string columnNames)
        {
            if (false == TableExists(tableName))
            {
                // We should only create an index if the table actually exists.
                return;
            }
            // Form: CREATE INDEX IF NOT EXISTS indexName ON tableName  (column1, column2...);
            string query = Sql.CreateIndex + Sql.IfNotExists + indexName + Sql.On + tableName + Sql.OpenParenthesis + columnNames + Sql.CloseParenthesis;
            _ = ExecuteNonQueryWithRollback(query);
        }


        // Create multiple indexes wrapped in a begin / end 
        // Each tuple provides the indexName, tableName, and columnNames
        public void IndexCreateIfNotExists(List<Tuple<string, string, string>> tuples)
        {
            List<string> queries = [];
            foreach (Tuple<string, string, string> tuple in tuples)
            {
                queries.Add(Sql.CreateIndex + Sql.IfNotExists + tuple.Item1 + Sql.On + tuple.Item2 + Sql.OpenParenthesis + tuple.Item3 + Sql.CloseParenthesis);
            }
            _ = ExecuteNonQueryWithRollback(queries);
        }
        #endregion

        #region Event handlers (Private)
        private void DataTableColumns_Changed(object sender, CollectionChangeEventArgs columnChange)
        {
            // DateTime columns default to DataSetDateTime.UnspecifiedLocal, which converts fully qualified DateTimes returned from SQLite to DateTimeKind.Unspecified
            // Since the DATETIME and TIME columns in Timelapse are UTC change this to DataSetDateTime.Utc to get DateTimeKind.Utc.  This must be done before any rows 
            // are added to the table.  This callback is the only way to access the column schema from within DataTable.Load() to make the change.
            DataColumn columnChanged = (DataColumn)columnChange.Element;
            if (columnChanged!.DataType == typeof(DateTime))
            {
                columnChanged.DateTimeMode = DataSetDateTime.Utc;
            }
        }
        #endregion

        #region Select

        public DataTable GetDataTableFromSelect(string query)
        {
            // Debug.Print("GetDataTableFromSelect: " + query);
            DataTable dataTable = new();
            SQLiteErrorCode? lastRetryReason = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Open the connection
                    using ConnectionLease lease = OpenConnection();
                    SQLiteConnection connection = lease.Connection;
                    using SQLiteCommand command = new(connection);
                    command.CommandText = query;
                    // Debug.Print(query);
                    using SQLiteDataReader reader = command.ExecuteReader();
                    dataTable.Columns.CollectionChanged += DataTableColumns_Changed;
                    try   { dataTable.Load(reader); }
                    finally { dataTable.Columns.CollectionChanged -= DataTableColumns_Changed; }
                    if (attempt > 0)
                    {
                        AppLog.Warning($"GetDataTableFromSelect: succeeded after {attempt} retry attempt(s) (was retrying on {lastRetryReason}).");
                        OnRetryEnd?.Invoke();
                    }
                    return dataTable;
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.CantOpen || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                    && attempt < 3)
                {
                    lastRetryReason = sqliteEx.ResultCode;
                    int delayMs = (attempt + 1) * 200;
                    if (attempt == 0)
                    {
                        OnRetryBegin?.Invoke("Trying to read data...", true);
                    }
                    TracePrint.PrintMessage($"Database unavailable in GetDataTableFromSelect (attempt {attempt + 1}/4), retrying in {delayMs} ms…");
                    AppLog.Warning($"GetDataTableFromSelect: attempt {attempt + 1}/4 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    RetryDelay(delayMs);
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.Busy || sqliteEx.ResultCode == SQLiteErrorCode.Locked)
                    && attempt < 4)
                {
                    // Transient lock (e.g. a competing writer on a network share) — short,
                    // UI-safe retry budget matching ExecuteNonQueryWithRollbackCore's default
                    // schedule. Do not extend this: this method is frequently called
                    // synchronously from the UI thread.
                    lastRetryReason = sqliteEx.ResultCode;
                    int delayMs = (attempt + 1) * 250;
                    if (attempt == 0)
                    {
                        OnRetryBegin?.Invoke("Trying to read data...", true);
                    }
                    TracePrint.PrintMessage($"Database busy/locked in GetDataTableFromSelect (attempt {attempt + 1}/5), retrying in {delayMs} ms…");
                    AppLog.Warning($"GetDataTableFromSelect: attempt {attempt + 1}/5 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    RetryDelay(delayMs);
                }
                catch (Exception exception)
                {
                    if (attempt > 0)
                    {
                        OnRetryEnd?.Invoke();
                    }
                    ReportReadError("GetDataTableFromSelect", SqlOperationResult.Fail(
                        $"SQL read failure in GetDataTableFromSelect: {exception.Message}" +
                        (attempt > 0 ? $" (failed after {attempt} retry attempt(s), was retrying on {lastRetryReason})" : ""),
                        exception, query));
                    return dataTable;
                }
            }
        }

        // Async version with cancellation support. Cannot delegate to the sync version because
        // cancellation requires access to the command object to call command.Cancel().
        // When the token fires, Cancel() signals SQLite to abort the current operation and throw
        // a SQLiteException; the exception filter 'when (token.IsCancellationRequested)' catches
        // that silently. Genuine SQL errors fall through to the second catch as normal.
        public async Task<DataTable> GetDataTableFromSelectAsync(string query, CancellationToken token = default)
        {
            return await Task.Run(() =>
            {
                DataTable dataTable = new();
                SQLiteErrorCode? lastRetryReason = null;
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        using ConnectionLease lease = OpenConnection();
                        SQLiteConnection connection = lease.Connection;
                        SQLiteCommand command = new(connection);
                        try
                        {
                            command.CommandText = query;
                            // ReSharper disable once AccessToDisposedClosure
                            using (token.Register(() => command.Cancel()))
                            {
                                using SQLiteDataReader reader = command.ExecuteReader();
                                dataTable.Columns.CollectionChanged += DataTableColumns_Changed;
                                try   { dataTable.Load(reader); }
                                finally { dataTable.Columns.CollectionChanged -= DataTableColumns_Changed; }
                            }
                        }
                        finally
                        {
                            command.Dispose();
                        }
                        if (attempt > 0)
                        {
                            AppLog.Warning($"GetDataTableFromSelectAsync: succeeded after {attempt} retry attempt(s) (was retrying on {lastRetryReason}).");
                            OnRetryEnd?.Invoke();
                        }
                        return dataTable;
                    }
                    catch (Exception) when (token.IsCancellationRequested)
                    {
                        if (attempt > 0)
                        {
                            OnRetryEnd?.Invoke();
                        }
                        return dataTable;
                    }
                    catch (SQLiteException sqliteEx) when (
                        !token.IsCancellationRequested &&
                        (sqliteEx.ResultCode == SQLiteErrorCode.CantOpen || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                        && attempt < 3)
                    {
                        lastRetryReason = sqliteEx.ResultCode;
                        int delayMs = (attempt + 1) * 200;
                        if (attempt == 0)
                        {
                            OnRetryBegin?.Invoke("Trying to read data...", true);
                        }
                        TracePrint.PrintMessage($"Database unavailable in GetDataTableFromSelectAsync (attempt {attempt + 1}/4), retrying in {delayMs} ms…");
                        AppLog.Warning($"GetDataTableFromSelectAsync: attempt {attempt + 1}/4 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                        RetryDelay(delayMs);
                    }
                    catch (SQLiteException sqliteEx) when (
                        !token.IsCancellationRequested &&
                        (sqliteEx.ResultCode == SQLiteErrorCode.Busy || sqliteEx.ResultCode == SQLiteErrorCode.Locked)
                        && attempt < 4)
                    {
                        // Transient lock — short, UI-safe retry budget matching
                        // ExecuteNonQueryWithRollbackCore's default schedule. This is the async
                        // read path, but it's still awaited synchronously from UI code in
                        // several callers, so the short budget applies here too.
                        lastRetryReason = sqliteEx.ResultCode;
                        int delayMs = (attempt + 1) * 250;
                        if (attempt == 0)
                        {
                            OnRetryBegin?.Invoke("Trying to read data...", true);
                        }
                        TracePrint.PrintMessage($"Database busy/locked in GetDataTableFromSelectAsync (attempt {attempt + 1}/5), retrying in {delayMs} ms…");
                        AppLog.Warning($"GetDataTableFromSelectAsync: attempt {attempt + 1}/5 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                        RetryDelay(delayMs);
                    }
                    catch (Exception exception)
                    {
                        if (attempt > 0)
                        {
                            OnRetryEnd?.Invoke();
                        }
                        if (exception is OutOfMemoryException)
                        {
                            // Let go of what was loaded so far, so there is memory for the dialog reporting it (Timelapse then shuts down)
                            dataTable = new();
                        }
                        ReportReadError("GetDataTableFromSelectAsync", SqlOperationResult.Fail(
                            $"SQL read failure in GetDataTableFromSelectAsync: {exception.Message}" +
                            (attempt > 0 ? $" (failed after {attempt} retry attempt(s), was retrying on {lastRetryReason})" : ""),
                            exception, query));
                        return dataTable;
                    }
                }
            }, token);
        }

        public List<object> GetDistinctValuesInColumn(string tableName, string columnName)
        {
            List<object> distinctValues = [];
            SQLiteErrorCode? lastRetryReason = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using ConnectionLease lease = OpenConnection();
                    SQLiteConnection connection = lease.Connection;
                    using SQLiteCommand command = new(connection);
                    command.CommandText = String.Format(Sql.SelectDistinct + " {0} " + Sql.From + "{1}", columnName, tableName);
                    using SQLiteDataReader reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        distinctValues.Add(reader[columnName]);
                    }
                    if (attempt > 0)
                    {
                        AppLog.Warning($"GetDistinctValuesInColumn: succeeded after {attempt} retry attempt(s) (was retrying on {lastRetryReason}).");
                        OnRetryEnd?.Invoke();
                    }
                    return distinctValues;
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.CantOpen || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                    && attempt < 3)
                {
                    lastRetryReason = sqliteEx.ResultCode;
                    int delayMs = (attempt + 1) * 200;
                    if (attempt == 0)
                    {
                        OnRetryBegin?.Invoke("Trying to read data...", true);
                    }
                    TracePrint.PrintMessage($"Database unavailable in GetDistinctValuesInColumn (attempt {attempt + 1}/4), retrying in {delayMs} ms…");
                    AppLog.Warning($"GetDistinctValuesInColumn: attempt {attempt + 1}/4 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    RetryDelay(delayMs);
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.Busy || sqliteEx.ResultCode == SQLiteErrorCode.Locked)
                    && attempt < 4)
                {
                    // Transient lock — short, UI-safe retry budget matching
                    // ExecuteNonQueryWithRollbackCore's default schedule. Do not extend this:
                    // this method is frequently called synchronously from the UI thread.
                    lastRetryReason = sqliteEx.ResultCode;
                    int delayMs = (attempt + 1) * 250;
                    if (attempt == 0)
                    {
                        OnRetryBegin?.Invoke("Trying to read data...", true);
                    }
                    TracePrint.PrintMessage($"Database busy/locked in GetDistinctValuesInColumn (attempt {attempt + 1}/5), retrying in {delayMs} ms…");
                    AppLog.Warning($"GetDistinctValuesInColumn: attempt {attempt + 1}/5 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    RetryDelay(delayMs);
                }
                catch (Exception exception)
                {
                    if (attempt > 0)
                    {
                        OnRetryEnd?.Invoke();
                    }
                    ReportReadError("GetDistinctValuesInColumn", SqlOperationResult.Fail(
                        $"SQL read failure in GetDistinctValuesInColumn (table '{tableName}', column '{columnName}'): {exception.Message}" +
                        (attempt > 0 ? $" (failed after {attempt} retry attempt(s), was retrying on {lastRetryReason})" : ""),
                        exception,
                        String.Format(Sql.SelectDistinct + " {0} " + Sql.From + "{1}", columnName, tableName)));
                    return distinctValues;
                }
            }
        }

        /// <summary>
        /// Run a generic Select query against the Database, with a single result returned as an object that must be cast. 
        /// </summary>
        /// <param name="query">The SQL to run</param>
        /// <returns>A value containing the single result.</returns>
        private object GetScalarFromSelect(string query)
        {
            // Debug.Print("Scalar: " + query);
            SQLiteErrorCode? lastRetryReason = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using ConnectionLease lease = OpenConnection();
                    SQLiteConnection connection = lease.Connection;
                    using SQLiteCommand command = new(connection);
                    //#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
                    command.CommandText = query;
                    //Debug.Print("Count: " + query);
                    //#pragma warning restore CA2100 // Review SQL queries for security vulnerabilities
                    object scalarResult = command.ExecuteScalar();
                    if (attempt > 0)
                    {
                        AppLog.Warning($"GetScalarFromSelect: succeeded after {attempt} retry attempt(s) (was retrying on {lastRetryReason}).");
                        OnRetryEnd?.Invoke();
                    }
                    return scalarResult;
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.CantOpen || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                    && attempt < 3)
                {
                    lastRetryReason = sqliteEx.ResultCode;
                    int delayMs = (attempt + 1) * 200;
                    if (attempt == 0)
                    {
                        OnRetryBegin?.Invoke("Trying to read data...", true);
                    }
                    TracePrint.PrintMessage($"Database unavailable in GetScalarFromSelect (attempt {attempt + 1}/4), retrying in {delayMs} ms…");
                    AppLog.Warning($"GetScalarFromSelect: attempt {attempt + 1}/4 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    RetryDelay(delayMs);
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.Busy || sqliteEx.ResultCode == SQLiteErrorCode.Locked)
                    && attempt < 4)
                {
                    // Transient lock — short, UI-safe retry budget matching
                    // ExecuteNonQueryWithRollbackCore's default schedule. Do not extend this:
                    // this method (and its Scalar* wrappers) is frequently called
                    // synchronously from the UI thread.
                    lastRetryReason = sqliteEx.ResultCode;
                    int delayMs = (attempt + 1) * 250;
                    if (attempt == 0)
                    {
                        OnRetryBegin?.Invoke("Trying to read data...", true);
                    }
                    TracePrint.PrintMessage($"Database busy/locked in GetScalarFromSelect (attempt {attempt + 1}/5), retrying in {delayMs} ms…");
                    AppLog.Warning($"GetScalarFromSelect: attempt {attempt + 1}/5 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    RetryDelay(delayMs);
                }
                catch (Exception exception)
                {
                    if (attempt > 0)
                    {
                        OnRetryEnd?.Invoke();
                    }
                    ReportReadError("GetScalarFromSelect", SqlOperationResult.Fail(
                        $"SQL read failure in GetScalarFromSelect: {exception.Message}" +
                        (attempt > 0 ? $" (failed after {attempt} retry attempt(s), was retrying on {lastRetryReason})" : ""),
                        exception, query));
                    return null;
                }
            }
        }
#endregion

        #region Insert
        // Construct each individual query in the form 
        // INSERT INTO table_name
        //      colname1, colname12, ... colnameN VALUES
        //      ('value1', 'value2', ... 'valueN');
        [MustUseReturnValue]
        public SqlOperationResult Insert(string tableName, List<List<ColumnTuple>> insertionStatements)
        {
            return Insert(tableName, insertionStatements, null, string.Empty, 1000);
        }

        [MustUseReturnValue]
        public SqlOperationResult Insert(string tableName, List<List<ColumnTuple>> insertionStatements, IProgress<ProgressBarArguments> progress, string progressString, int progressFrequency)
        {     // Check the arguments for null 
            ThrowIf.IsNullArgument(insertionStatements, nameof(insertionStatements));


            List<string> queries = [];
            foreach (List<ColumnTuple> columnsToUpdate in insertionStatements)
            {
                Debug.Assert(columnsToUpdate is { Count: > 0 }, "No column updates are specified.");

                string columns = string.Empty;
                string values = string.Empty;
                foreach (ColumnTuple column in columnsToUpdate)
                {
                    columns += String.Format(" {0}" + Sql.Comma, column.Name);      // transform dictionary entries into a string "col1, col2, ... coln"
                    values += String.Format(" {0}" + Sql.Comma, Sql.Quote(column.Value));         // transform dictionary entries into a string "'value1', 'value2', ... 'valueN'"
                }
                if (columns.Length > 0)
                {
                    columns = columns[..^Sql.Comma.Length];     // Remove last comma in the sequence to produce (col1, col2, ... coln)  
                }
                if (values.Length > 0)
                {
                    values = values[..^Sql.Comma.Length];        // Remove last comma in the sequence 
                }

                // Construct the query. The newlines are to format it for pretty printing
                string query = Sql.InsertInto + tableName;               // INSERT INTO table_name
                query += Environment.NewLine;
                query += $"({columns}) ";                         // (col1, col2, ... coln)
                query += Environment.NewLine;
                query += Sql.Values;                                     // VALUES
                query += Environment.NewLine;
                query += $"({values}); ";                         // ('value1', 'value2', ... 'valueN');
                queries.Add(query);
            }

            // Now try to invoke the batch queries
            return ExecuteNonQueryWithRollback(queries, progress, progressString, progressFrequency);
        }
        #endregion

        #region Upsert
        // Upsert Row is a limited form of upsert that acts on a single row in a given table.
        // As required by Sqlite upserts, The OnConflict target (i.e, the whereName) must be a Primary Key (or Unique) in the schema
        // The column names and values to update or insert are provided in the column tuples. 
        // The primaryKeyTuple must be the primary key and its value (which are used to detect conflict, and the indicate Where, and to include as name/value in the insert portion)
        [MustUseReturnValue]
        public SqlOperationResult UpsertRow(string tableName, ColumnTuple primaryKeyTuple, List<ColumnTuple> columnTuples)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnTuples, nameof(columnTuples));
            if (columnTuples.Count == 0) return SqlOperationResult.Ok();
            string query = Sql.InsertInto + $" {tableName} ";   // Insert Into <tableName>

            // Construct the Values list of column names surrounded by parenthesis
            string names = $" {primaryKeyTuple.Name} {Sql.Comma}";
            string values = $" {Sql.Quote(primaryKeyTuple.Value)} {Sql.Comma}";
            foreach (ColumnTuple ct in columnTuples)
            {
                names += $" {ct.Name} {Sql.Comma}";
                values += $" {Sql.Quote(ct.Value)} {Sql.Comma}";
            }
            names = names[..^Sql.Comma.Length]; // Remove the last comma
            values = values[..^Sql.Comma.Length]; // Remove the last comma

            query += $"{Sql.OpenParenthesis} {names} {Sql.CloseParenthesis} {Sql.Values} {Sql.OpenParenthesis} {values} {Sql.CloseParenthesis}"; // (columNames) Values (columnValues)
            query += $"{Sql.OnConflict} {Sql.OpenParenthesis} {primaryKeyTuple.Name} {Sql.CloseParenthesis} {Sql.DoUpdate} {Sql.Set}";   // On Conflict (<primaryKeyTuple.Name>) Do Update Set
            foreach (ColumnTuple ct in columnTuples)
            {
                query += $" {ct.Name}{Sql.Equal}{Sql.Quote(ct.Value)}{Sql.Comma}";
            }
            query = query[..^Sql.Comma.Length]; // Remove the last comma
            query += $"{Sql.Where} {primaryKeyTuple.Name} {Sql.Equal} {primaryKeyTuple.Value}";

            return ExecuteNonQueryWithRollback(query);
        }
        #endregion

        #region Update data
        // Set all rows in a given table's column to a single value
        //  Form, e.g., to set all column values to foobar:
        //  -- Update tableName Set columnName = 'foobar';
        [MustUseReturnValue]
        public SqlOperationResult SetColumnToACommonValue(string tableName, string columnName, string value)
        {
            string query = Sql.Update + tableName + Sql.Set + columnName + Sql.Equal + Sql.Quote(value);
            return ExecuteNonQueryWithRollback(query);
        }

        // Trims all the white space from the data held in the list of column_names in table_name
        // This allows us to trim data in the database after the fact.
        // Form:
        // -- UPDATE tablename SET columname = TRIM(columnname);
        // ReSharper disable once UnusedMember.Global
        public SqlOperationResult TrimWhitespace(string tableName, List<string> columnNames)
        {
            // Check the arguments for null 
            ThrowIf.IsNullArgument(columnNames, nameof(columnNames));

            List<string> queries = [];
            foreach (string columnName in columnNames)
            {
                string query = Sql.Update + tableName + Sql.Set + columnName + Sql.Equal + Sql.Trim + Sql.OpenParenthesis + columnName + Sql.CloseParenthesis + Sql.Semicolon;
                queries.Add(query);
            }
            return ExecuteNonQueryWithRollback(queries);
        }

        // Update particular column values in the table, where
        // -- keys in the dictionary indicates which of the current values in the column should be replaced
        // -- each key's value indicates the new value that should replace the current value.
        // Note that this could also be done using ColumnTuplesWithWhere, but this is perhaps a simpler way to compose this
        // Form of each update query generated for each key/value dictionary pair (eg., key="Ok"' value="true" :
        // -- Update tableName Set columnName = 'true' where columnName = 'Ok'
        // ReSharper disable once UnusedMember.Global
        public SqlOperationResult UpdateParticularColumnValuesWithNewValues(string tableName, string columnName, Dictionary<string, string> currentValue_newValuePair)
        {
            List<string> queries = [];
            foreach (KeyValuePair<string, string> kvp in currentValue_newValuePair)
            {
                string query = Sql.Update + tableName + Sql.Set + columnName + Sql.Equal + Sql.Quote(kvp.Value) + Sql.Where + columnName + Sql.Equal + Sql.Quote(kvp.Key) + Sql.Semicolon;
                queries.Add(query);
            }
            return ExecuteNonQueryWithRollback(queries);
        }

        // Convert all nulls in the list of column_names in table_name
        // Note: this is helpful for cases when the defaults were not set, as that could introduce null values. 
        // Form for each query generated for each provided column
        // -- UPDATE tablename SET columname = '' WHERE columnname IS NULL;
        // ReSharper disable once UnusedMember.Global
        public SqlOperationResult ChangeNullToEmptyString(string tableName, List<string> columnNames)
        {
            // Check the arguments for null 
            ThrowIf.IsNullArgument(columnNames, nameof(columnNames));

            List<string> queries = [];
            foreach (string columnName in columnNames)
            {
                string query = Sql.Update + tableName + Sql.Set + columnName + Sql.Equal + "''" + Sql.Where + columnName + Sql.IsNull + Sql.Semicolon; // Form: UPDATE tablename SET columname = '' WHERE columnname IS NULL;
                queries.Add(query);
            }
            return ExecuteNonQueryWithRollback(queries);
        }

        [MustUseReturnValue]
        public SqlOperationResult Update(string tableName, List<ColumnTuplesWithWhere> updateQueryList, int busyTimeoutMs = 0)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(updateQueryList, nameof(updateQueryList));

            List<string> queries = [];
            foreach (ColumnTuplesWithWhere updateQuery in updateQueryList)
            {
                string query = CreateUpdateQuery(tableName, updateQuery);
                if (string.IsNullOrEmpty(query))
                {
                    continue; // skip non-queries
                }
                queries.Add(query);
            }
            return ExecuteNonQueryWithRollback(queries, busyTimeoutMs);
        }

        // <summary>
        // Update specific rows in the DB as specified in the where clause.
        // </summary>
        // <param name="tableName">The table to update.</param>
        // <param name="columnsToUpdate">The column names and their new values.</param>
        // UPDATE table_name SET 
        // colname1 = value1, 
        // colname2 = value2,
        // ...
        // colnameN = valueN
        // WHERE
        // <condition> e.g., ID=1;
        [MustUseReturnValue]
        public SqlOperationResult Update(string tableName, ColumnTuplesWithWhere columnsToUpdate, int busyTimeoutMs = 0)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnsToUpdate, nameof(columnsToUpdate));

            string query = CreateUpdateQuery(tableName, columnsToUpdate);
            return ExecuteNonQueryWithRollback(query, busyTimeoutMs);
        }

        // UPDATE table_name SET
        // columnname = value,
        [MustUseReturnValue]
        public SqlOperationResult Update(string tableName, ColumnTuple columnToUpdate, int busyTimeoutMs = 0)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnToUpdate, nameof(columnToUpdate));

            string query = Sql.Update + tableName + Sql.Set;
            query += $" {columnToUpdate.Name}{Sql.Equal}{Sql.Quote(columnToUpdate.Value)}";
            return ExecuteNonQueryWithRollback(query, busyTimeoutMs);
        }

        // Efficient update for a list of IDs
        // Rather than having an update for every single ID, we look for contiguous and non-contiguous IDs
        // The SQL expression will look something like:
        // Update tableName SET columnName = value
        // WHERE columnName BETWEEN x AND y
        // OR columnName IN (a,b,c)
        // the above are repeated as needed whenever contiguous and non-contiguous ids are found
        // For example:
        // UPDATE DataTable SET CamID = '10'
        // WHERE Id BETWEEN 1 AND 870798
        // OR Id BETWEEN 870800 AND 870801
        // OR Id BETWEEN 870809 AND 909567
        // OR Id IN (870803,870806)
        // To avoid SQLite's expression tree depth limit (~1000 nodes), the WHERE clause is built
        // in clause-count-limited chunks. Each chunk becomes one UPDATE statement, and all
        // statements run inside a single BEGIN/END transaction for atomicity.
        // Crucially, the chunk boundary is based on the number of OR-joined conditions, not the
        // number of IDs — so a single BETWEEN covering 50,000 contiguous IDs still counts as
        // one condition and requires only one query.
        [MustUseReturnValue]
        public SqlOperationResult Update(string tableName, string IDColumnName, List<long> listOfIDs, string columnName, string value, int busyTimeoutMs = 0)
        {
            if (listOfIDs.Count == 0)
            {
                // nothing to update
                return SqlOperationResult.Ok();
            }

            const int maxClausesPerQuery = 500;
            List<long> sorted = [.. listOfIDs.OrderBy(id => id)];
            List<string> queries = [];
            int startIndex = 0;
            while (startIndex < sorted.Count)
            {
                string whereClause = BuildWhereListofIds(IDColumnName, sorted, startIndex, maxClausesPerQuery, out int nextIndex);
                queries.Add($"{Sql.Update}{tableName}{Sql.Set}{columnName}{Sql.Equal}{Sql.Quote(value)}{Sql.Where}{whereClause}");
                startIndex = nextIndex;
            }

            return ExecuteNonQueryWithRollback(queries, busyTimeoutMs);
        }

        // Return a single update query as a string
        private static string CreateUpdateQuery(string tableName, ColumnTuplesWithWhere columnsToUpdate)
        {
            if (columnsToUpdate.Columns.Count < 1)
            {
                return string.Empty;
            }
            // UPDATE tableName SET 
            // colname1 = value1, 
            // colname2 = value2,
            // ...
            // colnameN = valueN
            // WHERE
            // <condition> e.g., ID=1;
            string query = Sql.Update + tableName + Sql.Set;

            // column_name = 'value'
            foreach (ColumnTuple column in columnsToUpdate.Columns)
            {
                // we have to cater to different formats for integers, NULLS and strings...
                if (column.Value == null)
                {
                    query += $" {column.Name}{Sql.Equal}{Sql.Null}{Sql.Comma}";
                }
                else
                {
                    query += $" {column.Name}{Sql.Equal}{Sql.Quote(column.Value)}{Sql.Comma}";
                }
            }
            query = query[..^Sql.Comma.Length]; // Remove the last comma

            if (string.IsNullOrWhiteSpace(columnsToUpdate.Where) == false)
            {
                query += Sql.Where;
                query += columnsToUpdate.Where;
            }
            query += Sql.Semicolon;
            return query;
        }
        #endregion

        #region Delete Rows from Table (Public)

        /// <summary>delete specific rows from the DB where...</summary>
        /// <param name="tableName">The table from which to delete.</param>
        /// <param name="where">The where clause for the delete.</param>
        [MustUseReturnValue]
        public SqlOperationResult DeleteRows(string tableName, string where = "")
        {
            // DELETE FROM table_name WHERE where
            string query = Sql.DeleteFrom + tableName;        // DELETE FROM table_name
            if (!string.IsNullOrWhiteSpace(where))
            {
                // Add the WHERE clause only when where is not empty
                query += Sql.Where;                   // WHERE
                query += where;                                 // where
            }
            return ExecuteNonQueryWithRollback(query);
        }

        /// <summary>
        /// Delete one or more rows from the DB, where each row is specified in the list of where clauses ..
        /// </summary>
        /// <param name="tableName">The table from which to delete</param>
        /// <param name="whereClauses">The where clauses for the row to delete (e.g., ID=1 ID=3 etc</param>
        [MustUseReturnValue]
        public SqlOperationResult Delete(string tableName, List<string> whereClauses)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(whereClauses, nameof(whereClauses));

            if (false == TableExists(tableName))
            {
                TracePrint.PrintMessage($"CommonDatabase.Delete: Could not delete rows from Table {tableName} as the table does not exist");
                return SqlOperationResult.Ok();
            }
            List<string> queries = [];                      // A list of SQL queries

            // Construct a list containing queries of the form DELETE FROM table_name WHERE where
            foreach (string whereClause in whereClauses)
            {
                // Add the WHERE clause only when it is not empty
                if (!string.IsNullOrEmpty(whereClause.Trim()))
                {                                                            // Construct each query statement
                    string query = Sql.DeleteFrom + tableName;     // DELETE FROM tablename
                    query += Sql.Where;                            // DELETE FROM tablename WHERE
                    query += whereClause;                                    // DELETE FROM tablename WHERE whereClause
                    query += "; ";                                           // DELETE FROM tablename WHERE whereClause;
                    queries.Add(query);
                }
            }
            // Now try to invoke the batch queries
            if (queries.Count > 0)
            {
                return ExecuteNonQueryWithRollback(queries);
            }
            return SqlOperationResult.Ok();
        }

        /// <summary>
        /// Delete all the rows in each table in the provided list
        /// </summary>
        /// <param name="tables"></param>
        [MustUseReturnValue]
        public SqlOperationResult DeleteAllRowsInTables(List<string> tables)
        {
            if (tables == null || tables.Count == 0)
            {
                return SqlOperationResult.Ok();
            }
            string queries = string.Empty;                      // A list of SQL queries

            // Turn pragma foreign_key off before the delete, as otherwise it takes forever on largish tables
            // Notice that we do not wrap this in a begin / end, as the pragma does not work within that.
            queries += Sql.PragmaForeignKeysOff + "; ";

            // Construct a list containing queries of the form DELETE FROM table_name
            foreach (string table in tables)
            {
                string query = Sql.DeleteFrom + table;     // DELETE FROM tablename
                query += "; ";
                queries += query;
            }

            // Now turn pragma foreign_key on again after the delete
            queries += Sql.PragmaForeignKeysOn + ";";

            // Invoke the batched queries
            return ExecuteNonQueryWithRollback(queries);
        }
        #endregion

        #region Scalars
        /// <summary>
        /// Retrieve a count of items from the DB. Select statement. Must be of the form "Select Count(*) FROM "
        /// </summary>
        /// <param name="query">The query to run.</param>
        /// <returns>The number of items selected.</returns>
        public int ScalarGetScalarFromSelectAsInt(string query)
        {
            object obj = GetScalarFromSelect(query);
            return (obj == DBNull.Value) ? 0 : Convert.ToInt32(obj);
        }

        public long ScalarGetScalarFromSelectAsLong(string query)
        {
            object obj = GetScalarFromSelect(query);
            return (obj == DBNull.Value) ? 0 : Convert.ToInt64(obj);
        }

        // This query is used to transform scalar queries that
        // which returns a 1  or a 0 into true or false respectively
        public bool ScalarBoolFromOneOrZero(string query)
        {
            object obj = GetScalarFromSelect(query);
            if (obj == null || obj == DBNull.Value)
            {
                return false;
            }
            return Convert.ToInt32(obj) == 1;
        }

        // Get the Maximum value of the field from the datatable  
        // Form: "SELECT MAX(field) From DataTable"
        // The field should contain a long value
        public long ScalarGetMaxValueAsLong(string tableName, string longField)
        {
            return ScalarGetScalarFromSelectAsLong($"{Sql.Select} {Sql.Max} {Sql.OpenParenthesis} {longField} {Sql.CloseParenthesis} {Sql.From} {tableName}");
        }

        // Return a scalar float value, or null if things go wrong.
        public float? ScalarGetFloatValue(string dataTable, string floatfield)
        {
            object obj = GetScalarFromSelect($"{Sql.Select} {floatfield} {Sql.From} {dataTable}");
            if (obj == DBNull.Value)
            {
                return null;
            }
            return Convert.ToSingle(obj);
        }

        // Return a scalar string value, or null if things go wrong. Used for e.g. PRAGMA
        // queries (such as journal_mode) that return their value as a single text row.
        public string ScalarGetScalarFromSelectAsString(string query)
        {
            object obj = GetScalarFromSelect(query);
            return (obj == null || obj == DBNull.Value) ? null : obj.ToString();
        }

        #endregion

        #region Execute Non-Queries (unified: single statement or list, always with rollback)

        /// <summary>
        /// Executes a single SQL statement wrapped in a transaction, rolling back on failure.
        /// If busyTimeoutMs is greater than zero, SQLite will retry for that many milliseconds
        /// when the database is locked instead of failing immediately. Only use busyTimeoutMs
        /// for standalone operations (e.g. DROP TABLE cleanup) with no dependent follow-on
        /// statements, as the delay breaks ordering guarantees for callers that execute a logical
        /// sequence outside of a transaction.
        /// </summary>
        /// <returns>
        /// <see cref="SqlOperationResult.Ok()"/> on success, or
        /// <see cref="SqlOperationResult.Fail"/> carrying the error message, exception, and the
        /// failing SQL statement on failure.
        /// </returns>
        [MustUseReturnValue]
        public SqlOperationResult ExecuteNonQueryWithRollback(string commandString, int busyTimeoutMs = 0)
        {
            if (string.IsNullOrWhiteSpace(commandString))
            {
                return SqlOperationResult.Ok();
            }
            return ExecuteNonQueryWithRollbackCore([commandString], null, string.Empty, 0, busyTimeoutMs);
        }

        /// <summary>
        /// Executes a list of SQL statements in a single transaction, rolling back all of them on failure.
        /// </summary>
        /// <returns>
        /// <see cref="SqlOperationResult.Ok()"/> on success, or
        /// <see cref="SqlOperationResult.Fail"/> carrying the error message, exception, and the
        /// last-executing SQL statement on failure.
        /// </returns>
        [MustUseReturnValue]
        public SqlOperationResult ExecuteNonQueryWithRollback(List<string> statements, int busyTimeoutMs = 0)
        {
            ThrowIf.IsNullArgument(statements, nameof(statements));
            return ExecuteNonQueryWithRollbackCore(statements, busyTimeoutMs: busyTimeoutMs);
        }

        /// <summary>
        /// Executes a list of SQL statements in a single transaction with progress reporting,
        /// rolling back all of them on failure. Progress is reported every progressFrequency statements.
        /// </summary>
        /// <returns>
        /// <see cref="SqlOperationResult.Ok()"/> on success, or
        /// <see cref="SqlOperationResult.Fail"/> carrying the error message, exception, and the
        /// last-executing SQL statement on failure.
        /// </returns>
        [MustUseReturnValue]
        public SqlOperationResult ExecuteNonQueryWithRollback(List<string> statements, IProgress<ProgressBarArguments> progress, string progressString, int progressFrequency, int busyTimeoutMs = 0)
        {
            ThrowIf.IsNullArgument(statements, nameof(statements));
            return ExecuteNonQueryWithRollbackCore(statements, progress, progressString, progressFrequency, busyTimeoutMs);
        }

        /// <summary>
        /// Executes pre-transaction statements, then all transactional statements in a single
        /// transaction with rollback on failure, then post-transaction statements — all on the
        /// same connection. Use this overload when certain statements must run outside the
        /// transaction but on the same connection, such as PRAGMA foreign_keys = OFF/ON (which
        /// SQLite silently ignores when issued inside a transaction).
        /// </summary>
        [MustUseReturnValue]
        public SqlOperationResult ExecuteNonQueryWithRollback(
            List<string> preTransactionStatements,
            List<string> statements,
            List<string> postTransactionStatements,
            int busyTimeoutMs = 0)
        {
            ThrowIf.IsNullArgument(statements, nameof(statements));
            return ExecuteNonQueryWithRollbackCore(
                statements,
                busyTimeoutMs: busyTimeoutMs,
                preTransactionStatements: preTransactionStatements,
                postTransactionStatements: postTransactionStatements);
        }

        /// <summary>
        /// Core implementation shared by all ExecuteNonQueryWithRollback overloads.
        /// Opens a single connection, runs any pre-transaction statements, begins a transaction,
        /// executes all <paramref name="statements"/>, commits, then runs any post-transaction
        /// statements — all on that same connection.
        ///
        /// Pre- and post-transaction statements exist for the rare cases where SQLite requires
        /// a statement to run outside any transaction on the same connection:
        ///   • PRAGMA foreign_keys = OFF/ON — silently ignored when inside a transaction
        ///   • PRAGMA journal_mode         — cannot be changed inside a transaction
        ///
        /// On failure during the transactional statements, the entire transaction is rolled back
        /// and nothing is committed. Failures in pre- or post-transaction statements are reported
        /// but cannot be rolled back (there is no active transaction at those points).
        ///
        /// The connection is declared outside the try block so the catch block can call Rollback
        /// on the still-open connection. SQLite auto-detaches any attached databases when the
        /// connection closes, so no explicit DETACH is needed on failure.
        /// </summary>
        #pragma warning disable CA1859 // IReadOnlyList is appropriate here; SQLite I/O dwarfs any dispatch overhead
        private SqlOperationResult ExecuteNonQueryWithRollbackCore(
            IReadOnlyList<string> statements,
            IProgress<ProgressBarArguments> progress = null,
            string progressString = "",
            int progressFrequency = 0,
            int busyTimeoutMs = 0,
            IReadOnlyList<string> preTransactionStatements = null,
            IReadOnlyList<string> postTransactionStatements = null)
        #pragma warning restore CA1859
        {
            if (statements == null || statements.Count == 0)
            {
                return SqlOperationResult.Ok();
            }

            // Inside an atomic scope, the statements join the scope's transaction instead (see RunAtomicallyAsync)
            if (IsInAtomicScopeOfThisDatabase(out AtomicScope scope))
            {
                return ExecuteNonQueryInAtomicScope(scope, statements);
            }

            // Not a `using` declaration: on a READONLY retry (see below) this connection is
            // disposed and replaced with a fresh one mid-loop, so disposal is handled explicitly
            // in the `finally` below instead.
            SQLiteConnection connection = GetNewSqliteConnection(ConnectionString);
            try
            {
                SqlOperationResult openFailure = OpenConnectionWithRetry(connection, "ExecuteNonQueryWithRollbackCore (initial open)");
                if (openFailure != null)
                {
                    return openFailure;
                }

                if (busyTimeoutMs > 0)
                {
                    connection.BusyTimeout = busyTimeoutMs;
                }

                SQLiteErrorCode? lastRetryReason = null;

                // Tracks whether pre-transaction statements (e.g. PRAGMA foreign_keys = OFF) have
                // been applied to the connection currently in use. This used to be equivalent to
                // "busyAttempt == 0", but a READONLY retry (below) replaces the connection mid-loop,
                // so it's now tracked explicitly and reset whenever the connection is replaced —
                // otherwise a fresh connection would silently run without those pragmas.
                bool preTransactionStatementsApplied = false;

                // Retry the entire transaction on transient BUSY/LOCKED/READONLY/IOERR — these resolve
                // when the competing writer releases its lock, or a momentary network-share
                // permission/lock/I-O hiccup (e.g. SMB session revalidation, a VPN blip, an AV/backup
                // scan) clears. IOERR is a broad SQLite code covering many distinct low-level OS file
                // failures, some genuinely unrecoverable (drive gone) — those simply fail again on
                // every retry and fall through to the fatal path after the same short budget, just a
                // few seconds later than today. Other, more exotic SQLite error codes are not in this
                // set and fall straight through to the general catch immediately.
                // Callers that opt in with a nonzero busyTimeoutMs (background-thread writes only —
                // see ThrottleValues.BackgroundWriteExtendedBusyTimeoutMs) get a longer ceiling: 8
                // attempts instead of 5, same linear-backoff formula, topping out at 1750 ms instead
                // of 1000 ms (~7 s total instead of ~2.5 s). Do not opt in from UI-thread-synchronous
                // call sites — this retry loop blocks whatever thread called it.
                int maxBusyAttempt = busyTimeoutMs > 0 ? 7 : 4;
                for (int busyAttempt = 0; ; busyAttempt++)
                {
                    // ReSharper disable once RedundantAssignment
                    string mostRecentStatement = null;
                    // Declared outside try so the catch blocks can call Rollback on the still-open connection.
                    SQLiteTransaction transaction = null;
                    try
                    {
                        // Run pre-transaction statements once per connection. They set connection-level
                        // state (e.g. PRAGMA foreign_keys = OFF) that persists for the life of that
                        // connection, so they only need to run again if the connection itself was
                        // replaced (READONLY retry, below) — not on every retry against the same one.
                        if (!preTransactionStatementsApplied && preTransactionStatements != null)
                        {
                            using SQLiteCommand preCmd = new(connection);
                            foreach (string stmt in preTransactionStatements)
                            {
                                if (string.IsNullOrWhiteSpace(stmt)) continue;
                                mostRecentStatement = stmt;
                                preCmd.CommandText = stmt;
                                preCmd.ExecuteNonQuery();
                            }
                        }
                        preTransactionStatementsApplied = true;

                        transaction = connection.BeginTransaction();

                        progress?.Report(new(0, progressString, false, true));

                        using SQLiteCommand command = new(connection);
                        command.Transaction = transaction;
                        int statementsCount = statements.Count;
                        int i = 0;
                        foreach (string statement in statements)
                        {
                            if (progress != null && progressFrequency > 0 && i % progressFrequency == 0)
                            {
                                int percent = Convert.ToInt32(i * 100.0 / statementsCount);
                                progress.Report(new(percent,
                                    $"{progressString} ({i:N0}/{statementsCount:N0})...", false, false));
                            }
                            // Track the current statement so it is available in the catch block.
                            // For single-statement calls this is the statement itself; for multi-statement
                            // transactions it is the last statement executed before the exception, which is
                            // almost always the one that caused the failure.
                            // ReSharper disable once RedundantAssignment
                            mostRecentStatement = statement;
                            command.CommandText = statement;
                            // Note: It is more efficient to do it this way than to send
                            // a bunch of semicolon-separated statements as a single query
                            command.ExecuteNonQuery();
                            i++;
                        }
                        transaction.Commit();
                        transaction.Dispose();
                        // Set to null so the catch block does not attempt a rollback after a successful
                        // commit — the transaction is already closed and there is nothing to roll back.
                        transaction = null;

                        // Run post-transaction statements on the same connection after the commit.
                        // Used for PRAGMA foreign_keys = ON, which is ignored inside a transaction.
                        // Failures here cannot be rolled back; the transaction has already committed.
                        if (postTransactionStatements != null)
                        {
                            using SQLiteCommand postCmd = new(connection);
                            foreach (string stmt in postTransactionStatements)
                            {
                                if (string.IsNullOrWhiteSpace(stmt)) continue;
                                mostRecentStatement = stmt;
                                postCmd.CommandText = stmt;
                                postCmd.ExecuteNonQuery();
                            }
                        }

                        if (busyAttempt > 0)
                        {
                            AppLog.Warning($"ExecuteNonQueryWithRollbackCore: succeeded after {busyAttempt} retry attempt(s) (was retrying on {lastRetryReason}).");
                            OnRetryEnd?.Invoke();
                        }
                        return SqlOperationResult.Ok();
                    }
                    catch (SQLiteException sqliteEx) when (
                        (sqliteEx.ResultCode == SQLiteErrorCode.Busy || sqliteEx.ResultCode == SQLiteErrorCode.Locked ||
                         sqliteEx.ResultCode == SQLiteErrorCode.ReadOnly || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                        && busyAttempt < maxBusyAttempt)
                    {
                        if (busyAttempt == 0)
                        {
                            OnRetryBegin?.Invoke("Trying to write data...", true);
                        }
                        // Transient lock, a momentary readonly bounce, or a low-level I/O error
                        // (commonly seen on mapped network drives when the SMB session briefly
                        // revalidates, a VPN blips, or an AV/backup agent holds a lock) — roll back and
                        // wait before retrying. Linear backoff: 250 ms, 500 ms, ... up to 1 000 ms
                        // (5 attempts max) or, for opted-in background callers, up to 2 000 ms
                        // (8 attempts max).
                        lastRetryReason = sqliteEx.ResultCode;
                        try { transaction?.Rollback(); }
                        catch
                        {
                            // Ignore
                        }
                        finally { transaction?.Dispose(); }

                        if (sqliteEx.ResultCode == SQLiteErrorCode.ReadOnly || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                        {
                            // READONLY is latched once when the connection's pager opens — SQLite
                            // silently falls back to a read-only pager if the file couldn't be
                            // opened read/write at that moment, and never re-checks writability on
                            // that same connection afterwards. IOERR is broader still: it can occur
                            // mid-statement or mid-commit, and unlike BUSY/LOCKED (a clean rejection
                            // before anything was attempted, safe to retry on the same connection),
                            // the connection's internal state afterward is not guaranteed to be as
                            // predictable. For both, reopen a fresh connection so the next attempt
                            // starts clean rather than reusing a connection that hit a failure whose
                            // exact internal side effects aren't well-defined.
                            connection.Dispose();
                            connection = GetNewSqliteConnection(ConnectionString);
                            // manageRetryNotification: false - this outer loop already owns the
                            // "Trying to write data..." notice; the nested CANTOPEN retry
                            // inside a reopen shouldn't show/dismiss its own separate one.
                            SqlOperationResult reopenFailure = OpenConnectionWithRetry(connection, $"ExecuteNonQueryWithRollbackCore (reopen after {sqliteEx.ResultCode})", manageRetryNotification: false);
                            if (reopenFailure != null)
                            {
                                OnRetryEnd?.Invoke();
                                return reopenFailure;
                            }
                            if (busyTimeoutMs > 0)
                            {
                                connection.BusyTimeout = busyTimeoutMs;
                            }
                            // The new connection hasn't seen the pre-transaction statements yet.
                            preTransactionStatementsApplied = false;
                        }

                        int delayMs = (busyAttempt + 1) * 250;
                        TracePrint.PrintMessage($"Database busy/locked/readonly/io-error (attempt {busyAttempt + 1}/{maxBusyAttempt + 1}), retrying in {delayMs} ms…");
                        AppLog.Warning($"ExecuteNonQueryWithRollbackCore: attempt {busyAttempt + 1}/{maxBusyAttempt + 1} hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    }
                    catch (Exception exception)
                    {
                        try { transaction?.Rollback(); }
                        catch { /* connection may already be broken; rollback best-effort only */ }
                        finally { transaction?.Dispose(); }
                        // Truncate only for the live-debugging log message; the full statement is
                        // preserved untruncated in SqlOperationResult.FailingStatement for bug reports.
                        string excerpt = mostRecentStatement?.Length > 500
                            ? mostRecentStatement[..500] + "…"
                            : mostRecentStatement ?? "(none)";
                        TracePrint.PrintMessage(
                            $"Failure near executing statement '{excerpt}' in ExecuteNonQueryWithRollbackCore: {exception}");
                        if (busyAttempt > 0)
                        {
                            OnRetryEnd?.Invoke();
                        }
                        return SqlOperationResult.Fail(
                            $"Failure near executing statement '{excerpt}'" +
                            (busyAttempt > 0 ? $" (failed after {busyAttempt} retry attempt(s), was retrying on {lastRetryReason})" : ""),
                            exception,
                            mostRecentStatement);
                    }
                    RetryDelay((busyAttempt + 1) * 250);
                }
            }
            finally
            {
                connection.Dispose();
            }
        }

        // Opens the given (not-yet-open) connection, retrying transient CANTOPEN failures
        // (OneDrive / network-share lock) with a short fixed backoff. Returns null on success,
        // or a failure result once the retry budget (5 attempts) is exhausted. `context` is a
        // short label identifying the call site, used only for logging (e.g. distinguishing an
        // initial open from a reopen forced by a READONLY retry). manageRetryNotification should
        // be false when called from inside another retry loop that already owns its own
        // OnRetryBegin/OnRetryEnd notice (e.g. the reopen-after-READONLY/IOERR path in
        // ExecuteNonQueryWithRollbackCore) - otherwise this nested loop's own Begin/End calls
        // would show a different message and then prematurely dismiss the outer notice.
        private static SqlOperationResult OpenConnectionWithRetry(SQLiteConnection connection, string context, bool manageRetryNotification = true)
        {
            for (int openAttempt = 0; ; openAttempt++)
            {
                try
                {
                    connection.Open();
                    if (openAttempt > 0)
                    {
                        AppLog.Warning($"{context}: connection opened successfully after {openAttempt} retry attempt(s) (was retrying on CANTOPEN).");
                        if (manageRetryNotification)
                        {
                            OnRetryEnd?.Invoke();
                        }
                    }
                    return null;
                }
                catch (SQLiteException ex) when (ex.ResultCode == SQLiteErrorCode.CantOpen)
                {
                    if (openAttempt == 0 && manageRetryNotification)
                    {
                        OnRetryBegin?.Invoke("Trying to access the database...", true);
                    }
                    if (openAttempt >= 4)
                    {
                        TracePrint.PrintMessage($"Unable to open database after 5 attempts: {ex}");
                        AppLog.Warning($"{context}: unable to open database file after {openAttempt + 1} attempt(s) on CANTOPEN — giving up.");
                        if (manageRetryNotification)
                        {
                            OnRetryEnd?.Invoke();
                        }
                        return SqlOperationResult.Fail($"{context}: unable to open database file (failed after {openAttempt + 1} attempt(s) on CANTOPEN)", ex);
                    }
                    AppLog.Warning($"{context}: attempt {openAttempt + 1}/5 hit CANTOPEN, retrying in 200 ms.");
                    RetryDelay(200);
                }
            }
        }
        #endregion

        #region Get Schema (Private)
        /// <summary>
        /// Get the Schema for a simple database table 'tableName' from the connected database.
        /// For each column, it can retrieve schema settings including:
        ///     Name, Type, If its the Primary Key, Constraints including its Default Value (if any) and Not Null 
        /// However other constraints that may be set in the table schema are NOT returned, including:
        ///     UNIQUE, CHECK, FOREIGN KEYS, AUTOINCREMENT 
        /// If you use those, the schema may either ignore them or return odd values. So check it!
        /// Usage example: SQLiteDataReader reader = this.GetSchema(connection, "tableName");
        /// </summary>
        /// <param name="connection">the open and valid connection to the database</param>
        /// <param name="tableName">the  name of the table</param>
        /// <returns>
        /// The schema as a SQLiteDataReader.To examine it, do a while loop over reader.Read() to read a column at a time after every read
        /// access the column's attributes, where 
        /// -reader[0] is column number (e.g., 0)
        /// -reader[1] is column name (e.g., Employee)
        /// -reader[2] is type (e.g., STRING)
        /// -reader[3] to [5] also returns values, but not yet sure what they stand for.. maybe 'Primary Key Autoincrement'?
        /// </returns>
        private static SQLiteDataReader GetSchema(SQLiteConnection connection, string tableName)
        {
            string sql = Sql.PragmaTableInfo + Sql.OpenParenthesis + tableName + Sql.CloseParenthesis; // Syntax is: PRAGMA TABLE_INFO (tableName)
            using SQLiteCommand command = new(sql, connection);
            return command.ExecuteReader();
        }

        private static List<string> GetSchemaColumnDefinitions(SQLiteConnection connection, string tableName)
        {
            using SQLiteDataReader reader = GetSchema(connection, tableName);
            List<string> columnDefinitions = [];
            while (reader.Read())
            {
                string existingColumnDefinition = string.Empty;
                for (int field = 0; field < reader.FieldCount; field++)
                {
                    switch (field)
                    {
                        case 0:  // cid (Column Index)
                            break;
                        case 1:  // name (Column Name)
                        case 2:  // type (Column type)
                            existingColumnDefinition += reader[field] + " ";
                            break;
                        case 3:  // notnull (Column has a NOT NULL constraint)
                            if (reader[field].ToString() != "0")
                            {
                                existingColumnDefinition += Sql.NotNull;
                            }
                            break;
                        case 4:  // dflt_value (Column has a default value)
                            string s = reader[field].ToString();
                            if (!string.IsNullOrEmpty(s))
                            {
                                existingColumnDefinition += Sql.Default + reader[field] + " ";
                            }
                            break;
                        case 5:  // pk (Column is part of the primary key)
                            if (reader[field].ToString() != "0")
                            {
                                existingColumnDefinition += Sql.PrimaryKey;
                            }
                            break;
                        default:
                            // This should never happen
                            // But if it does, we just ignore it
                            Debug.Print("Unknown Field: " + field);
                            break;
                    }
                }
                existingColumnDefinition = existingColumnDefinition.TrimEnd(' ');
                columnDefinitions.Add(existingColumnDefinition);
            }
            return columnDefinitions;
        }

        /// <summary>
        /// Return a list of all the column names in the  table named 'tableName' from the connected database.
        /// </summary>
        /// <param name="connection">the open and valid connection to the database</param>
        /// <param name="tableName">the name of the table</param>
        /// <returns>a list of all the column names in the  table</returns>
        private static List<string> GetSchemaColumnNamesAsList(SQLiteConnection connection, string tableName)
        {
            using SQLiteDataReader reader = GetSchema(connection, tableName);
            List<string> columnNames = [];
            while (reader.Read())
            {
                columnNames.Add(reader[1].ToString());
            }
            return columnNames;
        }

        /// <summary>
        /// Return a comma separated string of all the column names in the  table named 'tableName' from the connected database.
        /// </summary>
        /// <param name="connection">the open and valid connection to the database</param>
        /// <param name="tableName">the name of the table</param>
        /// <returns>a comma separated string of all the column names in the table</returns>
        private static string GetSchemaColumnNamesAsString(SQLiteConnection connection, string tableName)
        {
            return String.Join(", ", GetSchemaColumnNamesAsList(connection, tableName));
        }
        #endregion

        #region Copy from source table to destination table
        /// <summary>
        /// Copy all the values from the source table into the destination table using a single schema for both sides.
        /// Use this when source and destination columns have the same names — the same column list appears in both
        /// the INSERT and SELECT clauses. Contrast with CopyAllValuesBetweenTables, which uses two separate schemas
        /// and matches columns positionally, allowing columns with different names (e.g. a rename) to be mapped.
        /// Note: silently aborts if the schema table has no columns.
        /// </summary>
        private static void CopyAllValuesFromTable(SQLiteConnection connection, string schemaFromTable, string dataSourceTable, string dataDestinationTable)
        {
            string commaSeparatedColumns = GetSchemaColumnNamesAsString(connection, schemaFromTable);
            if (string.IsNullOrEmpty(commaSeparatedColumns))
            {
                //Debug.Print("In CopyAllValuesFromTable: comma separated columns is empty. Aborted");
                return;
            }
            string sql = Sql.InsertInto + dataDestinationTable + Sql.OpenParenthesis + commaSeparatedColumns + Sql.CloseParenthesis + Sql.Select + commaSeparatedColumns + Sql.From + dataSourceTable;
            using SQLiteCommand command = new(sql, connection);
            command.ExecuteNonQuery();
        }

        /// <summary>
        /// Copy all the values from the source table into the destination table using two separate schemas.
        /// The INSERT column list is derived from schemaFromDestinationTable and the SELECT column list from
        /// schemaFromSourceTable. SQLite matches them positionally, so this correctly handles cases where the
        /// source and destination have columns with different names at the same position (e.g. a column rename).
        /// Use CopyAllValuesFromTable instead when source and destination column names are identical.
        /// Note: unlike CopyAllValuesFromTable, this method has no empty-schema guard — an empty schema will
        /// produce malformed SQL and throw. This is intentional: an empty schema here indicates a genuine bug.
        /// </summary>
        private static void CopyAllValuesBetweenTables(SQLiteConnection connection, string schemaFromSourceTable, string schemaFromDestinationTable, string dataSourceTable, string dataDestinationTable)
        {
            string commaSeparatedColumnsSource = GetSchemaColumnNamesAsString(connection, schemaFromSourceTable);
            string commaSeparatedColumnsDestination = GetSchemaColumnNamesAsString(connection, schemaFromDestinationTable);
            string sql = Sql.InsertInto + dataDestinationTable + Sql.OpenParenthesis + commaSeparatedColumnsDestination + Sql.CloseParenthesis + Sql.Select + commaSeparatedColumnsSource + Sql.From + dataSourceTable;

            using SQLiteCommand command = new(sql, connection);
            command.ExecuteNonQuery();
        }
        #endregion

        #region Schema and Column Changes: Replace Schema, IsColumnInTable / Add / Delete / Rename / 

        // Unused, but may as well keep it
        // // Alter the column schema
        // New attributes are given in the attributes dictionary, where the key indicates the schema field (e.g., Column name, type, NotNull, and Default) and the value is the new value for that field
        // If a field is not specified, jsut keep the old value.  
        // ReSharper disable once UnusedMember.Global
        public SqlOperationResult SchemaRenameTable(string originalTableName, string newTableName)
        {
            // Some basic error checking to make sure we can do the operation
            if (false == TableExists(originalTableName))
            {
                return SqlOperationResult.Ok();
            }

            try
            {
                using ConnectionLease lease = OpenConnection();
                SQLiteConnection connection = lease.Connection;
                // Rename the table
                SchemaRenameTable(connection, originalTableName, newTableName);
                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Failure in SchemaRenameTable. {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail("Failure in SchemaRenameTable", exception));
            }
        }

        [MustUseReturnValue]
        public SqlOperationResult SchemaAlterTableWithNewColumnDefinitions(string sourceTable, List<SchemaColumnDefinition> columnDefinitions)
        {
            // A GUID suffix guarantees uniqueness regardless of the user's schema.
            string destTable = $"_TempTable_{Guid.NewGuid():N}";
            try
            {
                using ConnectionLease lease = OpenConnection();
                SQLiteConnection connection = lease.Connection;

                // Build the CREATE TABLE SQL inline so all steps share the same connection and transaction.
                // (Calling the public CreateTable() would open a second connection, excluding that step from the transaction.)
                string createSql = $"{Sql.CreateTable} {destTable} {Sql.OpenParenthesis} {Environment.NewLine}";
                foreach (SchemaColumnDefinition column in columnDefinitions)
                    createSql += $"{column} {Sql.Comma}{Environment.NewLine}";
                createSql = createSql.Remove(createSql.Length - Sql.Comma.Length - Environment.NewLine.Length);
                createSql += $"{Sql.CloseParenthesis} {Sql.Semicolon}";

                // PRAGMA foreign_keys is silently ignored while a transaction is open, so it must be
                // toggled off here rather than relying on DropTable's own internal toggle below: otherwise
                // foreign keys stay enabled for the DROP TABLE and cascade-delete rows in referencing tables.
                PragmaSetForeignKeys(connection, false);
                try
                {
                    using SQLiteTransaction transaction = BeginTransactionUnlessInAtomicScope(connection);
                    try
                    {
                        using (SQLiteCommand createCmd = new(createSql, connection))
                            createCmd.ExecuteNonQuery();

                        // copy the contents from the source table to the destination table
                        CopyAllValuesFromTable(connection, destTable, sourceTable, destTable);

                        // delete the source table, and rename the destination table so it is the same as the source table
                        DropTable(connection, sourceTable);
                        SchemaRenameTable(connection, destTable, sourceTable);

                        transaction?.Commit();
                    }
                    catch
                    {
                        transaction?.Rollback();
                        throw;
                    }
                }
                finally
                {
                    PragmaSetForeignKeys(connection, true);
                }

                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Failure in SchemaAlterTableWithNewColumnDefinitions. {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail("Failure in SchemaAlterTableWithNewColumnDefinitions", exception));
            }
        }

        // Return a List of strings comprising each column in the schema
        public List<string> SchemaGetColumns(string tableName)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Open the connection
                    using ConnectionLease lease = OpenConnection();
                    SQLiteConnection connection = lease.Connection;
                    using SQLiteDataReader reader = GetSchema(connection, tableName);
                    List<string> columnsList = [];
                    while (reader.Read())
                    {
                        columnsList.Add(reader[1].ToString());
                    }
                    if (attempt > 0)
                    {
                        AppLog.Warning($"SchemaGetColumns: succeeded after {attempt} retry attempt(s) (was retrying on CANTOPEN/IOERR).");
                    }
                    return columnsList;
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.CantOpen || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                    && attempt < 3)
                {
                    int delayMs = (attempt + 1) * 200;
                    TracePrint.PrintMessage($"Database unavailable in SchemaGetColumns (attempt {attempt + 1}/4), retrying in {delayMs} ms…");
                    Thread.Sleep(delayMs);
                }
                catch (Exception exception)
                {
                    ReportReadError("SchemaGetColumns", SqlOperationResult.Fail(
                        $"SQL read failure in SchemaGetColumns (table '{tableName}'): {exception.Message}" +
                        (attempt > 0 ? $" (failed after {attempt} retry attempt(s))" : ""),
                        exception));
                    return null;
                }
            }
        }


        // Return a dictionary comprising each column in the schema and its default values (if any)
        public Dictionary<string, string> SchemaGetColumnsAndDefaultValues(string tableName)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Open the connection
                    using ConnectionLease lease = OpenConnection();
                    SQLiteConnection connection = lease.Connection;
                    using SQLiteDataReader reader = GetSchema(connection, tableName);
                    Dictionary<string, string> columndefaultsDict = [];
                    while (reader.Read())
                    {
                        columndefaultsDict.Add(reader[1].ToString() ?? string.Empty, reader[4].ToString());
                    }
                    if (attempt > 0)
                    {
                        AppLog.Warning($"SchemaGetColumnsAndDefaultValues: succeeded after {attempt} retry attempt(s) (was retrying on CANTOPEN/IOERR).");
                    }
                    return columndefaultsDict;
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.CantOpen || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                    && attempt < 3)
                {
                    int delayMs = (attempt + 1) * 200;
                    TracePrint.PrintMessage($"Database unavailable in SchemaGetColumnsAndDefaultValues (attempt {attempt + 1}/4), retrying in {delayMs} ms…");
                    Thread.Sleep(delayMs);
                }
                catch (Exception exception)
                {
                    ReportReadError("SchemaGetColumnsAndDefaultValues", SqlOperationResult.Fail(
                        $"SQL read failure in SchemaGetColumnsAndDefaultValues (table '{tableName}'): {exception.Message}" +
                        (attempt > 0 ? $" (failed after {attempt} retry attempt(s))" : ""),
                        exception));
                    return null;
                }
            }
        }

        public bool SchemaIsColumnInTable(string sourceTable, string currentColumnName)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using ConnectionLease lease = OpenConnection();
                    SQLiteConnection connection = lease.Connection;
                    List<string> currentColumnNames = GetSchemaColumnNamesAsList(connection, sourceTable);
                    if (attempt > 0)
                    {
                        AppLog.Warning($"SchemaIsColumnInTable: succeeded after {attempt} retry attempt(s) (was retrying on CANTOPEN/IOERR).");
                    }
                    return currentColumnNames.Contains(currentColumnName);
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.CantOpen || sqliteEx.ResultCode == SQLiteErrorCode.IoErr)
                    && attempt < 3)
                {
                    int delayMs = (attempt + 1) * 200;
                    TracePrint.PrintMessage($"Database unavailable in SchemaIsColumnInTable (attempt {attempt + 1}/4), retrying in {delayMs} ms…");
                    Thread.Sleep(delayMs);
                }
                catch (Exception exception)
                {
                    ReportReadError("SchemaIsColumnInTable", SqlOperationResult.Fail(
                        $"SQL read failure in SchemaIsColumnInTable (table '{sourceTable}', column '{currentColumnName}'): {exception.Message}" +
                        (attempt > 0 ? $" (failed after {attempt} retry attempt(s))" : ""),
                        exception));
                    return false;
                }
            }
        }

        // This method will create a column in a table of type TEXT, where it is added to its end
        // It assumes that the value, if not empty, should be treated as the default value for that column
        [MustUseReturnValue]
        public SqlOperationResult SchemaAddColumnToEndOfTable(string tableName, SchemaColumnDefinition columnDefinition)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnDefinition, nameof(columnDefinition));

            return ExecuteNonQueryWithRollback(Sql.AlterTable + tableName + Sql.AddColumn + columnDefinition);
        }

        /// <summary>
        /// Add a column to the table named sourceTable at position columnNumber using the provided columnDefinition
        /// The value in columnDefinition is assumed to be the desired default value
        /// </summary>
        // ReSharper disable once UnusedMember.Global
        public SqlOperationResult SchemaAddColumnToTable(string tableName, int columnNumber, SchemaColumnDefinition columnDefinition)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnDefinition, nameof(columnDefinition));

            try
            {
                using ConnectionLease lease = OpenConnection();
                SQLiteConnection connection = lease.Connection;

                // Some basic error checking to make sure we can do the operation
                List<string> columnNames = GetSchemaColumnNamesAsList(connection, tableName);

                // Check if a column named Name already exists in the source Table. If so, abort as we cannot add duplicate column names
                if (columnNames.Contains(columnDefinition.Name))
                {
                    throw new ArgumentException(
                        $"Column '{columnDefinition.Name}' is already present in table '{tableName}'.", nameof(columnDefinition));
                }

                // If columnNumber would result in the column being inserted at the end of the table, then use the more efficient method to do so.
                if (columnNumber >= columnNames.Count)
                {
                    SchemaAddColumnToEndOfTable(connection, tableName, columnDefinition.ToString());
                    return SqlOperationResult.Ok();
                }

                // We need to add a column elsewhere than the end. This requires us to
                // create a new schema, create a new table from that schema, copy data over to it, remove the old table
                // and rename the new table to the name of the old one.

                // Get a schema definition identical to the schema in the existing table,
                // but with a new column definition of type TEXT added at the given position, where the value is assumed to be the default value
                string newSchema = SchemaInsertColumn(connection, tableName, columnNumber, columnDefinition);

                // A GUID suffix guarantees the temp name is unique.
                string destTable = $"{tableName}_NEW_{Guid.NewGuid():N}";
                string sql = Sql.CreateTable + destTable + Sql.OpenParenthesis + newSchema + Sql.CloseParenthesis;
                //#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
                using (SQLiteCommand command = new(sql, connection))
                {
                    command.ExecuteNonQuery();
                }
                //#pragma warning restore CA2100 // Review SQL queries for security vulnerabilities
                // Copy the old table's contents to the new table
                CopyAllValuesFromTable(connection, tableName, tableName, destTable);

                // Now drop the source table and rename the destination table to that of the source table
                DropTable(connection, tableName);

                // Rename the table
                SchemaRenameTable(connection, destTable, tableName);
                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Failure in SchemaAddColumnToTable. {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail("Failure in SchemaAddColumnToTable", exception));
            }
        }

        [MustUseReturnValue]
        public SqlOperationResult SchemaDeleteColumn(string sourceTable, string columnName)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnName, nameof(columnName));

            try
            {
                using ConnectionLease lease = OpenConnection();
                SQLiteConnection connection = lease.Connection;
                // Some basic error checking to make sure we can do the operation
                if (string.IsNullOrEmpty(columnName.Trim()))
                {
                    return SqlOperationResult.Ok(); // The provided column name is empty — nothing to delete
                }
                List<string> columnNames = GetSchemaColumnNamesAsList(connection, sourceTable);
                if (!columnNames.Contains(columnName))
                {
                    return SqlOperationResult.Ok(); // Column doesn't exist — nothing to delete
                }

                // Get a schema definition identical to the schema in the existing table,
                // but with the column named columnName deleted from it
                string newSchema = SchemaRemoveColumn(connection, sourceTable, columnName);

                // Guarantees that the table name is unique
                string destTable = $"{sourceTable}_NEW_{Guid.NewGuid():N}";
                string sql = Sql.CreateTable + destTable + Sql.OpenParenthesis + newSchema + Sql.CloseParenthesis;

                // PRAGMA foreign_keys is silently ignored while a transaction is open, so it must be
                // toggled off here rather than relying on DropTable's own internal toggle below: otherwise
                // foreign keys stay enabled for the DROP TABLE and cascade-delete rows in referencing tables.
                PragmaSetForeignKeys(connection, false);
                try
                {
                    using SQLiteTransaction transaction = BeginTransactionUnlessInAtomicScope(connection);
                    try
                    {
                        using (SQLiteCommand command = new(sql, connection))
                            command.ExecuteNonQuery();

                        // Copy the old table's contents to the new table
                        CopyAllValuesFromTable(connection, destTable, sourceTable, destTable);

                        // Now drop the source table and rename the destination table to that of the source table
                        DropTable(connection, sourceTable);

                        // Rename the table
                        SchemaRenameTable(connection, destTable, sourceTable);

                        transaction?.Commit();
                    }
                    catch
                    {
                        transaction?.Rollback();
                        throw;
                    }
                }
                finally
                {
                    PragmaSetForeignKeys(connection, true);
                }

                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Failure in SchemaDeleteColumn. {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail("Failure in SchemaDeleteColumn", exception));
            }
        }

        // Rename a column in a table. This is just a simpler form of SchemaAlterColumn
        [MustUseReturnValue]
        public SqlOperationResult SchemaRenameColumn(string sourceTable, string currentColumnName, string newColumnName)
        {
            Dictionary<SchemaAttributesEnum, string> attributes = new()
            {
                { SchemaAttributesEnum.Name, newColumnName }
            };
            return SchemaAlterColumn(sourceTable, currentColumnName, attributes);
        }

        // Alter the column schema
        // New attributes are given in the attributes dictionary, where the key indicates the schema field (e.g., Column name, type, NotNull, and Default) and the value is the new value for that field
        // If a field is not specified, jsut keep the old value.
        [MustUseReturnValue]
        public SqlOperationResult SchemaAlterColumn(string sourceTable, string currentColumnName, Dictionary<SchemaAttributesEnum, string> attributes)
        {
            // Pre-condition: empty column name is a programming error, not a runtime SQL failure
            if (string.IsNullOrWhiteSpace(currentColumnName))
            {
                throw new ArgumentOutOfRangeException(nameof(currentColumnName));
            }
            if (attributes.Count == 0)
            {
                // Nothing to change
                return SqlOperationResult.Ok();
            }
            try
            {
                string newColumnName = string.Empty;
                if (attributes.TryGetValue(SchemaAttributesEnum.Name, out string key))
                {
                    newColumnName = key.Trim();
                }

                using ConnectionLease lease = OpenConnection();
                SQLiteConnection connection = lease.Connection;
                List<string> currentColumnNames = GetSchemaColumnNamesAsList(connection, sourceTable);
                if (currentColumnNames.Contains(currentColumnName) == false)
                {
                    throw new ArgumentException($"No column named '{currentColumnName}' exists to rename.", nameof(currentColumnName));
                }
                if (false == string.IsNullOrEmpty(newColumnName) && currentColumnNames.Contains(newColumnName))
                {
                    // If its a name change, we have to ensure that name is valid and that it doesn't already exist
                    throw new ArgumentException($"Column '{newColumnName}' is already in use.");
                }
                string newSchema = SchemaCloneButAlterColumn(connection, sourceTable, currentColumnName, attributes);

                // Guarantees that the table name is unique
                string destTable = $"{sourceTable}_NEW_{Guid.NewGuid():N}";
                string sql = Sql.CreateTable + destTable + Sql.OpenParenthesis + newSchema + Sql.CloseParenthesis;

                // PRAGMA foreign_keys is silently ignored while a transaction is open, so it must be
                // toggled off here rather than relying on DropTable's own internal toggle below: otherwise
                // foreign keys stay enabled for the DROP TABLE and cascade-delete rows in referencing tables
                // (e.g., renaming a DataTable column would delete every row in Detections and Classifications).
                PragmaSetForeignKeys(connection, false);
                try
                {
                    using SQLiteTransaction transaction = BeginTransactionUnlessInAtomicScope(connection);
                    try
                    {
                        using (SQLiteCommand command = new(sql, connection))
                            command.ExecuteNonQuery();

                        // Copy the old table's contents to the new table
                        CopyAllValuesBetweenTables(connection, sourceTable, destTable, sourceTable, destTable);

                        // Now drop the source table and rename the destination table to that of the source table
                        DropTable(connection, sourceTable);

                        // Rename the table
                        SchemaRenameTable(connection, destTable, sourceTable);

                        transaction?.Commit();
                    }
                    catch
                    {
                        transaction?.Rollback();
                        throw;
                    }
                }
                finally
                {
                    PragmaSetForeignKeys(connection, true);
                }

                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Failure in SchemaAlterColumn. {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail("Failure in SchemaAlterColumn", exception));
            }
        }

        /// <summary>
        /// Create a schema cloned from tableName, except with the column definition for columnName deleted
        /// </summary>
        private static string SchemaCloneButAlterColumn(SQLiteConnection connection, string tableName, string existingColumnName, Dictionary<SchemaAttributesEnum, string> attributes)
        {
            string newSchema = string.Empty;
            using (SQLiteDataReader reader = GetSchema(connection, tableName))
            {
                string currentColumnName = string.Empty;
                while (reader.Read())
                {
                    string existingColumnDefinition = string.Empty;

                    // Copy the existing column definition unless its the column named columnNam
                    for (int field = 0; field < reader.FieldCount; field++)
                    {
                        switch (field)
                        {
                            case 0:  // cid (Column Index)
                                break;
                            case 1:  // name (Column Name)
                                     // Rename the column if needed
                                currentColumnName = reader[field].ToString();
                                existingColumnDefinition += (currentColumnName == existingColumnName && attributes.TryGetValue(SchemaAttributesEnum.Name, out var attribute))
                                    ? attribute
                                    : reader[field].ToString();
                                existingColumnDefinition += " ";
                                break;
                            case 2:  // type (Column type)
                                existingColumnDefinition += (currentColumnName == existingColumnName && attributes.TryGetValue(SchemaAttributesEnum.Type, out var attribute1))
                                    ? attribute1
                                    : reader[field].ToString();
                                existingColumnDefinition += " ";
                                break;
                            case 3:  // notnull (Column has a NOT NULL constraint)
                                if (currentColumnName == existingColumnName && attributes.TryGetValue(SchemaAttributesEnum.NotNull, out var attribute2))
                                {
                                    existingColumnDefinition += attribute2;
                                }
                                else if (reader[field].ToString() != "0")
                                {
                                    existingColumnDefinition += Sql.NotNull;
                                }
                                existingColumnDefinition += " ";
                                break;
                            case 4:  // dflt_value (Column has a default value)
                                if (currentColumnName == existingColumnName && attributes.TryGetValue(SchemaAttributesEnum.Default, out var attribute3))
                                {
                                    existingColumnDefinition += Sql.Default + Sql.Quote(attribute3);
                                }
                                else if (false == string.IsNullOrEmpty(reader[field].ToString()))
                                {
                                    // Note that the default is already quoted, so we should not quote it again
                                    existingColumnDefinition += Sql.Default + reader[field] + " ";
                                }
                                existingColumnDefinition += " ";
                                break;
                            case 5:  // pk (Column is part of the primary key)
                                if (reader[field].ToString() != "0")
                                {
                                    existingColumnDefinition += Sql.PrimaryKey;
                                }
                                break;
                            default:
                                Debug.Print(field.ToString());
                                break;
                        }
                    }
                    existingColumnDefinition = existingColumnDefinition.TrimEnd(' ');
                    newSchema += existingColumnDefinition + ", ";
                }
            }
            newSchema = newSchema.TrimEnd(',', ' '); // remove last comma
            return newSchema;
        }
        private static void SchemaAddColumnToEndOfTable(SQLiteConnection connection, string tableName, string columnDefinition)
        {
            string sql = Sql.AlterTable + tableName + Sql.AddColumn + columnDefinition;
            using SQLiteCommand command = new(sql, connection);
            command.ExecuteNonQuery();
        }
        /// <summary>
        /// Add a column definition into the provided schema at the given column location
        /// </summary>
        private static string SchemaInsertColumn(SQLiteConnection connection, string tableName, int newColumnNumber, SchemaColumnDefinition newColumn)
        {
            List<string> columnDefinitions = GetSchemaColumnDefinitions(connection, tableName);
            columnDefinitions.Insert(newColumnNumber, newColumn.ToString());
            return String.Join(", ", columnDefinitions);
        }

        /// <summary>
        /// Create a schema cloned from tableName, except with the column definition for columnName deleted
        /// </summary>
        private static string SchemaRemoveColumn(SQLiteConnection connection, string tableName, string columnName)
        {
            List<string> columnDefinitions = GetSchemaColumnDefinitions(connection, tableName);
            int columnToRemove = -1;
            int columnDefinitionsCount = columnDefinitions.Count;
            for (int column = 0; column < columnDefinitionsCount; ++column)
            {
                string columnDefinition = columnDefinitions[column];
                // Extract the exact column name from the definition
                string definitionColumnName = columnDefinition.Trim().Split()[0];
                if (definitionColumnName == columnName)
                {
                    columnToRemove = column;
                    break;
                }
            }
            if (columnToRemove == -1)
            {
                throw new ArgumentOutOfRangeException($"Column '{columnName}' not found in table '{tableName}'.");
            }

            columnDefinitions.RemoveAt(columnToRemove);
            return String.Join(", ", columnDefinitions);
        }

        /// <summary>
        /// Rename the database table named 'tableName' to 'new_tableName'  
        /// </summary>
        /// <param name="connection">the open and valid connection to the database</param>
        /// <param name="tableName">the current name of the existing table</param> 
        /// <param name="newTableName">the new name of the table</param> 
        private static void SchemaRenameTable(SQLiteConnection connection, string tableName, string newTableName)
        {
            string sql = Sql.AlterTable + tableName + Sql.RenameTo + newTableName;
            using SQLiteCommand command = new(sql, connection);
            command.ExecuteNonQuery();
        }
        #endregion

        #region Drop Table / Vacuum
        /// <summary>
        /// Drop the database table 'tableName' from the connected database.
        /// </summary>
        public SqlOperationResult DropTable(string tableName)
        {
            try
            {
                using ConnectionLease lease = OpenConnection();
                SQLiteConnection connection = lease.Connection;
                DropTable(connection, tableName);
                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Failure in DropTable for table '{tableName}'. {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail($"Failure dropping table '{tableName}'", exception));
            }
        }
        private static void DropTable(SQLiteConnection connection, string tableName)
        {
            // Turn foreign keys off, do the operaton, then turn it backon. 
            // This is because if we drop a table that has foreign keys in it, we need to make sure foreign keys are off
            // as otherwise it will delete the foreign key table contents.
            PragmaSetForeignKeys(connection, false);

            // Drop the table
            string sql = Sql.DropTable + Sql.IfExists + tableName;
            using (SQLiteCommand command = new(sql, connection))
            {
                command.ExecuteNonQuery();
            }

            PragmaSetForeignKeys(connection, true);
        }

        /// <summary>
        /// Vacuum the connected database.
        /// </summary>
        public SqlOperationResult Vacuum()
        {
            try
            {
                using ConnectionLease lease = OpenConnection();
                SQLiteConnection connection = lease.Connection;
                using SQLiteCommand command = new(Sql.Vacuum, connection);
                command.ExecuteNonQuery();
                return SqlOperationResult.Ok();
            }
            catch (Exception exception)
            {
                TracePrint.PrintMessage($"Failure in Vacuum. {exception}");
                return RecordFailureInAtomicScope(SqlOperationResult.Fail("Failure in Vacuum", exception));
            }
        }
        #endregion

        #region Utilities
        // Open the SQLite connection
        // Note that the 2nd argument is ParseViaFramework. This is included to resolve an issue that occurs
        // when users try to open a network file on some VPNs, eg., Cisco VPN and perhaps other network file systems
        // Its an obscur bug and solution reported by others: sqlite doesn't really document that argument very well. But it seems to fix it.
        public static SQLiteConnection GetNewSqliteConnection(string connectionString)
        {
            SQLiteConnection connection = new(connectionString, true);
            connection.StateChange += Connection_StateChange;
            return connection;
        }
        #endregion

        #region Statement tracing (SQLite Console)
        // Set by the SQLite Console while it is visible, to receive each SQL statement as it is executed (on the executing thread).
        // While it is null, connections aren't traced, so tracing costs nothing.
        public static Action<string> StatementExecuted { get; set; }

        // SQLite only traces a connection that is open, and a trace handler must be re-added each time the connection is reopened,
        // so the handler is (re)attached whenever a connection opens, if the console wants statements
        private static void Connection_StateChange(object sender, StateChangeEventArgs e)
        {
            if (sender is not SQLiteConnection connection)
            {
                return;
            }
            connection.Trace -= Connection_Trace;
            if (e.CurrentState == ConnectionState.Open && StatementExecuted != null)
            {
                connection.Trace += Connection_Trace;
            }
        }

        private static void Connection_Trace(object sender, TraceEventArgs e)
        {
            StatementExecuted?.Invoke(e.Statement);
        }
        #endregion

        #region Table Exists (and also its not empty)
        public bool TableExists(string tableName)
        {
            string query = Sql.SelectNameFromSqliteMasterWhereTypeEqualTableAndNameEquals + Sql.Quote(tableName) + Sql.Semicolon;
            using DataTable datatable = GetDataTableFromSelect(query);
            bool rowsExist = datatable.Rows.Count != 0;
            return rowsExist;
        }

        public bool TableExistsAndNotEmpty(string tableName)
        {
            string query = Sql.SelectNameFromSqliteMasterWhereTypeEqualTableAndNameEquals + Sql.Quote(tableName) + Sql.Semicolon;
            using DataTable datatable = GetDataTableFromSelect(query);
            if (datatable.Rows.Count == 0)
            {
                // The table does not exists
                return false;
            }

            return TableHasContent(tableName);
        }
        #endregion

        #region Rows Exist
        // Return true iff the table exists, but is empty
        public bool TableHasContent(string tableName)
        {
            string query = $"{Sql.SelectCountStarFrom} {tableName} {Sql.LimitOne}";
            // If > 0 elements, then it both exists and has content so return true otherwise false
            return ScalarGetScalarFromSelectAsInt(query) != 0;
        }
        #endregion

        #region Pragmas
        // PRAGMA Quick_Check
        // Checks for database integrity. Note that if it is really corrupt, it will generate an internal exception that is corrupt.
        // Also note that a zero-length database file will pass this test, so you need to do a further check i.e. to see if a particular table is in the database.
        // Returns Busy (rather than Corrupt) if another program kept the database locked until the retries ran out, so the caller
        // can tell the user it's in use rather than that it may be corrupt.
        // token (optional): cancelling it interrupts the check (safe, as it only reads), which then returns Cancelled, never Corrupt or Busy.
        // The check can take a long time on large files and slow drives, as it reads the whole file.
        public QuickCheckResultEnum PragmaQuickCheck(CancellationToken token = default)
        {
            for (int attempt = 0; ; attempt++)
            {
                if (token.IsCancellationRequested)
                {
                    if (attempt > 0)
                    {
                        OnRetryEnd?.Invoke();
                    }
                    return QuickCheckResultEnum.Cancelled;
                }
                try
                {
                    using DataTable dataTable = new();
                    // Open the connection
                    using ConnectionLease lease = OpenConnection();
                    SQLiteConnection connection = lease.Connection;
                    using SQLiteCommand command = new(connection);
                    command.CommandText = Sql.PragmaQuickCheck;
                    // Interrupt through the connection (sqlite3_interrupt): SQLiteCommand.Cancel() only acts once ExecuteReader has
                    // returned a reader, but the whole check runs inside ExecuteReader's first step, so it would arrive too late.
                    // Only on a connection of its own: inside an atomic update the connection is shared, and an interrupt would hit the update.
                    CancellationToken interruptToken = IsInAtomicScopeOfThisDatabase(out _) ? CancellationToken.None : token;
                    // ReSharper disable once AccessToDisposedClosure
                    using (interruptToken.Register(() => connection.Cancel()))
                    {
                        // SQLite ignores an interrupt made before the statement starts, so a cancellation made while the connection
                        // was opening must be caught here (it goes to the cancellation handler below)
                        token.ThrowIfCancellationRequested();
                        using SQLiteDataReader reader = command.ExecuteReader();
                        dataTable.Columns.CollectionChanged += DataTableColumns_Changed;
                        dataTable.Load(reader);
                    }
                    if (attempt > 0)
                    {
                        AppLog.Warning($"PragmaQuickCheck: succeeded after {attempt} retry attempt(s) due to transient database contention (busy/locked or temporarily unavailable).");
                        OnRetryEnd?.Invoke();
                    }
                    if (token.IsCancellationRequested)
                    {
                        // Interrupted: what was read may be incomplete, so it says nothing about the file
                        return QuickCheckResultEnum.Cancelled;
                    }
                    if (dataTable.Rows.Count == 1 && String.Equals((string)dataTable.Rows[0].ItemArray[0], Sql.Ok, StringComparison.OrdinalIgnoreCase))
                    {
                        return QuickCheckResultEnum.Ok;
                    }

                    return QuickCheckResultEnum.Corrupt;
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    // Interrupted by the cancellation (SQLite reports it as an error): not a problem with the file
                    if (attempt > 0)
                    {
                        OnRetryEnd?.Invoke();
                    }
                    return QuickCheckResultEnum.Cancelled;
                }
                catch (SQLiteException sqliteEx) when (
                    (sqliteEx.ResultCode == SQLiteErrorCode.Busy || sqliteEx.ResultCode == SQLiteErrorCode.Locked)
                    && attempt < 4)
                {
                    // Transient lock — short, UI-safe retry budget matching the read-path
                    // pattern (finding #1). Narrowly scoped to Busy/Locked only: any other
                    // SQLiteException (e.g. genuine corruption) must fall through to the
                    // generic catch below without retrying, so a real corrupt-file diagnosis
                    // isn't delayed by a multi-second wait that can't possibly help it.
                    int delayMs = (attempt + 1) * 250;
                    if (attempt == 0)
                    {
                        // Not cursor-attached: this runs at database-open time, not tied to a
                        // specific on-screen action the user just took.
                        OnRetryBegin?.Invoke("Trying to check the database...", false);
                    }
                    TracePrint.PrintMessage($"Database busy/locked in PragmaQuickCheck (attempt {attempt + 1}/5), retrying in {delayMs} ms…");
                    AppLog.Warning($"PragmaQuickCheck: attempt {attempt + 1}/5 hit {sqliteEx.ResultCode}, retrying in {delayMs} ms.");
                    RetryDelay(delayMs);
                }
                catch (SQLiteException sqliteEx) when (sqliteEx.ResultCode == SQLiteErrorCode.Busy || sqliteEx.ResultCode == SQLiteErrorCode.Locked)
                {
                    // Retries exhausted while still transiently locked — this is contention,
                    // not corruption. Log it as such so it's diagnosable, rather than silently
                    // reading to the caller as "the file is corrupt."
                    AppLog.Warning($"PragmaQuickCheck: database remained busy/locked after {attempt} retry attempt(s) (not corrupt).", sqliteEx);
                    OnRetryEnd?.Invoke();
                    return QuickCheckResultEnum.Busy;
                }
                catch (Exception exception)
                {
                    // Any other exception — including a non-Busy/Locked SQLiteException, e.g.
                    // genuine corruption — is not retried and is logged as a real integrity
                    // problem, not contention.
                    AppLog.Warning(
                        "PragmaQuickCheck: failed (may indicate a corrupt database)." +
                        (attempt > 0 ? $" ({attempt} retry attempt(s) occurred first.)" : ""),
                        exception);
                    if (attempt > 0)
                    {
                        OnRetryEnd?.Invoke();
                    }
                    return QuickCheckResultEnum.Corrupt;
                }
            }
        }

        // PRAGMA Turn foreign keys on or off. 
        // For example, if we drop a table that has foreign keys in it, we need to make sure foreign keys are off
        // as otherwise it will delete the foreign key table contents.
        private static void PragmaSetForeignKeys(SQLiteConnection connection, bool state)
        {
            // Syntax is: PRAGMA foreign_keys = OFF;
            // Syntax is: PRAGMA foreign_keys = On;
            string sql = "PRAGMA foreign_keys = ";
            sql += state ? "ON;" : "Off;";
            using SQLiteCommand command = new(sql, connection);
            command.ExecuteNonQuery();
        }

        // PRAGMA Defer foreign keys. 
#pragma warning disable IDE0051 // Remove unused private members
        // ReSharper disable once UnusedMember.Local
        private static void PragmaSetDeferForeignKeys(SQLiteConnection connection, bool state)
        {
            // Syntax is: defer_foreign_keys = 1; True
            //            defer_foreign_keys = 0; False
            string sql = "PRAGMA defer_foreign_keys = ";
            sql += state ? "1;" : "0;";
            using SQLiteCommand command = new(sql, connection);
            command.ExecuteNonQuery();
        }


#pragma warning restore IDE0051 // Remove unused private members
        #endregion

        #region Query string Helpers
        // Build a WHERE clause by collapsing contiguous IDs into BETWEEN ranges
        // and collecting isolated IDs into an IN list.
        // For example: (assuming IDColumnName is Id
        // Id BETWEEN 237 AND 240 OR Id BETWEEN 253 AND 255 OR Id IN (244,248)
        // Handles edge cases,
        // e.g., if no continguous IDs exist, only the In clause is used
        //       if all are contiguos, only the Between clause is used
        public static string BuildWhereListofIds(string IDColumnName, List<long> listOfIDs)
        {
            List<long> sorted = [.. listOfIDs.OrderBy(id => id)];
            if (sorted.Count == 0)
            {
                return string.Empty;
            }

            // Build WHERE clause by collapsing contiguous IDs into BETWEEN ranges
            // and collecting isolated IDs into an IN list.
            List<string> conditions = [];
            List<long> singles = [];

            int i = 0;
            while (i < sorted.Count)
            {
                long rangeStart = sorted[i];
                long rangeEnd = rangeStart;
                while (i + 1 < sorted.Count && sorted[i + 1] == sorted[i] + 1)
                {
                    i++;
                    rangeEnd = sorted[i];
                }

                if (rangeEnd > rangeStart)
                {
                    conditions.Add($"{IDColumnName} BETWEEN {rangeStart} AND {rangeEnd}");
                }
                else
                {
                    singles.Add(rangeStart);
                }
                i++;
            }

            if (singles.Count == 1)
            {
                conditions.Add($"{IDColumnName}{Sql.Equal}{singles[0]}");
            }
            else if (singles.Count > 1)
            {
                conditions.Add($"{IDColumnName} IN ({string.Join(",", singles)})");
            }

            return $"{string.Join(" OR ", conditions)}";
        }

        // Chunked variant of BuildWhereListofIds for use when the full list may produce a WHERE
        // clause too large for SQLite's expression tree depth limit (~1000 nodes).
        // Works on a pre-sorted list and processes IDs starting at startIndex, emitting at most
        // maxClauses OR-joined conditions. Each BETWEEN range and each isolated Id = x counts as
        // one clause, so the expression tree cost is exactly conditions.Count OR-nodes deep.
        // Sets nextIndex to the first unprocessed position (== sortedIDs.Count when all done).
        public static string BuildWhereListofIds(string IDColumnName, List<long> sortedIDs, int startIndex, int maxClauses, out int nextIndex)
        {
            List<string> conditions = [];
            int i = startIndex;

            while (i < sortedIDs.Count && conditions.Count < maxClauses)
            {
                long rangeStart = sortedIDs[i];
                long rangeEnd = rangeStart;
                while (i + 1 < sortedIDs.Count && sortedIDs[i + 1] == sortedIDs[i] + 1)
                {
                    i++;
                    rangeEnd = sortedIDs[i];
                }

                conditions.Add(rangeEnd > rangeStart
                    ? $"{IDColumnName}{Sql.Between}{rangeStart}{Sql.And}{rangeEnd}"
                    : $"{IDColumnName}{Sql.Equal}{rangeStart}");
                i++;
            }

            nextIndex = i;
            return string.Join(" OR ", conditions);
        }
        #endregion
    }
}