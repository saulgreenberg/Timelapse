namespace Timelapse.Undo
{
    /// <summary>
    /// A file that an undoable action created on disk (e.g., the image saved by Extract video frame), or deleted (moved into the image set's
    /// DeletedFiles folder). Path is where the file is when it is in use, and SetAsidePath where it is in the DeletedFiles folder.
    /// FileId is the ID of the file's record, if known (-1 otherwise), so the image cache can release the file before it is moved.
    /// </summary>
    public sealed record FileSetAside(string Path, string SetAsidePath, long FileId = -1);
}
