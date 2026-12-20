using System.Diagnostics;
using System.Linq;
using Timelapse.Constant;
using Timelapse.DataTables;
using Timelapse.Enums;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Feedback in the Overview about which files the data entry fields are for (see ThumbnailGridVirtualized.FileTableStartIndex):
    // - the Image data title has a highlighted addition while in the Overview: '◉ top-left thumbnail' (orange, like the home thumbnail's
    //   outline) while none are checked, or '✓ N checked thumbnails' (light blue, like checked thumbnails). The title layout in
    //   TimelapseWindow.xaml shows the Image data pane content's Tag, highlighted, when it's set.
    // - when navigation (arrow keys, the FilePlayer) or scrolling leaves the checked thumbnails where they are, a brief notice by the cursor
    //   says so: whenever it starts after a pause of OverviewNavigationGapMilliseconds or more (so slow reviews are reminded too), but not on
    //   each step while the FilePlayer keeps playing (at a slow speed its steps can be further apart than that)
    public partial class TimelapseWindow
    {
        #region Private variables
        // Navigation counts as a new one (so the notice is shown again) after this long without a navigation step
        private const int OverviewNavigationGapMilliseconds = 1500;

        private readonly Stopwatch overviewSinceLastNavigation = new();

        // Counts FilePlayer starts (see FilePlayer_Play), so steps of the same playback aren't taken as new navigations
        private int filePlayerPlaybackNumber;

        // The FilePlayer playback the last navigation step was part of, or -1 if it wasn't from the FilePlayer playing
        private int overviewLastNavigationPlayback = -1;
        #endregion

        #region Title and notice
        // The Image data title's addition while the fields show the home (top-left) file. TimelapseWindow.xaml highlights it in orange.
        public const string OverviewHomeTitle = "◉ top-left thumbnail";

        // Show which files the fields are for in the Image data title while in the Overview, and nothing extra otherwise
        private void OverviewSelectionTitleUpdate(ControlsEnableStateEnum view, int imagesSelected)
        {
            int checkedCount = MarkableCanvas.ThumbnailGridVirtualized.CheckedCount();
            DataEntryScrollViewer.Tag = view == ControlsEnableStateEnum.MultipleImageView
                ? checkedCount switch
                {
                    <= 0 => imagesSelected > 0 ? OverviewHomeTitle : null,
                    1 => "✓ 1 checked thumbnail",
                    _ => $"✓ {checkedCount:N0} checked thumbnails"
                }
                : null;
        }

        // The Folder data tabs show the folders of the files the Image data shows: in the Overview, the checked thumbnails, or the home file
        // if none are checked (see MetadataUI.ShowFoldersOfFiles), and otherwise the file shown. Called whenever the Image data fields are
        // refreshed as a whole; showing one file's values (including the partial updates during rapid navigation) sets its folder too (see DataEntryFieldsShowValues).
        private void FolderDataFollowImageData(ControlsEnableStateEnum view, int imagesSelected)
        {
            FileTable fileTable = DataHandler?.FileDatabase?.FileTable;
            if (MetadataUI == null || fileTable == null)
            {
                return;
            }
            if (view == ControlsEnableStateEnum.MultipleImageView)
            {
                // No files (e.g., while records are being duplicated) leaves the folder data as it is
                MetadataUI.ShowFoldersOfFiles(MarkableCanvas.ThumbnailGridVirtualized.GetSelected()
                    .Where(index => index >= 0 && index < fileTable.RowCount)
                    .Select(index => fileTable[index].GetValueDisplayString(DatabaseColumn.RelativePath)),
                    FolderDataSaveTypingBeforeFoldersChange);
            }
            else if (DataHandler.ImageCache?.Current != null)
            {
                // The same value the Relative Path field shows (e.g., on leaving the Overview, where the checked thumbnails' folders were shown)
                MetadataUI.ShowFoldersOfFiles([DataHandler.ImageCache.Current.GetValueDisplayString(DatabaseColumn.RelativePath)],
                    FolderDataSaveTypingBeforeFoldersChange);
            }
        }

        // Folder data fields save typing when they lose the keyboard focus, to the folder their panel shows then. Clicking a thumbnail or
        // scrolling doesn't move the focus, so before the folders shown change, move it out of a folder field (as undo does).
        // Not from a folder button (e.g., Next folder), which already took the focus, so it can be pressed again from the keyboard.
        private void FolderDataSaveTypingBeforeFoldersChange()
        {
            if (MetadataUI.IsKeyboardFocusWithin && System.Windows.Input.Keyboard.FocusedElement is not System.Windows.Controls.Primitives.ButtonBase)
            {
                UndoMoveFocusOutOfFolderData();
            }
        }

        // Called for each navigation or scrolling step in the Overview: at the start of one, if thumbnails are checked (so they stay
        // where they are, and the fields keep showing them), say so by the cursor
        private void OverviewSelectionKeptNotice()
        {
            int playback = FilePlayerTimer.IsEnabled ? filePlayerPlaybackNumber : -1;
            bool isContinuingPlayback = playback >= 0 && playback == overviewLastNavigationPlayback;
            bool isNewNavigation = false == isContinuingPlayback
                                   && (false == overviewSinceLastNavigation.IsRunning
                                       || overviewSinceLastNavigation.ElapsedMilliseconds >= OverviewNavigationGapMilliseconds);
            overviewSinceLastNavigation.Restart();
            overviewLastNavigationPlayback = playback;
            int selected = MarkableCanvas.ThumbnailGridVirtualized.CheckedCount();
            if (false == isNewNavigation || selected == 0)
            {
                return;
            }
            ToastNotifier?.ShowInformationByCursor(selected == 1
                ? "Kept selection: 1 checked thumbnail (Esc to clear)"
                : $"Kept selection: {selected:N0} checked thumbnails (Esc to clear)", 2000);
        }
        #endregion
    }
}
