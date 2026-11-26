namespace Timelapse.Undo
{
    /// <summary>
    /// Asks a multi-file update to record itself in the undo history, under the given step name.
    /// If MergeWithSameFiles is true, consecutive updates of the same field of the same set of files merge into one step
    /// (e.g., typing a word while several files are selected in the Overview). Otherwise each update is its own step.
    /// </summary>
    public sealed record UndoRequest(string Name, bool MergeWithSameFiles = false);
}
