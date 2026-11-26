namespace Timelapse.Undo
{
    /// <summary>
    /// One data field of one file changed by an edit: the file's ID, the field's data label,
    /// and the field's database string before (OldValue) and after (NewValue) the edit.
    /// It is a small struct (four 8-byte fields) because a bulk edit can record millions of them.
    /// The strings are references to strings that already exist (e.g., in the in-memory file table),
    /// so recording a change doesn't copy them.
    /// </summary>
    public readonly struct CellChange(long id, string dataLabel, string oldValue, string newValue)
    {
        public long Id { get; } = id;
        public string DataLabel { get; } = dataLabel;
        public string OldValue { get; } = oldValue;
        public string NewValue { get; } = newValue;

        public bool IsNoChange => string.Equals(OldValue, NewValue, System.StringComparison.Ordinal);

        public CellChange WithNewValue(string newValue)
        {
            return new(Id, DataLabel, OldValue, newValue);
        }
    }
}
