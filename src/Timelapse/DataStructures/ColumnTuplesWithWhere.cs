using System.Collections.Generic;
using Timelapse.Constant;
using Timelapse.Util;

namespace Timelapse.DataStructures
{
    /// <summary>
    /// A tuple comprising:
    /// - a list of ColumnTuples 
    /// - a string indicating where to apply the updates contained in the tuples
    /// For example, if we were doing an update, a columnTuplesWithWhere could be
    /// UPDATE table_name SET 
    /// colname1 = value1, 
    /// colname2 = value2,
    /// ...
    /// colnameN = valueN
    /// WHERE
    /// condition e.g., ID=1;
    /// </summary>
    public class ColumnTuplesWithWhere
    {
        #region Public Properties
        public List<ColumnTuple> Columns { get; }
        public string Where { get; private set; }

        // The rows the Where selects, when it selects them by ID, or by File (and RelativePath), so that an undoable update
        // can find the rows it changes (see FileDatabase.UndoResolveRows). Otherwise WhereId and WhereFile are both null.
        public long? WhereId { get; private set; }
        public string WhereFile { get; private set; }
        public string WhereRelativePath { get; private set; } // null if the Where matches on File alone
        #endregion

        #region Constructors
        public ColumnTuplesWithWhere()
        {
            Columns = [];
        }

        public ColumnTuplesWithWhere(List<ColumnTuple> columns)
        {
            Columns = columns;
        }

        public ColumnTuplesWithWhere(List<ColumnTuple> columns, long id)
            : this(columns)
        {
            SetWhere(id);
        }

        public ColumnTuplesWithWhere(List<ColumnTuple> columns, ColumnTuple tuple)
            : this(columns)
        {
            SetWhere(tuple);
        }

        public ColumnTuplesWithWhere(ColumnTuple column, string field)
        {
            SetWhere(column, field);
            Columns = [column];
        }

        public ColumnTuplesWithWhere(ColumnTuple column, string field, bool useNotEqualCondition)
        {
            if (useNotEqualCondition)
            {
                SetWhereNotEquals(column, field);
            }
            else
            {
                SetWhere(column, field);
            }
            Columns = [column];
        }
        #endregion

        #region Public Methods - SetWhere, SetWhereNotEqualsvarious forms
        // Long: ID = Long
        public void SetWhere(long id)
        {
            Where = DatabaseColumn.ID + Sql.Equal + id;
            SetWhereRows(id, null, null);
        }

        // ColumnTuple: columnName = Value
        public void SetWhere(ColumnTuple columnTuple)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnTuple, nameof(columnTuple));
            Where = $"{columnTuple.Name}{Sql.Equal}{Sql.Quote(columnTuple.Value)}";
            SetWhereRows(null, null, null);
        }

        // ColumnTuple: columnName = field
        public void SetWhere(ColumnTuple columnTuple, string field)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnTuple, nameof(columnTuple));

            Where = $"{columnTuple.Name}{Sql.Equal}{Sql.Quote(field)}";
            SetWhereRows(null, null, null);
        }

        // FILE = file AND RELATIVEPATH = relativePath
        public void SetWhere(string relativePath, string file)
        {
            Where = $"{DatabaseColumn.File}{Sql.Equal}{Sql.Quote(file)}";
            Where += $"{Sql.And}{DatabaseColumn.RelativePath}{Sql.Equal}{Sql.Quote(relativePath)}";
            SetWhereRows(null, file, relativePath);
        }

        // FILE = file
        public void SetWhere(string file)
        {
            Where = $"{DatabaseColumn.File}{Sql.Equal}{Sql.Quote(file)}";
            SetWhereRows(null, file, null);
        }

        // ColumnTuple: columnName <> field
        public void SetWhereNotEquals(ColumnTuple columnTuple, string field)
        {
            // Check the arguments for null
            ThrowIf.IsNullArgument(columnTuple, nameof(columnTuple));

            Where = $"{columnTuple.Name}{Sql.NotEqual}{Sql.Quote(field)}";
            SetWhereRows(null, null, null);
        }

        private void SetWhereRows(long? id, string file, string relativePath)
        {
            WhereId = id;
            WhereFile = file;
            WhereRelativePath = relativePath;
        }
        #endregion
    }
}
