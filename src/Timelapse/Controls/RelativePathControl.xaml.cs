using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Colours = Timelapse.Constant.Colours;
using DatabaseColumn = Timelapse.Constant.DatabaseColumn;
using Timelapse.ControlsMetadata;
using Timelapse.Database;
using Timelapse.DataStructures;
using Timelapse.DataTables;
using Timelapse.DebuggingSupport;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.Extensions;
using Timelapse.Util;

// ReSharper disable EmptyGeneralCatchClause

namespace Timelapse.Controls
{
    /// <summary>
    /// Create a treeview that displays
    /// - the relative paths held in the database
    /// - the actual folder/subfolder structure in the file system, including subfolders that may not be represented in the database
    /// - indicate relatives paths in the database that appear to be missing from the file system (by icon)
    /// - indicate relative paths that are associated with images (by icon)
    /// Also build a 'node' hierarchy that contains all the data in the above. This should have been done as an MVVM model,
    /// but I couldn't really figure out the best way to do that when I started.
    /// Essentially, any change needs to be reflected in the following:
    /// - the RelativePaths in the database needs to be updated
    /// - the TreeView needs to be updated and rebuilt with modified TreeViewItems
    /// - the Nodes structure needs to be rebuilt
    /// - the actual file system needs to be updated
    /// Likely way more complex than if I were using MVVM, but it works.
    /// </summary>
    public partial class RelativePathControl
    {
        #region Constants
        private readonly char charSeparator = '\\';
        private readonly string RootFolderName = "Root folder";
        private readonly string NewFolder = "New folder";

        // Invalid folder name characters and folder names. Used for checking renamed relative paths
        private readonly char[] invalidChars = Path.GetInvalidFileNameChars();

        private readonly string[] invalidFileNames =
        [
            "CON", "PRN", "AUX", "NUL", "COM0", "COM1", "COM2", "COM3", "COM4",
            "COM5", "COM6", "COM7", "COM8", "COM9", "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7",
            "LPT8", "LPT9"
        ];
        #endregion

        #region Properties
        public FileDatabase FileDatabase { get; set; }

        // The path to the actual root folder containing images
        private string RootPathToImages => FileDatabase.RootPathToImages;

        public Window ParentDialogWindow { get; set; }

        // Whether or not a user has made any edits to the folder structure
        public bool WereEditsMade { get; set; }
        #endregion

        #region Variables
        // A list of the relative paths contained by the Timelapse database, passed into the control.
        // As its in the database, each of these complete relative paths must be associated with one or more images. 
        private List<string> RelativePaths = [];

        // PathList will eventually contain an entry for each subfolder (and entries for each of its subfolders etc) under the root folder
        // As only the complete paths (not path portions) in the RelativePaths list are associated with images, we can distinguish  
        // them from other paths which are not associated with Timelapse images.
        private PathList MyPathList = new();

        // As passed to AsyncInitialize, so the tree can be reloaded
        private IProgress<ProgressBarArguments> initializeProgressHandler;
        private CancellationTokenSource initializeCancelTokenSource;

        // For recording mouse down and dragging state during certain click and drag and drop operations
        private Point _lastMouseDown;
        private TreeViewItem draggedItem, _target;
        #endregion

        #region Constructors
        public RelativePathControl()
        {
            InitializeComponent();
        }
        #endregion

        #region Initialization
        // Initialize everything.  Retrieve a list of relative paths from the database and the actual file subfolders under the root folder,
        // then build the tree and corresponding node data structure from it and display it.
        // Needs to be invoked externally, usually immediately after the control is created. However, it can be re-invoked 
        // any time, which is usually used for testing purposes (e.g., to see if the changes to the treeview mirror the changes in the database)
        public async Task<bool> AsyncInitialize(Window owner, FileDatabase fileDatabase, IProgress<ProgressBarArguments> progressHandler, CancellationTokenSource cancelTokenSource)
        {
            if (null == fileDatabase)
            {
                // Can't really do anything, so display that.
                TreeViewItem tvi = new() { Header = "No files appear to be loaded" };
                TreeView.Items.Add(tvi);
                return false;
            }

            FileDatabase = fileDatabase;
            ParentDialogWindow = owner;
            // Kept so the tree can be reloaded (e.g., after Find this missing folder...), which starts from an empty path list
            initializeProgressHandler = progressHandler;
            initializeCancelTokenSource = cancelTokenSource;
            MyPathList = new();

            // Start: Wrap long operations to show progress:
            // Get the relative paths from the database
            RelativePaths = await BusyCancelIndicator.ProgressWrapper(FileDatabase.AsyncGetRelativePaths, progressHandler, cancelTokenSource, "Retrieving folders. Please wait...", true);
            if (RelativePaths == null)
            {
                return false;
            }

            List<string> physicalFolders = await BusyCancelIndicator.ProgressWrapper(() => FilesFolders.AsyncGetAllFoldersExceptBackupAndDeletedFolders(FileDatabase.RootPathToImages, FileDatabase.RootPathToImages), progressHandler, cancelTokenSource, "Retrieving folders. Please wait...", true);
            if (physicalFolders == null)
            {
                return false;
            }
            // End: show progress (the remaining steps should be relatively fast)

            // Build the initial relative path list from the relative paths
            // Because they are in the database, these RelativePaths indicate that Timelapse associates that path with images, so containsImages will be true.
            foreach (string path in RelativePaths)
            {
                MyPathList.Items.Add(new(path, true));
            }

            // Now build addition paths based on the parent subfolders found in each relativePath.
            // If they are not present in the path list, then we know that these are folders that Timelapse does not associate with photos.
            // For example, if a/b/c is in the database, we know that a/b/c has images. However, unless they are also represented
            // by a RelativePath, we also need to  add a and a/b in the path list. 
            // The paths seen so far are kept in a set, as checking a list for each folder and parent took time growing with the square
            // of the number of folders (minutes with tens of thousands). The result is the same: the database's paths as they are,
            // then each parent folder not already seen (regardless of capitalization).
            HashSet<string> knownPaths = new(StringComparer.OrdinalIgnoreCase);
            List<PathItem> parentItems = [];
            foreach (PathItem item in MyPathList.Items)
            {
                knownPaths.Add(item.Path);
                string parent = GetParent(item.Path);
                while (parent != string.Empty)
                {
                    if (knownPaths.Add(parent))
                    {
                        parentItems.Add(new(parent, false));
                    }
                    parent = GetParent(parent);
                }
            }
            MyPathList.Items.AddRange(parentItems);

            // At this point, we should have a pathlist that distinguishes :
            // - all relative paths and their component paths that are somehow covered in the Timelapse Database 
            // - whether a particular path contains or does not contain images known to Timelapse

            // Now, we need to match these against the actual existing sub-folders in the file system, and include those missing from the PathList structure.
            // Add sub-folders (if any) that are under the root folder but not currently represented in our Path List (which currently is generated only
            // from the relativePaths in the database). We do this by getting all sub-folders under the root folder, and adding those that are not in the my PathList.
            // Note that we set containsImages to false. While the physical folders may actually contain images, they are not known to Timelapse.
            foreach (string folder in physicalFolders)
            {
                // knownPaths holds every path now in the list
                if (knownPaths.Add(folder))
                {
                    MyPathList.Items.Add(new(folder, false));
                }
            }

            // Finally, sort and rebuild the tree and node structure from these paths.
            RebuildTreeAndNodes(true);
            return true;
        }
        #endregion

        #region Build the Node and TreeView structures
        // Rebuild everything from the PathList, which populates / displays the treeView and the node structure with the items in the MyPathList
        public void RebuildTreeAndNodes(bool sortTree = false)
        {
            if (null == FileDatabase)
            {
                return;
            }

            if (sortTree)
            {
                // Sort the tree if directed to do so
                MyPathList.OrderInPlace();
            }

            // Create the initial Root Folder node.
            // This node is a special case, where we independently have to check and set
            // - if the root folder exists(it should always exist)
            // - if it containsImages (indicated by an "" in the list) 
            //bool rootNodeContainsPhotos = this.MyPathList.Items.Any(s => string.IsNullOrWhiteSpace(s.Path));
            PathItem rootPathItem = MyPathList.Items.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.Path));
            bool rootNodeContainsImages = rootPathItem is { ContainsImages: true };
            Node rootNode = new()
            {
                FolderExists = Directory.Exists(this.RootPathToImages),
                ContainsImages = rootNodeContainsImages,
            };

            // Add the nodes to it to mirror the PathList correctly as children as needed
            // - AddPath breaks down a path into its components (i.e., strings separated by '\') to children sub-nodes as well
            //   - For example, if a path is a/b/c, nodes would be created for a, a/b, a/b/c
            //   - AddPath also checks to see if that path or path component was previously created, and if so it does not duplicate it.
            foreach (PathItem nodePathItem in MyPathList.Items)
            {
                // Add the nodes to the root node to mirror the PathList hierarchy
                rootNode.AddPath(nodePathItem);
            }

            // Record whether or not the old treeviewitem (using its complete path as its key) is or is not expanded in a dictionary
            Dictionary<string, bool> dictIsExpandedState = [];
            if (TreeView.Items.Count > 0)
            {
                RecordIsExpandedStateInDict((TreeViewItem) TreeView.Items[0], "", dictIsExpandedState);
            }

            // Which folders have folder data (shown with a red bar on their icon)
            foldersWithData = FileDatabase.GetFoldersWithFolderData();

            // Create the initial TreeViewItem representing the root folder.
            levelLabels.Clear();
            foldersNotFitting.Clear();
            StackPanel sp = CreateTreeViewItemHeaderAsStackPanel(RootFolderName, rootNodeContainsImages, rootNode.FolderExists, foldersWithData.Contains(string.Empty));
            AddLevelLabel(sp, rootNode, rootNodeContainsImages);
            TreeViewItem tvi = new()
            {
                Header = sp,
                IsExpanded = true,
                Tag = rootNode,
            };

            // Create a special context menu for the Root folder that doesn't include the Rename item,
            // as we don't allow the root folder to be renamed
            TreeViewItemSetContextMenuPlaceholder(tvi, true);

            // Add children to the root TreeViewItem to match the node structure hierarchy
            TraverseNodeAndAddToTreeViewItem(tvi, rootNode, dictIsExpandedState);

            // Clear the treeView, in case it has been previously populated;
            // and add the (now populated) TreeViewItem to the treeView

            TreeView.Items.Clear();
            TreeView.Items.Add(tvi);

            // Line up the level labels in a column, just past the widest (indented) folder name
            if (levelLabels.Count > 0)
            {
                double column = levelLabels.Max(label => label.UsedWidth) + LevelLabelGap;
                foreach ((TextBlock label, double usedWidth) in levelLabels)
                {
                    label.Margin = new(column - usedWidth, 0, 0, 0);
                }
            }
            UpdateLevelsStatus();
            if (isRepairPreviewShown)
            {
                BuildRepairPreview();
            }
        }

        // The folders shown with a red bar on their icon, as they have folder data
        private HashSet<string> foldersWithData = new(StringComparer.OrdinalIgnoreCase);

        // Record whether or not a treeviewitem (as denoted by its complete path) in a dictionary
        // We will use this to set the expanded state when the tree view item is rebuilt
        public static void RecordIsExpandedStateInDict(TreeViewItem parentItem, string path, Dictionary<string,bool> dictIsExpandedState)
        {
            // first time through, so use "" instead of "Root Folder"
            string newpath = dictIsExpandedState.Count == 0
                ? path
                : Path.Combine(path, GetTextBlockFromTreeViewItem(parentItem).Text);
            dictIsExpandedState.Add(newpath, parentItem.IsExpanded);

            // Start recursion on all subnodes.
            foreach (TreeViewItem childItem in parentItem.Items)
            {
                RecordIsExpandedStateInDict(childItem, newpath, dictIsExpandedState);
            }
        }

        // Given a node and a treeViewItem, recursively traverse this node's hierarchy
        // and populate a treeview item to reflect each node and its position in the hierarchy.
        private void TraverseNodeAndAddToTreeViewItem(TreeViewItem currentTvi, Node node, Dictionary<string, bool> dictIsExpandedState)
        {
            TreeViewItem tvi;
            if (node.Name != string.Empty)
            {
                // This node is a child item as the path isn't empty
                // So we need to create a new TreeViewItem representing that path, which will be added as a child the existing TreeViewItem
                // The tag is used to associate a node with its respective TreeViewItem
                node.FolderExists = Directory.Exists(Path.Combine(this.RootPathToImages, node.Path));
                StackPanel sp = CreateTreeViewItemHeaderAsStackPanel(node.Name, node.ContainsImages, node.FolderExists, foldersWithData.Contains(node.Path));
                AddLevelLabel(sp, node, node.ContainsImages);
                tvi = new()
                {
                    Header = sp,
                    Tag = node
                };
                TreeViewItemSetContextMenuPlaceholder(tvi, false);

                // Restore whether or not a node is expanded, as recorded in the isExpandedDict dictionary.
                // If its not there, just set it to isExpanded.
                tvi.IsExpanded = !dictIsExpandedState.ContainsKey(node.Path) || dictIsExpandedState[node.Path];
                currentTvi.Items.Add(tvi); 

            }
            else
            {
                // This node is a leaf item as the path is empty
                // So we will just use it as is
                tvi = currentTvi;
            }

            // Recursively traverse the children nodes, if any
            foreach (Node child in node.Children.Values)
            {
                TraverseNodeAndAddToTreeViewItem(tvi, child, dictIsExpandedState);
            }
        }

        // Expand or collapse all tree view items
        public void ExpandTreeView(bool expandTheTreeViewItem)
        {
            if (TreeView.Items.Count > 0)
            {
                TreeViewItem tvi = (TreeViewItem)TreeView.Items[0];
                ExpandTreeView(tvi, expandTheTreeViewItem);
                tvi!.IsExpanded = true; // always expand the root node
            }

        }
        private static void ExpandTreeView(TreeViewItem item, bool expandTheTreeViewItem)
        {
            // item.IsExpanded = expandTheTreeViewItem;
            // Start recursion on all subnodes.
            foreach (TreeViewItem childItem in item.Items)
            {
                childItem.IsExpanded = expandTheTreeViewItem;
                ExpandTreeView(childItem, expandTheTreeViewItem);
            }
        }
        #endregion

        #region Section: Rename a Folder 

        #region UI interactions: Rename TextBox
        private double textBoxEditNodeMinWidth = -1;
        private string originalTextInHeader;

        // Initiate renaming:
        // - position and size the rename texbox atop the node
        // - set its value and visibility, 
        private void InitiateRenameUI(TreeViewItem tvi)
        {
            try
            {
                if (tvi == null)
                {
                    return;
                }

                // A missing folder can be renamed too: that renames it only in Timelapse's data (see DoRenameFolder)
                Node node = (Node)tvi.Tag;

                // Bring the tree view item into view. If that requires scrolling, we don't want the scroll change event to fire.
                // Afterwards, we do want it to fire as then it will handle positioning the TextBoxEditNode as it is scrolled,
                // and cancelling the edit if it is scrolled out of view..
                ScrollViewerActivateScrollChangedEvent(false);
                tvi.BringIntoView(new(new(10, 40)));
                ScrollViewerActivateScrollChangedEvent(true);

                if (false == TextBoxPositionOverTreeViewItem(tvi))
                {
                    // We could not position the textbox, so make this a no-op.
                    Flash(tvi);
                    return;
                }
                TextBoxEditNode.Visibility = Visibility.Visible;
                TextBoxEditNode.Text = node.Name;
                TextBoxEditNode.Tag = tvi;
                textBoxEditNodeMinWidth = -1;
                TextBoxEditNode.BorderThickness = new(2);
                TextBoxEditNode.CaretIndex = node.Path.Length;
                TextBoxEditNode.Focus();
                originalTextInHeader = node.Name;
            }
            catch (Exception e)
            {
                TracePrint.CatchException($"Catch in initiateRenameUI: {e.Message}");
                throw;
            }
        }

        // Position the rename texbox atop the TreeViewItem
        // This can sometimes fail. If it does, just make it all a no-op.
        private bool TextBoxPositionOverTreeViewItem(TreeViewItem tvi)
        {
            try
            {
                // Note that we associate the tag with its corresponding TreeViewItem
                GeneralTransform myTransform = tvi.TransformToAncestor(Canvas);
                Point myOffset = myTransform.Transform(new(0, 0));

                TextBoxEditNode.SetValue(Canvas.TopProperty, myOffset.Y - 1);
                TextBoxEditNode.SetValue(Canvas.LeftProperty, myOffset.X + 33);
                return true;
            }
            catch (Exception e)
            {
                TracePrint.CatchException($"Catch in TextBoxPositionOverTreeViewItem: {e.Message}");
                return false;
            }
        }

        // Whenever the textbox is edited, adjust its width to ensure that its never less than its original width
        private void TextBoxEditNode_OnTextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox tb)
            {
                //Debug.Print("TextChanged:" + tb.Text);
                if (textBoxEditNodeMinWidth < 0)
                {
                    textBoxEditNodeMinWidth = tb.ActualWidth;
                    tb.MinWidth = textBoxEditNodeMinWidth;
                }
            }
        }

        // Inhibit disallowed characters from a potential file name
        private void TextBoxEditNode_OnPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (sender is TextBox tb)
            {
                char[] characters = e.Text.ToCharArray();
                foreach (char c in characters)
                {
                    if (invalidChars.Contains(c))
                    {
                        Flash(tb);
                        e.Handled = true;
                    }
                }
            }
        }

        // Handle particular keystrokes while editing.
        private void TextBoxEditNode_OnKeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox tb)
            {
                return;
            }
            if (e.Key == Key.Enter)
            {
                // Finish the edit only after this key press's input is fully processed. Completing it can show an error dialog
                // (e.g., a folder with that name already exists), and if that dialog opened here, the Enter's text input that
                // follows the KeyDown would press its default OK button before it is shown as a dialog, which crashes
                // (DialogResult can be set only after Window is created and shown as dialog).
                // RenameEditCompleted does nothing if the edit has already ended, e.g., by a second Enter.
                e.Handled = true;
                Dispatcher.BeginInvoke(RenameEditCompleted, DispatcherPriority.Background);
                return;
            }
            TextBoxEditNode_DoKeyDown(tb, e.Key);
        }

        private void TextBoxEditNode_DoKeyDown(TextBox tb, Key key)
        {
            //Debug.Print("Before:" + tb.Text);
            if (key == Key.Escape)
            {
                // Escape aborts the edit
                Flash((TreeViewItem)tb.Tag);
                RenameHideTextBox();
                return;
            }

            if (key == Key.Enter) // both keys are equivalent, so no need for this || key == Key.Return )
            {
                // Editing is considered completed on Enter or return or Tab.
                // Check if the folder name is a legal one
                RenameHideTextBox();
                tb.Text = tb.Text.Trim();
                if (tb.Text == originalTextInHeader)
                {
                    // If the text is the same, do nothing
                    return;
                }
                if (tb.Text.EndsWith('.'))
                {
                    // Disallowed ending with a period folder name - abort and display error message
                    RenameHideTextBox();
                    DisplayFeedback("Rename cancelled",
                        "Windows does not allow folder and file names to end with a '.'");
                    return;
                }
                if (invalidFileNames.Contains(tb.Text, StringComparer.OrdinalIgnoreCase))
                {
                    // Disallowed reserved word folder name - abort and display error message
                    RenameHideTextBox();
                    DisplayFeedback("Rename cancelled",
                        $"Windows does not allow '{tb.Text}' as a folder name as it is a reserved name.");
                    return;
                }
                if (string.IsNullOrWhiteSpace(tb.Text))
                {
                    // Disallowed empty folder name - abort and display error message
                    Flash((TreeViewItem)tb.Tag);
                    return;
                }

                // We have a valid folder name. Change the name as needed.
                RenameHideTextBox();
                InvokeRename(tb.Text, (TreeViewItem)tb.Tag);
            }
            //Debug.Print("Processing:" + tb.Text);
            // If we get here, then the user is still editing the  name
        }

        // If the user does certain actions (e.g., clicking outside the textBox)
        // accept the edit
        private void TreeViewItem_Cancel(object sender, object e)
        {
            // Accept the edit, if any
            RenameEditCompleted();
        }

        private void RenameHideTextBox()
        {
            TextBoxEditNode.Visibility = Visibility.Collapsed;
        }

        private void RenameEditCompleted()
        {
            // Simulate an enter key
            // Note that we don't have to hide the textbox here as that will be done in DoKeyDown.
            if (TextBoxEditNode.Visibility == Visibility.Visible)
            {
                TextBoxEditNode_DoKeyDown(TextBoxEditNode, Key.Enter);
            }
        }

        private void TextBoxEditNode_OnLostFocus(object sender, RoutedEventArgs e)
        {
            RenameEditCompleted();
        }
        #endregion

        #region Invoke and Do: Rename a subfolder
        private void InvokeRename(string newName, TreeViewItem tvi)
        {
            if (tvi.Tag is not Node node)
            {
                return;
            }
            // Typing these characters is blocked, but pasting them isn't (e.g., a \ would move the folder elsewhere, even outside the root folder)
            if (newName.IndexOfAny(invalidChars) >= 0)
            {
                DisplayFeedback("Rename cancelled", "Windows does not allow folder names to contain any of these characters: \\ / : * ? \" < > |");
                return;
            }
            // Timelapse never looks in folders with these names (e.g., its Backups folder), so its files would seem to disappear
            if (FilesFolders.IsSkippedFolder(newName))
            {
                DisplayFeedback("Rename cancelled", $"Timelapse uses folders named '{newName}' for its own purposes, and never looks for images in them.");
                return;
            }

            string oldPath = node.Path;
            string parentPath = GetParent(oldPath);
            string newPath = string.IsNullOrEmpty(parentPath) ? newName : parentPath + charSeparator + newName;

            // Disallow a name that another folder (on disk or in the database, even if missing) already has, regardless of capitalization.
            // This folder and its sub-folders don't count, as they are the ones being renamed, so a change of capitalization alone is allowed.
            if (MyPathList.Items.Any(item => false == FileDatabase.IsSameOrUnderFolder(item.Path, oldPath)
                                             && FileDatabase.IsSameOrUnderFolder(item.Path, newPath)))
            {
                DisplayFeedback("Rename cancelled", $"A folder with that name already exists: {newPath}");
                return;
            }

            // Disallow it if it would give two sets of folder data the same folder: the one renamed, and data left behind for a
            // folder of the new name that no longer exists (e.g., because its files were all removed)
            int conflictLevel = FileDatabase.RenameFolderPathDataConflictLevel(oldPath, newPath);
            if (conflictLevel > 0)
            {
                DisplayFeedback("Rename cancelled",
                    $"Timelapse still has folder data (at the {LevelName(conflictLevel)} level) for a folder named [i]{newPath}[/i] that no longer exists, " +
                    $"e.g., because all its files were removed. As [i]{oldPath}[/i] has its own data at that level, renaming it would leave two sets of data for one folder." +
                    "[br 6]Choose a different name.");
                return;
            }

            // Disallow it if a file's path would become longer than Windows allows
            string tooLong = PathTooLongProblem(oldPath, newPath);
            if (tooLong != null)
            {
                DisplayFeedback("Rename cancelled", tooLong);
                return;
            }

            // Rename the folder, both on disk and in the database
            PathList pathListBefore = MyPathList.DeepClone();
            MoveFolderResultEnum? result = DoRenameFolder(oldPath, newPath);
            if (result == null)
            {
                // Refused, and already explained (see TryBeginJournal)
            }
            else if (result == MoveFolderResultEnum.Success)
            {
                // Update the tree's paths: only the start of the paths in and under the folder changes
                ReplacePathPrefixInPathList(oldPath, newPath);
                bool existsOnDisk = Directory.Exists(Path.Combine(RootPathToImages, newPath));
                AddUndoStep($"rename {node.Name} to {newName}", null, pathListBefore, () => UndoRenameFolder(oldPath, newPath, existsOnDisk));
            }
            else
            {
                Dialogs.RenameRelativePathError(ParentDialogWindow, result.Value, oldPath, newPath);
            }
            RebuildTreeAndNodes();
        }

        // Rename the folder on disk, then in the database (its files' paths and its folder data). If the database can't be updated,
        // the folder gets its old name back. A missing folder is renamed only in the database, as long as no folder of the new name
        // exists (pointing a missing folder at an existing one is what File | Find missing folders is for).
        // A rename on disk is journaled (see TryBeginJournal); null if that was refused (and already explained), so nothing was changed.
        private MoveFolderResultEnum? DoRenameFolder(string oldFolderPath, string newFolderPath)
        {
            string oldFullPath = Path.Combine(RootPathToImages, oldFolderPath);
            string newFullPath = Path.Combine(RootPathToImages, newFolderPath);
            bool folderExists = Directory.Exists(oldFullPath);
            bool isCapitalizationOnly = string.Equals(oldFolderPath, newFolderPath, StringComparison.OrdinalIgnoreCase);

            if (folderExists)
            {
                // Let go of any of its files the main window shows or caches, as Windows won't move a folder with a file open in it.
                // Its display is then refreshed when the editor closes, even if the rename fails.
                if (false == TryBeginJournal(FolderMoveJournal($"rename {oldFolderPath} to {newFolderPath}", oldFolderPath, newFolderPath), false))
                {
                    return null;
                }
                GlobalReferences.MainWindow.ReleaseFilesForRenaming(FileIDsInFolder(oldFolderPath));
                WereEditsMade = true;

                MoveFolderResultEnum moveResult = FilesFolders.TryRenameFolder(oldFullPath, newFullPath);
                if (moveResult != MoveFolderResultEnum.Success)
                {
                    // Nothing was renamed (TryRenameFolder puts the name back if it can't finish)
                    EndJournal();
                    return moveResult;
                }
            }
            else if (false == isCapitalizationOnly && Directory.Exists(newFullPath))
            {
                return MoveFolderResultEnum.FailAsDestinationFolderExists;
            }

            if (false == FileDatabase.RenameFolderPath(oldFolderPath, newFolderPath))
            {
                // Put the old name back. If that fails too, the journal stays, and the name is put back when the image set is next opened
                if (folderExists && FilesFolders.TryRenameFolder(newFullPath, oldFullPath) == MoveFolderResultEnum.Success)
                {
                    EndJournal();
                }
                return MoveFolderResultEnum.FailAsDatabaseCouldNotBeUpdated;
            }
            if (folderExists)
            {
                EndJournal();
            }
            WereEditsMade = true;
            return MoveFolderResultEnum.Success;
        }

        // The IDs of the currently selected files that are in the folder or its sub-folders
        private List<long> FileIDsInFolder(string folderPath)
        {
            List<long> ids = [];
            if (FileDatabase.FileTable != null)
            {
                foreach (ImageRow row in FileDatabase.FileTable)
                {
                    if (FileDatabase.IsSameOrUnderFolder(row.RelativePath, folderPath))
                    {
                        ids.Add(row.ID);
                    }
                }
            }
            return ids;
        }

        // The name of a folder level, as shown elsewhere (e.g., in the folder data panels)
        private string LevelName(int level)
        {
            MetadataInfoRow row = FileDatabase.MetadataInfo?.FirstOrDefault(r => r.Level == level);
            return MetadataUI.CreateTemporaryAliasIfNeeded(level, row?.Alias);
        }

        #endregion

        #endregion

        #region Section: Moving Folder into another Folder

        #region UI: Moving a folder (DragDrop interaction)
        // Disallow drag and drop of a non-node source onto the Canvas
        private void Canvas_DragOver(object sender, DragEventArgs e)
        {
            if (draggedItem == null || false == draggedItem.Tag is Node)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
        }

        // Emphasise the dragged over node if its a drop target
        private void TreeViewItem_DragEnter(object sender, DragEventArgs e)
        {
            TreeViewItem item = GetNearestContainer(e.OriginalSource as UIElement);
            if (IsValidDropTarget(draggedItem, item))
            {
                item.Background = Brushes.PaleTurquoise;
            }
        }

        // Unemphasise the dragged over node as needed 
        private void TreeViewItem_DragLeave(object sender, DragEventArgs e)
        {
            TreeViewItem item = GetNearestContainer(e.OriginalSource as UIElement);
            if (IsValidDropTarget(draggedItem, item))
            {
                item.Background = Brushes.White;
            }
        }

        // Drag/drop actions on a mouse move
        // - Any folder can be dragged, including a missing one (moved in the database only). Moves that can't be done are explained on the drop.
        private void TreeViewItem_MouseMove(object sender, MouseEventArgs e)
        {
            try
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                {
                    Point currentPosition = e.GetPosition(TreeView);

                    if ((Math.Abs(currentPosition.X - _lastMouseDown.X) > 10.0) ||
                        (Math.Abs(currentPosition.Y - _lastMouseDown.Y) > 10.0))
                    {
                        draggedItem = (TreeViewItem)TreeView.SelectedItem;
                        if (draggedItem is { Tag: Node })
                        {
                            DragDropEffects finalDropEffect = DragDrop.DoDragDrop(TreeView,
                                TreeView.SelectedValue, DragDropEffects.Move);
                            // Checking target is not null and item is dragging(moving)
                            if (finalDropEffect == DragDropEffects.Move && _target != null)
                            {
                                // A Move drop was accepted (a drop onto the dragged folder itself is just ignored)
                                string draggedItemText = ((Node)draggedItem.Tag).Path;
                                string targetItemText = ((Node)_target.Tag).Path;
                                if (!draggedItemText.Equals(targetItemText))
                                {
                                    TreeViewItem source = draggedItem;
                                    TreeViewItem target = _target;
                                    _target = null;
                                    draggedItem = null;
                                    MoveDraggedItem(source, target);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                TracePrint.CatchException(ex.Message);
            }
        }

        // Show dragover feedback: any other folder accepts the drop (a move that can't be done is then explained),
        // but only folders it can actually be moved into are highlighted
        private void TreeViewItem_DragOver(object sender, DragEventArgs e)
        {
            try
            {
                Point currentPosition = e.GetPosition(TreeView);
                if ((Math.Abs(currentPosition.X - _lastMouseDown.X) > 10.0) ||
                    (Math.Abs(currentPosition.Y - _lastMouseDown.Y) > 10.0))
                {
                    // Verify that this is a valid drop and then store the drop target
                    TreeViewItem item = GetNearestContainer(e.OriginalSource as UIElement);

                    TreeViewAutoScrollDuringDrag(currentPosition.Y);
                    e.Effects = item is { Tag: Node } && item != draggedItem
                        ? DragDropEffects.Move
                        : DragDropEffects.None;
                    if (item != null && false == IsValidDropTarget(draggedItem, item))
                    {
                        item.Background = Brushes.White;
                    }
                }

                e.Handled = true;
            }
            catch (Exception)
            {
            }
        }

        // Drop action
        private void TreeViewItem_Drop(object sender, DragEventArgs e)
        {
            try
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;

                // Verify that this is a valid drop and then store the drop target
                TreeViewItem TargetItem = GetNearestContainer(e.OriginalSource as UIElement);
                if (TargetItem != null && draggedItem != null)
                {
                    TargetItem.Background = Brushes.White;
                    _target = TargetItem;
                    e.Effects = DragDropEffects.Move;
                }
            }
            catch (Exception)
            {
            }
        }

        private void TreeViewItem_MouseUp(object sender, MouseButtonEventArgs e)
        {
            draggedItem = null;
        }

        // Whether the folder could be moved into the target folder (used to highlight it while dragging).
        // This leaves out the check of the dragged folder's sub-folders, which doesn't depend on the target and is done on the drop.
        private bool IsValidDropTarget(TreeViewItem _sourceItem, TreeViewItem _targetItem)
        {
            return _sourceItem?.Tag is Node sourceNode
                   && _targetItem?.Tag is Node targetNode
                   && null == GetMoveRefusal(sourceNode, targetNode, false);
        }
        #endregion

        #region Invoke and Do: Move the folder
        // Moving a folder by dragging it onto another one follows the drag-move rules (see FolderEditorEnhancements.md):
        // 1. Refuse (explaining why) moves that make no sense, of an existing folder onto a missing one, or of a folder with some missing sub-folders
        // 2. Always confirm the move, saying what it will do: notes (moved in Timelapse's data only if missing, renamed Name_1... if the name is taken,
        //    its folder data moves with it), and problems (folders that won't fit the folder levels, folder data deleted as the folders change level,
        //    old data at the destination replaced)
        // 3. Ask whether to use or discard old folder data left at the destination for folders that no longer exist.
        //    (Parent folders the move leaves without files are just noted: their data is kept)
        // 4. Re-check the disk, release the main window's files, move the folder, then update the database in one transaction
        //    (moving the folder back if that fails)
        // extraNote: an extra bullet for the confirmation (e.g., about new folders made for the move), or null. Returns whether the folder was moved
        // confirm false (for Repair): no confirmation; a refusal is put in quietMoveRefusal instead of shown, and the moved folder is renamed
        // Name_1... also if Timelapse has leftover folder data for its new path, so it neither picks up nor deletes that data unasked
        private bool MoveDraggedItem(TreeViewItem sourceItem, TreeViewItem targetItem, string extraNote = null, bool confirm = true)
        {
            if (sourceItem?.Tag is not Node sourceNode || targetItem?.Tag is not Node targetNode)
            {
                return false;
            }
            string refusal = GetMoveRefusal(sourceNode, targetNode, true);
            if (refusal != null)
            {
                if (false == confirm)
                {
                    quietMoveRefusal = refusal;
                    return false;
                }
                Flash(sourceItem);
                DisplayFeedback("The folder was not moved", refusal);
                return false;
            }

            string sourcePath = sourceNode.Path;
            string destinationPath = targetNode.Path;
            string sourceFullPath = Path.Combine(RootPathToImages, sourcePath);
            string destinationFullPath = Path.Combine(RootPathToImages, destinationPath);
            bool sourceExists = Directory.Exists(sourceFullPath);

            // The moved folder's name: renamed Name_1, Name_2... if the destination already has a folder (or file) of that name
            string newName = sourceNode.Name;
            for (int suffix = 1; IsNameTakenInFolder(destinationPath, newName)
                                 || (false == confirm && FileDatabase.GetFolderDataInOrUnderFolder(string.IsNullOrEmpty(destinationPath) ? newName : destinationPath + charSeparator + newName).Count > 0);
                 suffix++)
            {
                newName = $"{sourceNode.Name}_{suffix}";
            }
            string newPath = string.IsNullOrEmpty(destinationPath) ? newName : destinationPath + charSeparator + newName;
            string newFullPath = Path.Combine(RootPathToImages, newPath);

            // Refuse it if a file's path would become longer than Windows allows
            string tooLong = PathTooLongProblem(sourcePath, newPath);
            if (tooLong != null)
            {
                if (false == confirm)
                {
                    quietMoveRefusal = tooLong;
                    return false;
                }
                Flash(sourceItem);
                DisplayFeedback("The folder was not moved", tooLong);
                return false;
            }

            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            bool levelsUsed = lowestLevel > 0;
            int shift = LevelOf(newPath) - LevelOf(sourcePath);
            List<Node> movedNodes = [.. GetNodeAndDescendants(sourceNode)];

            // The confirmation dialog (steps 2 and 3), kept short and concrete:
            // - What asks about the move, shows the new location, and adds neutral notes (and the keep/discard question, if any)
            // - Problem ("If you continue:") lists anything that could cause problems, with one alert sign before "If you continue:". It's shown before the Reason and Solution
            // - Reason says what the folder levels are, when the move doesn't fit them
            // - Solution explains the buttons
            // Folders and folder data are named when there are at most maximumNamed of them; otherwise a count is given and Details lists them
            const string alert = Dialogs.AlertSign;
            const int maximumNamed = 3;
            string sourceName = sourceNode.Name;
            string destinationShortName = string.IsNullOrEmpty(destinationPath) ? "the root folder" : $"[i]{targetNode.Name}[/i]";
            List<string> notes = [];
            List<string> problems = [];
            List<string> details = [];
            string reason = null;
            List<(int Level, string Path)> movedData = FileDatabase.GetFolderDataInOrUnderFolder(sourcePath);
            int movedFileCount = FileDatabase.CountFilesInOrUnderFolder(sourcePath);

            // Neutral notes
            if (extraNote != null)
            {
                notes.Add(extraNote);
            }
            if (false == sourceExists)
            {
                notes.Add($"[li][i]{sourceName}[/i] is missing on disk, so only Timelapse's records will change" +
                          (Directory.Exists(destinationFullPath) ? "." : $" ({destinationShortName} is missing too)."));
            }
            if (false == string.Equals(newName, sourceName, StringComparison.Ordinal))
            {
                notes.Add($"[li]It will be renamed [i]{newName}[/i], as {destinationShortName} already has a [i]{sourceName}[/i].");
                if (false == sourceExists && Directory.Exists(Path.Combine(destinationFullPath, sourceName)))
                {
                    // e.g., the missing folder was moved there in Windows Explorer: relinking it is what's wanted, not a renamed copy that stays missing
                    notes.Add($"[li]If that [i]{sourceName}[/i] is this missing folder, cancel and use [i]Find this missing folder...[/i] instead.");
                }
            }
            // As the folder changes level, folder data that can keep its meaning is moved to a new parent (see PlanFolderDataTransfers).
            // The rest of the moved folders' data no longer fits their levels, so it is deleted. Folder data is never copied
            List<FileDatabase.FolderDataTransfer> transfers = shift == 0 || false == levelsUsed
                ? []
                : PlanFolderDataTransfers(movedData, sourcePath, newPath, shift);
            List<(int Level, string Path)> deletedMovedData = shift == 0
                ? []
                : [.. movedData.Where(data => false == transfers.Any(transfer => transfer.Level == data.Level
                                                                                 && string.Equals(transfer.FromPath, data.Path, StringComparison.OrdinalIgnoreCase)))];
            bool movedDataDeleted = deletedMovedData.Count > 0;
            if (transfers.Count > maximumNamed)
            {
                details.Add(DetailsList("Folder data moved so the files keep showing it", [.. transfers.Select(TransferDescription)]));
                notes.Add($"[li]The folder data of {transfers.Count} folders moves, so their files keep showing it (listed in Details).");
            }
            else
            {
                notes.AddRange(transfers.Select(transfer => $"[li]{TransferDescription(transfer)}"));
            }
            if (movedData.Count > 0 && shift == 0)
            {
                bool sourceHasData = movedData.Any(data => string.Equals(data.Path, sourcePath, StringComparison.OrdinalIgnoreCase));
                notes.Add(movedData.Count == 1 && sourceHasData
                    ? $"[li]Its {FolderDataItem(movedData[0], false)} moves with it."
                    : sourceHasData
                        ? "[li]Its folder data, and that of its sub-folders, moves with them."
                        : "[li]Its sub-folders' folder data moves with them.");
            }
            // Moving up: nothing is copied to the moved folder, so (if it has files and is now at a level) its data at that level starts blank.
            // Not said if old data at the destination could give it data (asked about below)
            int newSourceLevel = LevelOf(newPath);
            if (levelsUsed && shift < 0 && newSourceLevel >= 2 && newSourceLevel <= lowestLevel
                && movedFileCount > 0 && false == HasFolderData(newSourceLevel, newPath))
            {
                notes.Add($"[li][i]{newName}[/i] will have no {LevelName(newSourceLevel)} data yet: fill it in afterwards, or paste data copied from another folder.");
            }

            // Problems: folders that won't fit the folder levels
            if (levelsUsed && shift != 0)
            {
                string lowestName = LevelName(lowestLevel);
                List<string> levelIssues = [];
                List<string> levelIssueFolders = [];
                foreach (Node node in movedNodes)
                {
                    int oldLevel = LevelOf(node.Path);
                    int newLevel = oldLevel + shift;
                    string name = node == sourceNode ? newName : node.Name;
                    string withFiles = node.ContainsImages ? ", with its files," : string.Empty;
                    if (node.ContainsImages && oldLevel == lowestLevel && newLevel < lowestLevel)
                    {
                        levelIssues.Add($"[i]{name}[/i]{withFiles} would become a {LevelName(newLevel)} folder");
                    }
                    else if (oldLevel <= lowestLevel && newLevel > lowestLevel)
                    {
                        levelIssues.Add($"[i]{name}[/i]{withFiles} would be below the {lowestName} level");
                    }
                    else
                    {
                        continue;
                    }
                    levelIssueFolders.Add(NewPathOf(node.Path, sourcePath, newPath));
                }
                if (levelIssues.Count > 0)
                {
                    problems.Add($"[li]It won't fit your folder levels:" +
                                 SubList(levelIssues, levelIssueFolders, "folders won't fit them", "Folders that won't fit your folder levels", 2, details));
                    // Starts with the problem bullet's words, so it's clearly the reason for that problem
                    reason = $"It won't fit because your folder levels are {string.Join(" › ", Enumerable.Range(1, lowestLevel).Select(LevelName))}, " +
                             $"and files belong only in {lowestName} folders.";
                }
            }

            // Problems: the moved folders' data, deleted as they change level
            if (movedDataDeleted)
            {
                problems.Add($"[li]This folder data will be deleted (Undo puts it back):" +
                             SubList([.. deletedMovedData.Select(data => FolderDataItem(data, true))], FolderDataDescriptions(deletedMovedData),
                                 "folders' data", "Folder data that will be deleted", 2, details));
            }

            // Folder data left at the destination for folders that no longer exist (no folder on disk or in Timelapse uses the new name).
            // At the same level, a moved folder's own data replaces any at its new path, so that data is deleted whatever is chosen.
            List<(int Level, string Path)> leftoverData = FileDatabase.GetFolderDataInOrUnderFolder(newPath);
            HashSet<string> movedDataNewKeys = shift == 0
                ? new(movedData.Select(data => $"{data.Level}|{NewPathOf(data.Path, sourcePath, newPath)}"), StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
            List<(int Level, string Path)> replacedLeftoverData = [.. leftoverData.Where(data => movedDataNewKeys.Contains($"{data.Level}|{data.Path}"))];
            List<(int Level, string Path)> askLeftoverData = [.. leftoverData.Except(replacedLeftoverData)];
            if (replacedLeftoverData.Count > 0)
            {
                problems.Add($"[li]Old folder data left there from earlier folders with the same names will be replaced:" +
                             SubList([.. replacedLeftoverData.Select(data => FolderDataItem(data, true))], FolderDataDescriptions(replacedLeftoverData),
                                 "folders' old data", "Old folder data that will be replaced", 2, details));
            }

            // Parent folders the move leaves without any files, and which have folder data. Just a note: their data is kept,
            // as nothing is lost by keeping it (e.g., files may be put back in them later)
            List<(int Level, string Path)> emptiedParentData = [];
            for (string parent = GetParent(sourcePath); false == string.IsNullOrEmpty(parent); parent = GetParent(parent))
            {
                // A parent that still has files, or that the folder stays in, keeps its files, as do the folders above it
                if (FileDatabase.IsSameOrUnderFolder(newPath, parent) || FileDatabase.CountFilesInOrUnderFolder(parent) - movedFileCount > 0)
                {
                    break;
                }
                emptiedParentData.AddRange(FileDatabase.GetFolderDataInOrUnderFolder(parent)
                    .Where(data => string.Equals(data.Path, parent, StringComparison.OrdinalIgnoreCase)));
            }
            if (emptiedParentData.Count == 1)
            {
                (int level, string path) = emptiedParentData[0];
                notes.Add($"[li][i]{Path.GetFileName(path)}[/i] will have no files left, but keeps its {FolderDataItem((level, path), false)}.");
            }
            else if (emptiedParentData.Count > 1)
            {
                notes.Add("[li]These folders will have no files left, but keep their folder data:" +
                          SubList([.. emptiedParentData.Select(data => FolderDataItem(data, true))], FolderDataDescriptions(emptiedParentData),
                              "folders' data", "Folders left without files", 2, details));
            }

            // The keep/discard question (step 3), only for old data at the destination: the question (added to What), its two button labels,
            // and the Solution explaining the choices
            (string Text, List<string> Details, string KeepLabel, string DeleteLabel, string Solution)? question = null;
            if (askLeftoverData.Count > 0)
            {
                List<string> questionDetails = [];
                question = (
                    (askLeftoverData.Count == 1
                        ? "[b]Old data at the destination:[/b] Timelapse still has this folder data from an earlier folder with the same name:"
                        : "[b]Old data at the destination:[/b] Timelapse still has this folder data from earlier folders with the same names:") +
                    SubList([.. askLeftoverData.Select(data => FolderDataItem(data, true))], FolderDataDescriptions(askLeftoverData),
                        "folders' old data", "Old folder data at the destination", 1, questionDetails) +
                    (movedNodes.Count == 1 ? "[br 0]Should the moved folder use it?" : "[br 0]Should the moved folders use it?"),
                    questionDetails, "Use that data", "Discard that data",
                    "[li][b]Use that data[/b] if it belongs to the moved folders, e.g., they used to be there." +
                    $"[li]{alert}[b]Discard that data[/b] to start without it." +
                    "[li][b]Cancel[/b] leaves the folder where it is.");
            }

            // Every move is confirmed, even one with nothing to warn about: OK/Cancel, or Use/Discard/Cancel if there is a question
            bool keepLeftoverData = true;
            if (confirm)
            {
                string title = $"Moving {sourceName} into {(string.IsNullOrEmpty(destinationPath) ? "the root folder" : targetNode.Name)}";

                // Mention only what the folder actually contains, e.g., "(63 files)", "(2 sub-folders, 120 files)"
                int subfolderCount = movedNodes.Count - 1;
                List<string> contents = [];
                if (subfolderCount > 0)
                {
                    contents.Add(subfolderCount == 1 ? "1 sub-folder" : $"{subfolderCount} sub-folders");
                }
                if (movedFileCount > 0)
                {
                    contents.Add(movedFileCount == 1 ? "1 file" : $"{movedFileCount} files");
                }
                string withContents = contents.Count > 0 ? $" ({string.Join(", ", contents)})" : string.Empty;

                // No [br] before the bullets: [li] starts its own line, and a [br] before it would add a blank line
                string what = $"Move [i]{sourceName}[/i]{withContents} into {destinationShortName}?" +
                              $"[li]New location: {newPath}" + string.Join(string.Empty, notes);
                string problem = problems.Count > 0 ? $"{alert}If you continue:" + string.Join(string.Empty, problems) : null;
                string solution = problems.Count > 0
                    ? "[b]OK[/b] moves it anyway; [b]Cancel[/b] leaves it where it is."
                    : "[b]OK[/b] moves it; [b]Cancel[/b] leaves it where it is.";
                string keepLabel = null;
                string deleteLabel = null;
                if (question is { } q)
                {
                    what += "[br 0]" + q.Text;
                    details.AddRange(q.Details);
                    solution = q.Solution;
                    keepLabel = q.KeepLabel;
                    deleteLabel = q.DeleteLabel;
                }
                if (false == Dialogs.FolderEditorConfirmDialog(ParentDialogWindow, title, what, problem, reason, solution,
                        string.Join("[br 10]", details), keepLabel, deleteLabel, out bool keepChosen))
                {
                    return false;
                }
                if (question != null)
                {
                    keepLeftoverData = keepChosen;
                }
            }

            // Bullets for up to maximumNamed items; for more, a count, with the items listed in Details
            string SubList(List<string> items, List<string> detailItems, string countPhrase, string detailsHeading, int bulletLevel, List<string> detailsTarget)
            {
                string bullet = bulletLevel == 2 ? "[li 2]" : "[li]";
                if (items.Count <= maximumNamed)
                {
                    return string.Concat(items.Select(item => bullet + item));
                }
                detailsTarget.Add(DetailsList(detailsHeading, detailItems));
                return $"{bullet}{items.Count} {countPhrase} (listed in Details)";
            }

            // Carry out the move (step 4)
            // 1. Re-check the disk, as it may have changed while the dialog was open
            if (Directory.Exists(sourceFullPath) != sourceExists
                || (sourceExists && false == Directory.Exists(destinationFullPath))
                || Directory.Exists(newFullPath) || File.Exists(newFullPath))
            {
                if (false == confirm)
                {
                    quietMoveRefusal = "The folders on disk changed (e.g., in Windows Explorer or by OneDrive), so it wasn't moved.";
                    return false;
                }
                DisplayFeedback("The folder was not moved",
                    "The folders on disk changed while the move was being confirmed (e.g., in Windows Explorer or by OneDrive), so nothing was moved. " +
                    "Close and reopen the folder editor to see the folders as they are now, then try again.");
                return false;
            }

            // 2. Record the move in the journal (for crash recovery), release the main window's files in the folder, and 3. move the folder
            // on disk (unless it's missing)
            if (sourceExists)
            {
                string destinationName = string.IsNullOrEmpty(destinationPath) ? "the root folder" : targetNode.Name;
                if (false == TryBeginJournal(FolderMoveJournal($"move {sourcePath} into {destinationName}", sourcePath, newPath), false == confirm))
                {
                    return false;
                }
                GlobalReferences.MainWindow.ReleaseFilesForRenaming(FileIDsInFolder(sourcePath));
                WereEditsMade = true;
                MoveFolderResultEnum moveResult = FilesFolders.TryMoveFolderIfExists(sourceFullPath, newFullPath);
                if (moveResult != MoveFolderResultEnum.Success)
                {
                    EndJournal();
                    Dialogs.RenameRelativePathError(ParentDialogWindow, moveResult, sourcePath, newPath, true);
                    return false;
                }
            }

            // 4. Update the database in one transaction: delete the folder data to delete, then move the paths, and move or delete the moved folders' data
            List<(int Level, string Path)> folderDataToDelete = [.. replacedLeftoverData];
            if (false == keepLeftoverData)
            {
                folderDataToDelete.AddRange(askLeftoverData);
            }
            // Copy the folder data the move could delete or replace, and the folder list, so Undo can put them back
            PathList pathListBefore = MyPathList.DeepClone();
            var savedFolderData = FileDatabase.CopyFolderDataRowsInOrUnderFolders([sourcePath, newPath]);
            if (false == FileDatabase.MoveFolderPath(sourcePath, newPath, shift == 0, folderDataToDelete, folderDataTransfers: transfers))
            {
                // 5. Put the folder back, so nothing has changed
                if (sourceExists && FilesFolders.TryMoveFolderIfExists(newFullPath, sourceFullPath) != MoveFolderResultEnum.Success)
                {
                    // Rare: the folder is now at the new location on disk, but Timelapse's data still has it at the old one, so it will show as missing.
                    // The journal stays, so the folder is put back when the image set is next opened. Earlier undo steps may no longer apply
                    ClearUndoSteps();
                    Dialogs.DisplayError(ParentDialogWindow, "The folder was moved, but Timelapse's data wasn't updated",
                        $"Timelapse couldn't update its data file for the move, and then couldn't put the folder back. It is now at [i]{newPath}[/i], " +
                        $"but Timelapse still expects it at [i]{sourcePath}[/i], so it will show as missing.[br 6]" +
                        "Close and reopen the image set: Timelapse will then put the folder back.");
                    return false;
                }
                if (sourceExists)
                {
                    EndJournal();
                }
                Dialogs.RenameRelativePathError(ParentDialogWindow, MoveFolderResultEnum.FailAsDatabaseCouldNotBeUpdated, sourcePath, newPath, true);
                return false;
            }
            if (sourceExists)
            {
                EndJournal();
            }
            WereEditsMade = true;

            // 6. and 7. (The database update cleared the undo history and moved the main window's folder selection.) Update the tree.
            UpdatePathListAfterMove(sourcePath, newPath, destinationPath);
            RebuildTreeAndNodes();
            Flash(TreeViewFindMatchingPath(newPath));

            bool folderDataChanged = movedDataDeleted || folderDataToDelete.Count > 0 || transfers.Count > 0;
            // Data moved to a new parent is outside the moved folder, so Undo removes it there explicitly
            List<(int Level, string Path)> movedToParents = [.. transfers.Select(transfer => (transfer.Level, transfer.ToPath))];
            AddUndoStep($"move {sourceName} into {(string.IsNullOrEmpty(destinationPath) ? "the root folder" : targetNode.Name)}",
                folderDataChanged ? "The folder data the move changed will be put back as it was." : null, pathListBefore,
                () => UndoMoveFolder(sourcePath, newPath, sourceExists, savedFolderData, movedToParents));
            return true;
        }

        // Why a folder can't be moved into a destination folder, or null if it can.
        // checkSubfolders: also refuse it if the folder exists but some of its sub-folders are missing (left out while dragging, as it doesn't depend on the target)
        private string GetMoveRefusal(Node sourceNode, Node targetNode, bool checkSubfolders)
        {
            string sourcePath = sourceNode.Path;
            string destinationPath = targetNode.Path;
            if (string.IsNullOrEmpty(sourcePath))
            {
                return "The root folder can't be moved.";
            }
            if (string.Equals(destinationPath, sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                return "A folder can't be moved into itself.";
            }
            if (string.Equals(destinationPath, GetParent(sourcePath), StringComparison.OrdinalIgnoreCase))
            {
                return $"[i]{sourcePath}[/i] is already in that folder.";
            }
            if (FileDatabase.IsSameOrUnderFolder(destinationPath, sourcePath))
            {
                return "A folder can't be moved into one of its own sub-folders.";
            }
            // A missing folder can be moved into another missing folder, as only Timelapse's data changes. An existing folder can't, as there is nowhere on disk to put it
            if (false == Directory.Exists(Path.Combine(RootPathToImages, destinationPath))
                && Directory.Exists(Path.Combine(RootPathToImages, sourcePath)))
            {
                return $"[i]{destinationPath}[/i] is missing, so there is no folder on disk to move it into.[br 6]" +
                       "To find where that folder is now, right-click it and select [i]Find this missing folder...[/i]";
            }
            if (checkSubfolders && Directory.Exists(Path.Combine(RootPathToImages, sourcePath)))
            {
                List<string> missingSubfolders = [.. GetNodeAndDescendants(sourceNode)
                    .Where(node => false == Directory.Exists(Path.Combine(RootPathToImages, node.Path)))
                    .Select(node => node.Path)];
                if (missingSubfolders.Count > 0)
                {
                    return $"Some of [i]{sourcePath}[/i]'s sub-folders are missing. Moving it would separate their files' locations in Timelapse's data from those folders.[br 6]" +
                           "To find where those folders are now, right-click each and select [i]Find this missing folder...[/i]" +
                           "[br 10]" + DetailsList("Missing sub-folders", missingSubfolders);
                }
            }
            return null;
        }

        // Whether a folder already has a folder or file of that name (regardless of capitalization), on disk or in Timelapse's data (e.g., a missing folder)
        private bool IsNameTakenInFolder(string folderPath, string name)
        {
            string path = string.IsNullOrEmpty(folderPath) ? name : folderPath + charSeparator + name;
            string fullPath = Path.Combine(RootPathToImages, path);
            return Directory.Exists(fullPath) || File.Exists(fullPath)
                   || MyPathList.Items.Any(item => FileDatabase.IsSameOrUnderFolder(item.Path, path));
        }

        // When a moved folder changes level, the folder data that can keep its meaning. Folder data is never copied: each set belongs to one folder,
        // and copying it (e.g., a station's data onto a folder in another branch) would duplicate data meant to identify one folder.
        // - Moving down: each moved folder data row moves to the folder now at its level above it (e.g., Root\A's Station data goes to NewStation when
        //   A is moved into NewStation), if that folder is outside the moved folder, has no data at that level, and has no files in or under it.
        // - Moving up: nothing moves. The moved folder has no data at its new level, so its files show that level's data as blank,
        //   and its old ancestors keep their data.
        // Anything else of the moved folders' data no longer fits their levels, and is deleted.
        private List<FileDatabase.FolderDataTransfer> PlanFolderDataTransfers(List<(int Level, string Path)> movedData, string sourcePath, string newPath, int shift)
        {
            List<FileDatabase.FolderDataTransfer> transfers = [];
            if (shift <= 0)
            {
                return transfers;
            }
            HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);
            // Whether each target folder has files in or under it, counted once per folder: counting reads the whole file table,
            // and many moved rows can share a target
            Dictionary<string, bool> targetHasFiles = new(StringComparer.OrdinalIgnoreCase);
            foreach ((int level, string path) in movedData)
            {
                string target = AncestorAtLevel(NewPathOf(path, sourcePath, newPath), level);
                // The cheap checks come first; a target already taken is skipped before the database is asked about it
                if (target == null || FileDatabase.IsSameOrUnderFolder(target, newPath) || taken.Contains($"{level}|{target}"))
                {
                    continue;
                }
                if (false == targetHasFiles.TryGetValue(target, out bool hasFiles))
                {
                    hasFiles = FileDatabase.CountFilesInOrUnderFolder(target) > 0;
                    targetHasFiles[target] = hasFiles;
                }
                if (hasFiles || HasFolderData(level, target))
                {
                    continue;
                }
                taken.Add($"{level}|{target}");
                transfers.Add(new(level, path, target));
            }
            return transfers;
        }

        // How a folder data transfer is described in the move dialog
        private string TransferDescription(FileDatabase.FolderDataTransfer transfer)
        {
            return $"The {FolderDataItem((transfer.Level, transfer.FromPath), true)} moves to [i]{Path.GetFileName(transfer.ToPath)}[/i], so the files keep showing it.";
        }

        // The folder at a level that a path is in or under (level 2 is the path's first folder), or null if the path isn't that deep
        private static string AncestorAtLevel(string path, int level)
        {
            string[] parts = string.IsNullOrEmpty(path) ? [] : path.Split('\\');
            return level < 2 || level - 1 > parts.Length ? null : string.Join("\\", parts.Take(level - 1));
        }

        // Whether a folder has folder data at a level, regardless of capitalization
        private bool HasFolderData(int level, string path)
        {
            return FileDatabase.GetFolderDataInOrUnderFolder(path)
                .Any(data => data.Level == level && string.Equals(data.Path, path, StringComparison.OrdinalIgnoreCase));
        }

        // A folder's level: level 1 is the root folder, so it's one more than the number of parts in its relative path
        private static int LevelOf(string path)
        {
            return string.IsNullOrEmpty(path) ? 1 : path.Split('\\').Length + 1;
        }

        // A path in or under the moved folder, after the move
        private static string NewPathOf(string path, string sourcePath, string newPath)
        {
            return newPath + path[sourcePath.Length..];
        }

        private static IEnumerable<Node> GetNodeAndDescendants(Node node)
        {
            yield return node;
            foreach (Node child in node.Children.Values)
            {
                foreach (Node descendant in GetNodeAndDescendants(child))
                {
                    yield return descendant;
                }
            }
        }

        // Folder data rows as 'path (level name)', noting those with nothing filled in
        private List<string> FolderDataDescriptions(List<(int Level, string Path)> folderData)
        {
            return [.. folderData.Select(data => $"{data.Path} ({LevelName(data.Level)})"
                                                 + (FileDatabase.IsFolderDataBlank(data.Level, data.Path) ? " - nothing filled in" : string.Empty))];
        }

        // Folder data named so people can recognize it, e.g., "Station data of Station3 (S3)", or without the folder: "Station data (S3)".
        // The value in brackets is the first filled-in field
        private string FolderDataItem((int Level, string Path) data, bool includeFolderName)
        {
            string label = FileDatabase.GetFolderDataLabel(data.Level, data.Path);
            // Brackets would be read as formatting directives
            label = label?.Replace('[', '(').Replace(']', ')') ?? "nothing filled in";
            string folderName = string.IsNullOrEmpty(data.Path) ? "the root folder" : $"[i]{Path.GetFileName(data.Path)}[/i]";
            return $"{LevelName(data.Level)} data{(includeFolderName ? $" of {folderName}" : string.Empty)} ({label})";
        }

        // A heading followed by at most 10 items, then '...and N more'
        private static string DetailsList(string heading, List<string> items)
        {
            const int maximum = 10;
            string list = string.Join("[br]", items.Take(maximum).Select(item => "   " + item));
            if (items.Count > maximum)
            {
                list += $"[br]   ...and {items.Count - maximum} more";
            }
            return $"[b]{heading}:[/b][br]{list}";
        }

        // Update the tree's path list after a folder was moved to newPath (in destinationPath): only the start of the paths in and under it changes.
        // The moved paths are put where the destination's are, so the rebuilt tree doesn't jump around.
        private void UpdatePathListAfterMove(string sourcePath, string newPath, string destinationPath)
        {
            List<PathItem> movedItems = [];
            List<PathItem> otherItems = [];
            foreach (PathItem item in MyPathList.Items)
            {
                if (FileDatabase.IsSameOrUnderFolder(item.Path, sourcePath))
                {
                    movedItems.Add(new(NewPathOf(item.Path, sourcePath, newPath), item.ContainsImages));
                }
                else
                {
                    otherItems.Add(item);
                }
            }
            List<PathItem> newItems = [];
            bool movedItemsAdded = false;
            foreach (PathItem item in otherItems)
            {
                if (false == movedItemsAdded && FileDatabase.IsSameOrUnderFolder(item.Path, destinationPath))
                {
                    newItems.AddRange(movedItems);
                    movedItemsAdded = true;
                }
                newItems.Add(item);
            }
            if (false == movedItemsAdded)
            {
                newItems.AddRange(movedItems);
            }

            // Keep showing the old parent folder, even if it no longer has any files or other sub-folders
            string parent = GetParent(sourcePath);
            if (false == string.IsNullOrEmpty(parent) && false == newItems.Any(item => item.Path.Equals(parent, StringComparison.OrdinalIgnoreCase)))
            {
                newItems.Add(new(parent, false));
            }
            MyPathList.Items = newItems;
        }
        #endregion

        #endregion

        #region Section: DeleteFolder

        // Delete an empty folder from disk and the path list. Any folder data it (or a path under it) has is deleted with it, after an OK/Cancel
        // confirmation, as it would otherwise be left with no folder (orphaned). Undo puts both back.
        private void DeleteFolder(TreeViewItem tvi)
        {
            // Get the node corresponding to that TreeViewItem. But noop the node is null
            Node node = (Node)tvi.Tag;
            if (node == null)
            {
                return;
            }
            string folderPath = node.Path;
            string fullFolderPath = Path.Combine(this.RootPathToImages, folderPath);
            // Only an empty folder can be deleted: say what is in it
            List<string> entries = Directory.Exists(fullFolderPath) ? [.. Directory.EnumerateFileSystemEntries(fullFolderPath)] : [];
            if (entries.Count > 0)
            {
                const int maximumNamed = 5;
                string contents = string.Concat(entries.Take(maximumNamed).Select(entry =>
                    Directory.Exists(entry) ? $"[li]📁 {Path.GetFileName(entry)}" : $"[li]{Path.GetFileName(entry)}"));
                if (entries.Count > maximumNamed)
                {
                    contents += $"[li]...and {entries.Count - maximumNamed} more";
                }
                Flash(tvi);
                DisplayFeedback("The folder was not deleted",
                    $"Only empty folders can be deleted, but [i]{node.Name}[/i] has these in it on disk:{contents}" +
                    "[br 6]To delete it, first move or delete these, e.g., in Windows Explorer. Files Timelapse doesn't use (such as a .json file) also count.");
                return;
            }

            // Empty on disk, but Timelapse still has files in it (their files are missing): deleting the folder would leave them with no folder
            int knownFiles = FileDatabase.CountFilesInOrUnderFolder(folderPath);
            if (knownFiles > 0)
            {
                Flash(tvi);
                DisplayFeedback("The folder was not deleted",
                    $"The folder [i]{node.Name}[/i] is empty on disk, but Timelapse still has {knownFiles} file(s) recorded in or under it, whose files are missing." +
                    "[br 6]Either put the files back (e.g., Edit | Try to find missing folders), or delete their records in the main window (Edit | Delete, choosing to delete the data too).");
                return;
            }

            // Its folder data (no file Timelapse knows about is in or under it, checked above, so no file uses that data)
            List<(int Level, string Path)> folderData = FileDatabase.GetFolderDataInOrUnderFolder(folderPath);
            var savedFolderData = FileDatabase.CopyFolderDataRowsInOrUnderFolders([folderPath]);
            // Its data goes with it (kept, no folder would show it, and it couldn't be reached or removed). Undo puts both back.
            bool deleteFolderData = folderData.Count > 0;
            if (deleteFolderData)
            {
                const int maximumNamed = 3;
                string dataList = folderData.Count <= maximumNamed
                    ? string.Concat(folderData.Select(data => "[li 2]" + FolderDataItem(data, true)))
                    : $"[li 2]{folderData.Count} folders' data (listed in Details)";
                string details = folderData.Count <= maximumNamed ? null : DetailsList("Folder data deleted with the folder", FolderDataDescriptions(folderData));
                if (false == Dialogs.FolderEditorConfirmDialog(ParentDialogWindow, $"Deleting {node.Name}",
                        $"Delete the empty folder [i]{node.Name}[/i]?" +
                        $"[li]{Dialogs.AlertSign}Its folder data will be deleted too:" + dataList,
                        null, null,
                        "[li][b]OK[/b] deletes the folder and its folder data. [i]Undo[/i] puts both back." +
                        "[li][b]Cancel[/b] keeps the folder.",
                        details, null, null, out _))
                {
                    return;
                }
            }

            // Delete the data first, so that if the folder then can't be deleted, the data can be put back
            if (deleteFolderData && false == FileDatabase.DeleteFolderDataRows(folderData))
            {
                DisplayFeedback("The folder was not deleted.", "Timelapse couldn't update its data file, so nothing was changed.");
                return;
            }
            try
            {
                Directory.Delete(fullFolderPath);
            }
            catch (Exception e)
            {
                if (deleteFolderData)
                {
                    FileDatabase.RestoreFolderDataRows(savedFolderData);
                }
                Flash(tvi);
                DisplayFeedback("The folder was not deleted.",
                    $"For some reason, Windows could not delete this folder: {Environment.NewLine}   {fullFolderPath}."
                        + $"{Environment.NewLine}{Environment.NewLine}The Windows error message was: {e.Message}");
                return;
            }

            PathList pathListBefore = MyPathList.DeepClone();
            MyPathList.Items.RemoveAll(p => p.Path.Equals(folderPath, StringComparison.OrdinalIgnoreCase));
            RebuildTreeAndNodes();
            List<FileDatabase.FolderDataRowCopy> deletedFolderData = deleteFolderData ? savedFolderData : null;
            AddUndoStep($"delete the folder {node.Name}", deleteFolderData ? "Its folder data will be put back too." : null, pathListBefore,
                () => UndoDeleteFolder(folderPath, deletedFolderData));
        }
        #endregion

        #region Setion: NewFolder
        // Create a new folder under the TVI folder
        private TreeViewItem CreateNewFolder(TreeViewItem tvi, bool allowRename)
        {
            // Get the node corresponding to that TreeViewItem. Treat as a noop if the node is null
            Node node = (Node)tvi.Tag;
            if (node == null)
            {
                return null;
            }

            // Generate a unique name for the New folder (e.g., if a 'New folder' already exists, it will return (and check) New folder_1 etc).
            FilesFolders.GenerateFileNameIfNeeded(Path.Combine(this.RootPathToImages, node.Path), NewFolder,
                out string newFolderName);

            string newFullFolderPath = Path.Combine(node.Path, newFolderName);
            if (MyPathList.Items.Any(p => p.Path.Equals(newFullFolderPath, StringComparison.OrdinalIgnoreCase)))
            {
                // A folder already exists in the Path List. This could happen if, for example, a missing folder has the same name.
                // We could, of course, test for this and redo the GenerateFileNameIfNeeded, but it does seem like its a rare case.
                DisplayFeedback("The new folder was not created",
                    $"A folder called {newFullFolderPath} already exists.");
                return null;
            }

            // Create a deep copy of the current path list in case there is an error, as this will let us restore 
            // things to their original state
            PathList originalPathList = MyPathList.DeepClone();
            PathList newPathList = new();
            if (string.IsNullOrWhiteSpace(node.Path))
            {
                // We are adding the new folder to the Root Folder, so insert it at the beginning
                // The new folder does not contain any photos
                newPathList.Items.Add(new(newFolderName, false));
                newPathList.Items.AddRange(MyPathList.Items);
            }
            else
            {
                // Insert the new folder in the correct place in the list i.e., just before the current item
                bool inserted = false;
                int index = 0;
                foreach (PathItem item in MyPathList.Items)
                {
                    string path = item.Path;
                    bool containsPhotos = item.ContainsImages;
                    newPathList.Items.Add(new(path, containsPhotos));
                    if (inserted == false && path.StartsWith(node.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        // The new folder does not contain any photos
                        newPathList.Items.Insert(index, new(Path.Combine(node.Path, newFolderName), false));
                        inserted = true;
                    }
                    index++;
                }
            }
            // We now have the updated path list
            MyPathList = newPathList;

            // Actualy create the new folder in the file system. Note that we don't have to update the
            // database, as this folder would not yet exist in it, nor does the new folder have any images
            CreateSubfolderResultEnum result = DoCreateNewFolder(node.Path, newFolderName);
            if (result != CreateSubfolderResultEnum.Success &&
                result != CreateSubfolderResultEnum.FailAsDestinationFolderExists)
            {
                Dialogs.RenameRelativePathError(ParentDialogWindow, result, node.Path, newFolderName);
                // Restore the tree etc to its pre-renamed form
                MyPathList = originalPathList;
            }

            RebuildTreeAndNodes();

            // We want the person to be able to rename the New folder, so invoke Rename on it. 
            // Find the just created 'New folder' tree view item in the tree view
            TreeViewItem foundTvi = TreeViewFindMatchingPath(Path.Combine(node.Path, newFolderName));
            if (foundTvi != null)
            {
                Flash(foundTvi);
                if (allowRename)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Flash(foundTvi);
                        InitiateRenameUI(foundTvi);
                    }), DispatcherPriority.ContextIdle, null);
                }
            }
            return foundTvi;
        }

        // Actually create the new folder in the physical file structure
        private CreateSubfolderResultEnum DoCreateNewFolder(string folderPath, string folderName)
        {
            CreateSubfolderResultEnum result =
                FilesFolders.TryCreateSubfolderInFolder(Path.Combine(this.RootPathToImages, folderPath), folderName);
            if (result == CreateSubfolderResultEnum.Success)
            {
                // No need to update the database, as Timelapse will not have a record of images associated with it
                WereEditsMade = true;
            }

            return result;
        }
        #endregion

        #region Section: Move images/ videos from source folder into a newly created new folder
        private void MoveImagesToNewFolder(TreeViewItem sourceTvi, Node sourceNode)
        {
            string fullSourcePath = Path.Combine(this.RootPathToImages, sourceNode.Path);

            // The image/video files in the source folder (not its sub-folders) to move
            List<string> imageAndVideoFiles = FilesFolders.GetAllImageAndVideoFilesInASingleFolder(fullSourcePath);
            if (imageAndVideoFiles == null || imageAndVideoFiles.Count == 0)
            {
                Flash(sourceTvi);
                DisplayFeedback("No files were moved",
                    $"This folder has no image or video files in it to move:{Environment.NewLine}   {fullSourcePath}");
                return;
            }

            // If folder levels are used, warn if the new folder would be deeper than the lowest level.
            // Level 1 is the root folder, so a folder with n parts in its relative path is at level n+1, and the new folder one below that.
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            int sourceLevel = string.IsNullOrEmpty(sourceNode.Path) ? 1 : sourceNode.Path.Split(Path.DirectorySeparatorChar).Length + 1;
            int newFolderLevel = sourceLevel + 1;
            if (lowestLevel > 1 && newFolderLevel > lowestLevel)
            {
                string sourceFolderName = string.IsNullOrEmpty(sourceNode.Path) ? "the root folder" : sourceNode.Name;
                string levelNames = string.Join(" › ", Enumerable.Range(1, lowestLevel).Select(LevelName));
                if (true != Dialogs.FolderEditorNewFolderBeyondLevelsWarning(ParentDialogWindow, sourceFolderName, imageAndVideoFiles.Count, LevelName(lowestLevel), levelNames))
                {
                    return;
                }
            }

            // A copy of the path list, to restore it if the files can't be moved
            PathList originalPathList = MyPathList.DeepClone();

            // Create the destination folder (usually a variation of 'New folder')
            TreeViewItem destinationTvi = CreateNewFolder(sourceTvi, false);
            if (destinationTvi == null)
            {
                // Failed for some reason so abort. No need to do anything else, as the CreateNewFolder would have displayed an error message dialog
                return;
            }
            // Get the destination node. 
            if (destinationTvi.Tag is not Node destinationNode)
            {
                // This would create the new folder but not move the images into it. 
                DisplayFeedback(
                    "Could not move images into a new folder",
                    "While a new folder was created, for some reasons we could not move the images into it.");
                return;
            }
            string fullDestinationPath = Path.Combine(this.RootPathToImages, destinationNode.Path);
            string newFolderName = Path.GetFileName(destinationNode.Path);

            // Refuse it if a file's path would become longer than Windows allows, and record the moves in the journal (for crash recovery).
            // If either stops it, the new folder is removed
            string tooLong = FilesPathTooLongProblem(sourceNode.Path, destinationNode.Path, imageAndVideoFiles);
            if (tooLong != null)
            {
                DisplayFeedback("No files were moved", tooLong);
            }
            if (tooLong != null || false == TryBeginJournal(FilesMoveJournal($"move the files of {sourceNode.Path} into {destinationNode.Path}", sourceNode.Path ?? string.Empty,
                    destinationNode.Path, [.. imageAndVideoFiles.Select(file => (file, Path.Combine(fullDestinationPath, Path.GetFileName(file))))], [destinationNode.Path]), false))
            {
                RemoveEmptyCreatedFolders([destinationNode.Path]);
                RebuildTreeAndNodes();
                return;
            }

            // Let go of any of the folder's files the main window shows or caches, as Windows won't move a file that is open.
            // Its display is then refreshed when the editor closes, even if the move fails.
            GlobalReferences.MainWindow.ReleaseFilesForRenaming(FileIDsDirectlyInFolder(sourceNode.Path));
            WereEditsMade = true;

            // Move the files on disk, stopping at the first that can't be moved
            List<(string From, string To)> movedFiles = [];
            string failureReason = null;
            foreach (string file in imageAndVideoFiles)
            {
                string destinationFile = Path.Combine(fullDestinationPath, Path.GetFileName(file));
                try
                {
                    FilesFolders.RetryIfBriefIOFailure(() => File.Move(file, destinationFile));
                    movedFiles.Add((file, destinationFile));
                }
                catch (Exception e)
                {
                    failureReason = $"Windows could not move the file [i]{Path.GetFileName(file)}[/i]. The Windows error message was: {e.Message}";
                    break;
                }
            }

            // Then update the database
            if (failureReason == null && false == FileDatabase.MoveFilesInFolderIntoSubfolder(sourceNode.Path, newFolderName))
            {
                failureReason = "Timelapse could not update its data file to the files' new folder.";
            }

            if (failureReason != null)
            {
                // Put back the files that were moved, and remove the new folder if that leaves it empty
                List<string> notMovedBack = [];
                for (int i = movedFiles.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        (string from, string to) = movedFiles[i];
                        FilesFolders.RetryIfBriefIOFailure(() => File.Move(to, from));
                    }
                    catch
                    {
                        notMovedBack.Add(Path.GetFileName(movedFiles[i].To));
                    }
                }
                // If all were put back, the change is over; otherwise the journal stays, and they're put back when the image set is next opened
                if (notMovedBack.Count == 0)
                {
                    EndJournal();
                }
                bool newFolderRemoved = false;
                try
                {
                    if (false == Directory.EnumerateFileSystemEntries(fullDestinationPath).Any())
                    {
                        Directory.Delete(fullDestinationPath);
                        newFolderRemoved = true;
                    }
                }
                catch
                {
                    // The new folder stays, and is shown as such
                }
                if (newFolderRemoved)
                {
                    MyPathList = originalPathList;
                }
                RebuildTreeAndNodes();

                string outcome = notMovedBack.Count == 0
                    ? (newFolderRemoved
                        ? "Nothing was changed: any files already moved were put back, and the new folder was removed."
                        : $"Any files already moved were put back, but the new folder [i]{destinationNode.Path}[/i] could not be removed.")
                    : $"{notMovedBack.Count} file(s) could not be put back, and are still in [i]{destinationNode.Path}[/i]: "
                      + string.Join(", ", notMovedBack.Take(10)) + (notMovedBack.Count > 10 ? ", ..." : string.Empty)
                      + $"{Environment.NewLine}Close and reopen the image set: Timelapse will then put them back into [i]{(string.IsNullOrEmpty(sourceNode.Path) ? "the root folder" : sourceNode.Path)}[/i].";
                if (notMovedBack.Count > 0 || false == newFolderRemoved)
                {
                    // Not everything was put back, so earlier undo steps may no longer apply
                    ClearUndoSteps();
                }
                DisplayFeedback("The files were not moved into a new folder", $"{failureReason}{Environment.NewLine}{Environment.NewLine}{outcome}");
                return;
            }

            EndJournal();

            // The source folder no longer has files in it, while the new folder does
            foreach (PathItem pathItem in MyPathList.Items)
            {
                if (string.Equals(pathItem.Path ?? string.Empty, sourceNode.Path ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    pathItem.ContainsImages = false;
                }
                else if (string.Equals(pathItem.Path, destinationNode.Path, StringComparison.OrdinalIgnoreCase))
                {
                    pathItem.ContainsImages = true;
                }
            }
            RebuildTreeAndNodes();
            Flash(TreeViewFindMatchingPath(destinationNode.Path));

            string originalFolderPath = sourceNode.Path ?? string.Empty;
            string createdFolderPath = destinationNode.Path;
            AddUndoStep($"move {movedFiles.Count} files into the new folder {newFolderName}", null, originalPathList,
                () => UndoMoveFilesIntoNewFolder(originalFolderPath, createdFolderPath, movedFiles));
        }

        // The IDs of the currently selected files that are directly in the folder (not in its sub-folders)
        private List<long> FileIDsDirectlyInFolder(string folderPath)
        {
            List<long> ids = [];
            if (FileDatabase.FileTable != null)
            {
                foreach (ImageRow row in FileDatabase.FileTable)
                {
                    if (string.Equals(row.RelativePath ?? string.Empty, folderPath ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    {
                        ids.Add(row.ID);
                    }
                }
            }
            return ids;
        }
        #endregion

        #region TreeViewItem Context Menu Creation and Callbacks
        // Create a context menu to be used by the treeview, as indicated by the parameters
        private ContextMenu TreeViewItemCreateContextMenu(TreeViewItem tvi, bool folderExists, bool photosExists, bool includeDeleteItem, bool isRootFolder)
        {
            ContextMenu contextMenu = new();
            // New folder item
            MenuItem menuCreateNewFolderAfterItem = new()
            {
                Header = "New folder...",
                Tag = tvi,
                IsEnabled = folderExists
            };
            menuCreateNewFolderAfterItem.Click += MenuItemNewFolder_Click;
            contextMenu.Items.Add(menuCreateNewFolderAfterItem);


            // Rename folder item (this is optional, as its not allowed for the root folder)
            // A missing folder can be renamed too, which renames it only in Timelapse's data
            MenuItem menuItemRename = new()
            {
                Header = "Rename folder...",
                Tag = tvi,
                IsEnabled = !isRootFolder,
                ToolTip = folderExists
                    ? "Rename this folder. Its files' and its folder data's locations are updated to match"
                    : "This folder is missing, so renaming it renames it only in Timelapse's data (its files' and folder data's locations)"
            };
            menuItemRename.Click += MenuItemRenameFolder_Click;
            contextMenu.Items.Add(menuItemRename);

            // Rename files item: only for a folder that exists and has files Timelapse records
            MenuItem menuItemRenameFiles = new()
            {
                Header = "Rename files...",
                Tag = tvi,
                IsEnabled = folderExists && photosExists,
                ToolTip = "Rename the image and video files in this folder (not its sub-folders) using a name pattern"
            };
            menuItemRenameFiles.Click += MenuItemRenameFiles_Click;
            contextMenu.Items.Add(menuItemRenameFiles);

            // Delete folder item
            // Delete folder item (this is optional, as its not allowed for the root folder)
            if (includeDeleteItem)
            {
                MenuItem menuItemDeleteFolder = new()
                {
                    Name = "DeleteMenuItem",
                    Header = "Delete folder (but only if it's empty)",
                    Tag = tvi,
                    IsEnabled = folderExists
                };
                menuItemDeleteFolder.Click += MenuItemDeleteFolder_Click;
                contextMenu.Items.Add(menuItemDeleteFolder);
            }

            // Show in Explorer menu item
            MenuItem menuOpenInExplorer = new()
            {
                Header = "Show in Explorer",
                Tag = tvi,
                IsEnabled = folderExists
            };
            menuOpenInExplorer.Click += MenuOpenInExplorer_Click;
            contextMenu.Items.Add(menuOpenInExplorer);
            contextMenu.Tag = tvi;

            // Find missing folder item: as Edit | Try to find missing folders, but for this folder (and its sub-folders) only
            MenuItem menuItemFindMissingFolder = new()
            {
                Header = "Find this missing folder...",
                Tag = tvi,
                IsEnabled = !folderExists && !isRootFolder,
                ToolTip = folderExists
                    ? "Only for a missing folder (shown with a missing folder icon)"
                    : "Look for where this folder (and its missing sub-folders) is now, and update Timelapse's data to match"
            };
            menuItemFindMissingFolder.Click += MenuItemFindMissingFolder_Click;
            contextMenu.Items.Add(menuItemFindMissingFolder);


            MenuItem menuItemMoveImagesToNewFolder = new()
            {
                Header = "Create a new folder and move this folder's image/video files into it",
                Tag = tvi,
                IsEnabled = folderExists && photosExists
            };
            menuItemMoveImagesToNewFolder.Click += MenuItemMoveImagesToNewFolder_Click;
            contextMenu.Items.Add(new Separator());
            contextMenu.Items.Add(menuItemMoveImagesToNewFolder);

            // Put a folder that doesn't fit the folder levels at the lowest level. Shown only if the template defines folder levels,
            // and enabled where it applies, with a tooltip saying why not (set when the menu opens)
            MenuItem menuItemMoveUpToLevel = new()
            {
                Name = "MoveUpToLevelMenuItem",
                Tag = tvi,
                Visibility = Visibility.Collapsed
            };
            ToolTipService.SetShowOnDisabled(menuItemMoveUpToLevel, true);
            menuItemMoveUpToLevel.Click += MenuItemMoveUpToLevel_Click;
            contextMenu.Items.Add(menuItemMoveUpToLevel);
            MenuItem menuItemMoveDownToLevel = new()
            {
                Name = "MoveDownToLevelMenuItem",
                Tag = tvi,
                Visibility = Visibility.Collapsed
            };
            ToolTipService.SetShowOnDisabled(menuItemMoveDownToLevel, true);
            menuItemMoveDownToLevel.Click += MenuItemMoveDownToLevel_Click;
            contextMenu.Items.Add(menuItemMoveDownToLevel);

            // Folder data: copy a folder's data, paste it into another folder at the same level, and edit it (creating it if needed).
            // Shown only if the template defines folder levels; enabled and described when the menu opens
            contextMenu.Items.Add(new Separator { Name = "FolderDataSeparator", Visibility = Visibility.Collapsed });
            MenuItem menuItemCopyFolderData = new()
            {
                Name = "CopyFolderDataMenuItem",
                Header = "Copy folder data",
                Tag = tvi,
                Visibility = Visibility.Collapsed
            };
            ToolTipService.SetShowOnDisabled(menuItemCopyFolderData, true);
            menuItemCopyFolderData.Click += MenuItemCopyFolderData_Click;
            contextMenu.Items.Add(menuItemCopyFolderData);
            MenuItem menuItemPasteFolderData = new()
            {
                Name = "PasteFolderDataMenuItem",
                Header = "Paste folder data",
                Tag = tvi,
                Visibility = Visibility.Collapsed
            };
            ToolTipService.SetShowOnDisabled(menuItemPasteFolderData, true);
            menuItemPasteFolderData.Click += MenuItemPasteFolderData_Click;
            contextMenu.Items.Add(menuItemPasteFolderData);
            MenuItem menuItemEditFolderData = new()
            {
                Name = "EditFolderDataMenuItem",
                Header = "Edit folder data...",
                Tag = tvi,
                Visibility = Visibility.Collapsed
            };
            ToolTipService.SetShowOnDisabled(menuItemEditFolderData, true);
            menuItemEditFolderData.Click += MenuItemEditFolderData_Click;
            contextMenu.Items.Add(menuItemEditFolderData);

            return contextMenu;
        }

        // Each folder's context menu is made the first time it is opened, rather than for every folder whenever the tree is rebuilt
        // (after every folder edit), which with thousands of folders made each rebuild take seconds. Until then the folder has an
        // empty placeholder menu, whose Tag says whether it is the root folder's.
        private void TreeViewItemSetContextMenuPlaceholder(TreeViewItem tvi, bool isRootFolder)
        {
            tvi.ContextMenu = new() { Tag = new ContextMenuPlaceholder(isRootFolder) };
            tvi.ContextMenuOpening += ContextMenu_ContextMenuOpening;
        }

        private sealed record ContextMenuPlaceholder(bool IsRootFolder);

        // When the context menu when it is opened,
        // - make it, if it is still the placeholder
        // - enable or disable the Delete menu item as needed.
        private void ContextMenu_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (sender is TreeViewItem tvi)
            {
                tvi.IsSelected = true;
                e.Handled = true; // So it doesn't propagate up the hierarchy
                ContextMenu cm = tvi.ContextMenu;
                if (null == cm || tvi.Tag is not Node node)
                {
                    return;
                }
                if (cm.Tag is ContextMenuPlaceholder placeholder)
                {
                    cm = TreeViewItemCreateContextMenu(tvi, node.FolderExists, node.ContainsImages, false == placeholder.IsRootFolder, placeholder.IsRootFolder);
                    tvi.ContextMenu = cm;
                }

                cm.IsOpen = true;

                string newFolderPath = Path.Combine(this.RootPathToImages, node.Path);
                if (LogicalTreeHelper.FindLogicalNode(cm, "DeleteMenuItem") is MenuItem deleteMenuItem)
                {
                    // Enabled for any folder on disk. If it can't be deleted (it isn't empty, or Timelapse still has files in it),
                    // DeleteFolder says why, rather than the item just being disabled
                    deleteMenuItem.IsEnabled = node.FolderExists && Directory.Exists(newFolderPath);
                }

                // Move up/down to the lowest level: shown whenever the template defines folder levels, and enabled only for folders that don't fit
                // them in a way the command can fix (the tooltip says why not)
                int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
                Visibility levelsVisibility = lowestLevel > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (LogicalTreeHelper.FindLogicalNode(cm, "MoveUpToLevelMenuItem") is MenuItem moveUpMenuItem)
                {
                    moveUpMenuItem.Header = $"Move up to the {LevelName(lowestLevel)} level...";
                    moveUpMenuItem.Visibility = levelsVisibility;
                    moveUpMenuItem.IsEnabled = CanMoveUpToLowestLevel(node);
                    moveUpMenuItem.ToolTip = MoveUpToLowestLevelToolTip(node, lowestLevel);
                }
                if (LogicalTreeHelper.FindLogicalNode(cm, "MoveDownToLevelMenuItem") is MenuItem moveDownMenuItem)
                {
                    moveDownMenuItem.Header = $"Move down to the {LevelName(lowestLevel)} level...";
                    moveDownMenuItem.Visibility = levelsVisibility;
                    moveDownMenuItem.IsEnabled = CanMoveDownToLowestLevel(node);
                    moveDownMenuItem.ToolTip = MoveDownToLowestLevelToolTip(node, lowestLevel);
                }

                UpdateFolderDataMenuItems(cm, node, lowestLevel);
            }
        }

        #region Folder data: copy, paste and show
        // Folder data copied with Copy folder data: its level, the folder it came from, and its values (data label, value) as they were when copied.
        // Folder edits never copy folder data; this is the deliberate way to give a folder the same data as another, then edit it.
        private sealed record CopiedFolderData(int Level, string FromPath, Dictionary<string, string> Values);
        private CopiedFolderData copiedFolderData;

        // Show the folder data items only if the template defines folder levels, and enable each where it applies, with a tooltip saying why not
        private void UpdateFolderDataMenuItems(ContextMenu cm, Node node, int lowestLevel)
        {
            Visibility visibility = lowestLevel > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (LogicalTreeHelper.FindLogicalNode(cm, "FolderDataSeparator") is Separator separator)
            {
                separator.Visibility = visibility;
            }
            MenuItem copyItem = LogicalTreeHelper.FindLogicalNode(cm, "CopyFolderDataMenuItem") as MenuItem;
            MenuItem pasteItem = LogicalTreeHelper.FindLogicalNode(cm, "PasteFolderDataMenuItem") as MenuItem;
            MenuItem editItem = LogicalTreeHelper.FindLogicalNode(cm, "EditFolderDataMenuItem") as MenuItem;
            foreach (MenuItem item in new[] { copyItem, pasteItem, editItem }.Where(item => item != null))
            {
                item.Visibility = visibility;
            }
            if (lowestLevel <= 0)
            {
                return;
            }

            string path = node.Path ?? string.Empty;
            int level = LevelOf(path);
            bool isAtALevel = level <= lowestLevel;
            bool hasData = isAtALevel && GetFolderDataValues(level, path) != null;
            string belowLowest = $"This folder is below the lowest ({LevelName(lowestLevel)}) level, so it can't have folder data";
            if (copyItem != null)
            {
                copyItem.IsEnabled = hasData && level > 1;
                copyItem.ToolTip = false == isAtALevel ? belowLowest
                    : level <= 1 ? "The root folder is the only folder at its level, so its data can't be pasted anywhere else"
                    : hasData ? $"Copy this folder's {LevelName(level)} data, to paste it into another folder at the {LevelName(level)} level"
                    : $"This folder has no {LevelName(level)} data to copy";
            }
            if (pasteItem != null)
            {
                // Pasting into the folder it was copied from is allowed: its data may have changed or been deleted since (if it hasn't, Paste says so)
                string copiedFrom = copiedFolderData == null ? string.Empty
                    : $"the {LevelName(copiedFolderData.Level)} data copied from {Path.GetFileName(copiedFolderData.FromPath)}";
                pasteItem.IsEnabled = copiedFolderData != null && copiedFolderData.Level == level;
                pasteItem.ToolTip = copiedFolderData == null ? "First copy a folder's data (Copy folder data)"
                    : false == isAtALevel ? belowLowest
                    : copiedFolderData.Level != level ? $"You copied {copiedFrom}, which can only be pasted into a folder at the {LevelName(copiedFolderData.Level)} level"
                    : hasData ? $"Replace this folder's {LevelName(level)} data with {copiedFrom} (you'll be warned first)"
                    : $"Give this folder {copiedFrom}";
            }
            if (editItem != null)
            {
                editItem.IsEnabled = isAtALevel;
                editItem.ToolTip = false == isAtALevel ? belowLowest
                    : hasData ? $"Show and edit this folder's {LevelName(level)} data"
                    : $"This folder has no {LevelName(level)} data yet: create it, and fill it in";
            }
        }

        // A folder's data at a level as (data label, value), or null if it has none. Paths match regardless of capitalization
        private Dictionary<string, string> GetFolderDataValues(int level, string path)
        {
            if (FileDatabase.MetadataTablesByLevel == null || false == FileDatabase.MetadataTablesByLevel.TryGetValue(level, out DataTableBackedList<MetadataRow> rows) || rows == null)
            {
                return null;
            }
            MetadataRow row = rows.FirstOrDefault(r => string.Equals(r[DatabaseColumn.FolderDataPath] ?? string.Empty, path ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            return row == null
                ? null
                : rows.ColumnNames.Where(column => column != DatabaseColumn.ID && column != DatabaseColumn.FolderDataPath).ToDictionary(column => column, column => row[column]);
        }

        // A level's fields as (data label, label), in the order they are shown when entering data
        private List<(string DataLabel, string Label)> FolderDataFields(int level)
        {
            if (FileDatabase.MetadataControlsByLevel == null || false == FileDatabase.MetadataControlsByLevel.TryGetValue(level, out var controls) || controls == null)
            {
                return [];
            }
            return [.. controls.OrderBy(control => control.ControlOrder)
                .Where(control => false == string.IsNullOrEmpty(control.DataLabel) && control.DataLabel != DatabaseColumn.ID)
                .Select(control => (control.DataLabel, string.IsNullOrWhiteSpace(control.Label) ? control.DataLabel : control.Label))];
        }

        // A value as shown in a dialog's formatted text: on one line, shortened if long, brackets made safe, and (blank) if empty
        private static string FormattedValue(string value)
        {
            const int maximumLength = 40;
            if (string.IsNullOrWhiteSpace(value))
            {
                return "(blank)";
            }
            value = value.Trim().Replace("\r", " ").Replace("\n", " ").Replace('[', '(').Replace(']', ')');
            return value.Length > maximumLength ? value[..(maximumLength - 1)] + "…" : value;
        }

        // Copy folder data: remember the folder's data at its level as it is now, to paste into another folder at that level
        private void MenuItemCopyFolderData_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: TreeViewItem tvi } || tvi.Tag is not Node node)
            {
                return;
            }
            string path = node.Path ?? string.Empty;
            int level = LevelOf(path);
            Dictionary<string, string> values = GetFolderDataValues(level, path);
            if (values == null || level <= 1)
            {
                return;
            }
            copiedFolderData = new(level, path, values);
            Flash(tvi);
        }

        // Paste folder data: give the folder the copied data at its level, replacing any data it has there (after a warning if that loses values).
        // Undo puts back its old data, or removes the pasted data if it had none.
        private void MenuItemPasteFolderData_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: TreeViewItem tvi } || tvi.Tag is not Node node || copiedFolderData == null)
            {
                return;
            }
            string path = node.Path ?? string.Empty;
            int level = LevelOf(path);
            if (level != copiedFolderData.Level || level <= 1)
            {
                return;
            }
            string levelName = LevelName(level);
            string fromName = $"[i]{Path.GetFileName(copiedFolderData.FromPath)}[/i]";
            Dictionary<string, string> existing = GetFolderDataValues(level, path);

            // Warn if any filled-in value would be overwritten, listing the fields that change
            if (existing != null && existing.Values.Any(value => false == string.IsNullOrWhiteSpace(value)))
            {
                List<string> changes = [.. FolderDataFields(level)
                    .Where(field => false == string.Equals(existing.GetValueOrDefault(field.DataLabel) ?? string.Empty,
                                                           copiedFolderData.Values.GetValueOrDefault(field.DataLabel) ?? string.Empty, StringComparison.Ordinal))
                    .Select(field => $"[li 2][e]{field.Label}:[/e] {FormattedValue(existing.GetValueOrDefault(field.DataLabel))} → {FormattedValue(copiedFolderData.Values.GetValueOrDefault(field.DataLabel))}")];
                if (changes.Count == 0)
                {
                    DisplayFeedback("Nothing was pasted", $"[i]{node.Name}[/i] already has the same {levelName} data as {fromName}.");
                    return;
                }
                const int maximumNamed = 10;
                string changeList = string.Concat(changes.Take(maximumNamed)) + (changes.Count > maximumNamed ? $"[li 2]...and {changes.Count - maximumNamed} more" : string.Empty);
                if (false == Dialogs.FolderEditorConfirmDialog(ParentDialogWindow, $"Pasting {levelName} data into {node.Name}",
                        $"Paste the {levelName} data copied from {fromName} into [i]{node.Name}[/i]?" +
                        $"[li]{Dialogs.AlertSign}Its own {levelName} data will be overwritten:" + changeList,
                        null, null,
                        "[li][b]OK[/b] replaces its data with the copied data. [i]Undo[/i] puts its old data back." +
                        "[li][b]Cancel[/b] leaves its data as it is.",
                        null, null, null, out _))
                {
                    return;
                }
            }

            // Keep the folder's current row (with its ID) so Undo can put it back
            FileDatabase.FolderDataRowCopy savedRow = CopyFolderDataRow(level, path);
            if (false == FileDatabase.SetFolderDataRow(level, path, copiedFolderData.Values))
            {
                DisplayFeedback("Nothing was pasted", "Timelapse couldn't update its data file with the folder data.");
                return;
            }
            WereEditsMade = true;
            PathList pathListBefore = MyPathList.DeepClone();
            RebuildTreeAndNodes();
            Flash(TreeViewFindMatchingPath(path));
            AddUndoStep($"paste {levelName} data into {node.Name}",
                savedRow == null ? "The pasted folder data will be removed." : "Its old folder data will be put back.", pathListBefore,
                () => UndoFolderDataChange(level, path, savedRow));
        }

        // Undo a change to one folder's data (Paste folder data, Edit folder data): put back the folder's old data at that level (savedRow),
        // or remove its data if it had none before (null)
        private (bool Done, string FlashPath) UndoFolderDataChange(int level, string path, FileDatabase.FolderDataRowCopy savedRow)
        {
            if (false == FileDatabase.PutBackFolderDataRow(level, path, savedRow))
            {
                DisplayFeedback("Nothing was undone", "Timelapse couldn't update its data file to put the folder data back.");
                return (false, null);
            }
            return (true, path);
        }

        // A copy of a folder's data row at a level (every column, including its ID and its path as stored), or null if it has none.
        // Paths match regardless of capitalization. Also for the root folder (level 1)
        private FileDatabase.FolderDataRowCopy CopyFolderDataRow(int level, string path)
        {
            if (FileDatabase.MetadataTablesByLevel == null || false == FileDatabase.MetadataTablesByLevel.TryGetValue(level, out DataTableBackedList<MetadataRow> rows) || rows == null)
            {
                return null;
            }
            MetadataRow row = rows.FirstOrDefault(r => string.Equals(r[DatabaseColumn.FolderDataPath] ?? string.Empty, path ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            return row == null ? null : new(level, rows.ColumnNames.ToDictionary(column => column, column => row[column]));
        }

        // Whether two copies of a folder's data row hold the same values (both null: the folder had no data either time)
        private static bool IsSameFolderData(FileDatabase.FolderDataRowCopy first, FileDatabase.FolderDataRowCopy second)
        {
            if (first == null || second == null)
            {
                return first == null && second == null;
            }
            return first.Values.Count == second.Values.Count
                   && first.Values.All(pair => second.Values.TryGetValue(pair.Key, out string value) && string.Equals(pair.Value ?? string.Empty, value ?? string.Empty, StringComparison.Ordinal));
        }

        // Edit folder data: the folder's data at its level in a dialog with the same panel as the main window's folder data tab (without its
        // folder navigation), where its data can be created and edited. Changes are saved as they are made; if any were, they become one
        // Undo step here, which puts the folder's data back as it was (or removes it, if it was created).
        private void MenuItemEditFolderData_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: TreeViewItem tvi } || tvi.Tag is not Node node)
            {
                return;
            }
            string path = node.Path ?? string.Empty;
            int level = LevelOf(path);
            if (level > (FileDatabase.MetadataInfo?.RowCount ?? 0))
            {
                return;
            }
            string levelName = LevelName(level);
            bool isRoot = string.IsNullOrEmpty(path);
            string folderName = isRoot ? "the root folder" : $"[i]{node.Name}[/i]";

            // The folder's data before, and its path as stored (the data is found by that exact path when saving, so it's used for the panel)
            FileDatabase.FolderDataRowCopy before = CopyFolderDataRow(level, path);
            string folderDataPath = before?.Values.GetValueOrDefault(DatabaseColumn.FolderDataPath) ?? path;

            string what = $"The {levelName} data of {folderName}" + (isRoot ? "." : $" ({path}).") +
                          (before == null ? " It has none yet: create it with the button below, then fill it in." : string.Empty) +
                          "[br]Changes are saved as you make them. The Folder Editor's [i]Undo[/i] reverses them all at once.";
            FolderDataEditor editor = new(ParentDialogWindow, level, folderDataPath, $"{levelName} data of {(isRoot ? "the root folder" : node.Name)}", what);
            editor.ShowDialog();

            FileDatabase.FolderDataRowCopy after = CopyFolderDataRow(level, folderDataPath);
            if (IsSameFolderData(before, after))
            {
                return;
            }
            WereEditsMade = true;
            PathList pathListBefore = MyPathList.DeepClone();
            RebuildTreeAndNodes();
            Flash(TreeViewFindMatchingPath(path));
            AddUndoStep($"edit the {levelName} data of {(isRoot ? "the root folder" : node.Name)}",
                before == null ? "The folder data created will be removed." : "Its folder data will be put back as it was.", pathListBefore,
                () => UndoFolderDataChange(level, folderDataPath, before));
        }
        #endregion

        // Find this missing folder: the Edit | Try to find missing folders dialog, but for the files in this folder and its sub-folders
        // that are missing. If any are found, the tree is reloaded to show the folders where they now are.
        private async void MenuItemFindMissingFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is not MenuItem { Tag: TreeViewItem tvi } || tvi.Tag is not Node node)
                {
                    return;
                }
                List<string> missingRelativePaths = TimelapseWindow.GetMissingFolders(FileDatabase, node.Path);
                if (missingRelativePaths.Count > 0)
                {
                    // What Undo needs to put back: the folder list, the files' paths, and the folder data (which finding them can move)
                    PathList pathListBefore = MyPathList.DeepClone();
                    List<(long Id, string RelativePath)> oldFilePaths = FileDatabase.GetFileIdsAndPathsInFolders(missingRelativePaths);
                    var savedFolderData = FileDatabase.CopyAllFolderDataRows();
                    // The search shows the Folder editor's busy indicator, whose Cancel button stops it
                    if (true != await TimelapseWindow.CorrectForMissingFoldersAsync(ParentDialogWindow, FileDatabase, missingRelativePaths,
                            (ParentDialogWindow as Dialog.RelativePathEditor)?.BusyCancelIndicator))
                    {
                        // Cancelled, or nothing was changed
                        return;
                    }
                    WereEditsMade = true;
                    string folderPath = node.Path ?? string.Empty;
                    string folderName = string.IsNullOrEmpty(folderPath) ? "the root folder" : node.Name;
                    AddUndoStep($"find the missing folder {folderName}", "Its files will be shown as missing again.", pathListBefore,
                        () => UndoFindMissingFolder(folderPath, oldFilePaths, savedFolderData, pathListBefore));
                }
                // Reload the tree, also when nothing was missing after all (e.g., the folder was put back in File Explorer meanwhile)
                await AsyncInitialize(ParentDialogWindow, FileDatabase, initializeProgressHandler, initializeCancelTokenSource);
            }
            catch (Exception ex)
            {
                TracePrint.CatchException(ex.Message);
            }
        }

        private void MenuItemNewFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { Tag: TreeViewItem { Tag: Node node } tvi })
            {
                // If folder levels are used, confirm a new folder that would be below the lowest level
                int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
                if (lowestLevel > 1 && LevelOf(node.Path) + 1 > lowestLevel)
                {
                    string parentName = string.IsNullOrEmpty(node.Path) ? "the root folder" : node.Name;
                    string levelNames = string.Join(" › ", Enumerable.Range(1, lowestLevel).Select(LevelName));
                    if (true != Dialogs.FolderEditorNewEmptyFolderBeyondLevelsWarning(ParentDialogWindow, parentName, LevelName(lowestLevel), levelNames))
                    {
                        return;
                    }
                }
                PathList pathListBefore = MyPathList.DeepClone();
                TreeViewItem newFolderTvi = CreateNewFolder(tvi, true);
                if (newFolderTvi?.Tag is Node newFolderNode)
                {
                    // Recorded before the new folder's name is edited, which (if changed) is a rename step of its own
                    string newFolderPath = newFolderNode.Path;
                    AddUndoStep($"create the folder {newFolderNode.Name}", null, pathListBefore, () => UndoCreateFolder(newFolderPath));
                }
            }
        }

        // The tooltips of Move up / Move down to the lowest level: what it does if it applies to the folder, otherwise why not
        // (in the same order as the checks in CanMoveUpToLowestLevel and CanMoveDownToLowestLevel)
        private string MoveUpToLowestLevelToolTip(Node node, int lowestLevel)
        {
            string lowestName = LevelName(lowestLevel);
            return lowestLevel < 2 ? "Your template has only one folder level, so there is no level to move a folder into"
                : LevelOf(node.Path) <= lowestLevel ? $"Only for a folder below the {lowestName} level"
                : "Move this folder, with its sub-folders, into the folder above it at the level just above the lowest level, so it's at the lowest level";
        }

        private string MoveDownToLowestLevelToolTip(Node node, int lowestLevel)
        {
            string lowestName = LevelName(lowestLevel);
            int level = LevelOf(node.Path);
            return lowestLevel < 2 ? "Your template has only one folder level, so there are no levels to create above a folder"
                : string.IsNullOrEmpty(node.Path) ? "The root folder can't be moved"
                : level == lowestLevel ? $"This folder is already at the {lowestName} level"
                : level > lowestLevel ? $"Only for a folder above the {lowestName} level (this one is below it: use Move up)"
                : false == node.ContainsImages ? $"Only for a folder with image or video files of its own (a folder without them fits above the {lowestName} level)"
                : node.Children.Count > 0 ? $"Only for a folder without sub-folders, as they would end up below the {lowestName} level (Preview and repair... can fix this folder)"
                : false == node.FolderExists ? "This folder is missing on disk (use Find this missing folder... first)"
                : "Create new folders named after the levels, and move this folder into them, so it's at the lowest level";
        }

        // Move up to the lowest level: for a folder below the lowest level, when there is a level above the lowest one to move it into
        // (with only one level, every sub-folder is below it, and there is nowhere to move it).
        private bool CanMoveUpToLowestLevel(Node node)
        {
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            return lowestLevel >= 2 && LevelOf(node.Path) > lowestLevel;
        }

        // Move down to the lowest level: for a folder on disk above the lowest level (not the root), with files of its own and no sub-folders.
        // (One with sub-folders would take them below the lowest level; an empty one fits, e.g., a Station without Deployments yet)
        private bool CanMoveDownToLowestLevel(Node node)
        {
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            return lowestLevel >= 2 && false == string.IsNullOrEmpty(node.Path) && LevelOf(node.Path) < lowestLevel
                   && node.ContainsImages && node.Children.Count == 0 && node.FolderExists;
        }

        // Move a folder below the lowest level up to it: into its ancestor at the level just above the lowest one, as if dragged there
        // (same confirmation, and the same folder data rules: it has no data at its new level, so its files show that level as blank, see PlanFolderDataTransfers)
        private void MenuItemMoveUpToLevel_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: TreeViewItem tvi } || tvi.Tag is not Node node || false == CanMoveUpToLowestLevel(node))
            {
                return;
            }
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            string destinationPath = UpDestination(node.Path, lowestLevel);
            TreeViewItem destinationTvi = destinationPath == null ? null : TreeViewFindMatchingPath(destinationPath);
            if (destinationTvi == null)
            {
                Flash(tvi);
                return;
            }
            MoveDraggedItem(tvi, destinationTvi);
        }

        // Move a folder above the lowest level down to it, by putting new folders above it named after the levels they are at
        // (e.g., with levels Root › Station › Deployment, Root\A becomes Root\Station_1\A, or Station_2... if that name is taken).
        // The new folders are created first, then the folder is moved into the deepest one as if dragged there (same confirmation, and the
        // same folder data rules: its data goes to the new folder at its old level). If the move is cancelled or fails, the new folders are removed.
        // Undo reverses the move and the new folders as one step.
        private void MenuItemMoveDownToLevel_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { Tag: TreeViewItem { Tag: Node node } } && CanMoveDownToLowestLevel(node))
            {
                MoveDownToLowestLevel(node, true);
            }
        }

        // Returns whether the folder was moved. confirm false (for Repair): no confirmation, and a refusal is put in quietMoveRefusal instead of shown
        private bool MoveDownToLowestLevel(Node node, bool confirm)
        {
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            int level = LevelOf(node.Path);
            string parentPath = GetParent(node.Path);
            if (false == Directory.Exists(Path.Combine(RootPathToImages, parentPath)) || false == Directory.Exists(Path.Combine(RootPathToImages, node.Path)))
            {
                const string missing = "It, or the folder it is in, is missing on disk.";
                if (false == confirm)
                {
                    quietMoveRefusal = missing;
                    return false;
                }
                Flash(TreeViewFindMatchingPath(node.Path));
                DisplayFeedback("The folder was not moved", $"[i]{node.Path}[/i]: {missing}");
                return false;
            }

            List<string> newFolderPaths = PlanNewFolderPaths(parentPath, level, lowestLevel - 1, null);

            // Create the new folders on disk, and show them in the tree just before the folder
            PathList pathListBefore = MyPathList.DeepClone();
            List<string> createdFolderPaths = [];
            foreach (string newFolderPath in newFolderPaths)
            {
                CreateSubfolderResultEnum result = DoCreateNewFolder(GetParent(newFolderPath), Path.GetFileName(newFolderPath));
                if (result != CreateSubfolderResultEnum.Success)
                {
                    RemoveEmptyCreatedFolders(createdFolderPaths);
                    if (false == confirm)
                    {
                        quietMoveRefusal = $"Windows could not create the new folder [i]{newFolderPath}[/i].";
                        return false;
                    }
                    Dialogs.RenameRelativePathError(ParentDialogWindow, result, GetParent(newFolderPath), Path.GetFileName(newFolderPath));
                    return false;
                }
                createdFolderPaths.Add(newFolderPath);
            }
            int index = MyPathList.Items.FindIndex(item => string.Equals(item.Path, node.Path, StringComparison.OrdinalIgnoreCase));
            MyPathList.Items.InsertRange(index < 0 ? MyPathList.Items.Count : index, newFolderPaths.Select(path => new PathItem(path, false)));
            RebuildTreeAndNodes();

            // Move the folder into the deepest new folder, saying in the confirmation that the new folders were made for this
            string newFoldersNote = newFolderPaths.Count == 1
                ? $"[li][i]{Path.GetFileName(newFolderPaths[0])}[/i] is a new {LevelName(level)} folder made for this ([b]Cancel[/b] removes it)."
                : $"[li]The new folders {string.Join(" › ", newFolderPaths.Select(path => $"[i]{Path.GetFileName(path)}[/i]"))} were made for this ([b]Cancel[/b] removes them).";
            TreeViewItem sourceTvi = TreeViewFindMatchingPath(node.Path);
            TreeViewItem destinationTvi = TreeViewFindMatchingPath(newFolderPaths[^1]);
            int undoStepCount = undoSteps.Count;
            if (sourceTvi == null || destinationTvi == null || false == MoveDraggedItem(sourceTvi, destinationTvi, newFoldersNote, confirm))
            {
                RemoveEmptyCreatedFolders(createdFolderPaths);
                RebuildTreeAndNodes();
                return false;
            }

            // Make the move and the new folders one undo step: undo the move, then remove the new folders
            if (undoSteps.Count == undoStepCount + 1)
            {
                UndoStep moveStep = undoSteps.Pop();
                AddUndoStep($"move {node.Name} down to the {LevelName(lowestLevel)} level", moveStep.Note, pathListBefore, () =>
                {
                    (bool done, string flashPath) = moveStep.Undo();
                    if (done)
                    {
                        RemoveEmptyCreatedFolders(createdFolderPaths);
                    }
                    return (done, flashPath);
                });
            }
            return true;
        }

        // New folders, one inside the other in startFolderPath, one per level from fromLevel to toLevel, named after the level: those Move down
        // puts above a folder, and those Repair moves a folder's files into. A name is taken if a folder or file has it, if Timelapse still has
        // folder data for a folder of that name (which the new folder would otherwise pick up), or if it is in reservedPaths (new folders already
        // planned, so Repair's preview names them as the moves will; may be null)
        private List<string> PlanNewFolderPaths(string startFolderPath, int fromLevel, int toLevel, HashSet<string> reservedPaths)
        {
            List<string> newFolderPaths = [];
            string folderPath = startFolderPath ?? string.Empty;
            for (int newLevel = fromLevel; newLevel <= toLevel; newLevel++)
            {
                // Always numbered, starting at _1 (Station_1, Station_2...), so new folders are named consistently
                string baseName = FolderNameForLevel(newLevel);
                int suffix = 1;
                string name = $"{baseName}_{suffix}";
                while (IsNameTakenInFolder(folderPath, name) || FileDatabase.GetFolderDataInOrUnderFolder(JoinPath(folderPath, name)).Count > 0
                       || (reservedPaths?.Contains(JoinPath(folderPath, name)) ?? false))
                {
                    suffix++;
                    name = $"{baseName}_{suffix}";
                }
                folderPath = JoinPath(folderPath, name);
                newFolderPaths.Add(folderPath);
            }
            reservedPaths?.UnionWith(newFolderPaths);
            return newFolderPaths;
        }

        // A folder name for a level: its name, with any characters a folder name can't have replaced by _
        private string FolderNameForLevel(int level)
        {
            string name = new([.. LevelName(level).Select(c => invalidChars.Contains(c) ? '_' : c)]);
            name = name.Trim().TrimEnd('.');
            return string.IsNullOrEmpty(name) ? $"Level{level}" : name;
        }

        // Remove folders the editor just made (deepest first), from disk and the folder list, if they are still empty
        private void RemoveEmptyCreatedFolders(List<string> folderPaths)
        {
            foreach (string folderPath in Enumerable.Reverse(folderPaths))
            {
                string fullPath = Path.Combine(RootPathToImages, folderPath);
                try
                {
                    if (Directory.Exists(fullPath) && false == Directory.EnumerateFileSystemEntries(fullPath).Any() && FileDatabase.CountFilesInOrUnderFolder(folderPath) == 0)
                    {
                        Directory.Delete(fullPath);
                    }
                }
                catch (Exception e)
                {
                    TracePrint.CatchException(e.Message);
                }
                if (false == Directory.Exists(fullPath))
                {
                    MyPathList.Items.RemoveAll(item => string.Equals(item.Path, folderPath, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        private void MenuItemMoveImagesToNewFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi)
            {
                TreeViewItem tvi = (TreeViewItem)mi.Tag;
                Node node = (Node)tvi.Tag;
                MoveImagesToNewFolder(tvi, node);
            }
        }

        private void MenuItemRenameFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi)
            {
                InitiateRenameUI((TreeViewItem)mi.Tag);
            }
        }

        // Rename the files in this folder (only), via the Rename files dialog
        private void MenuItemRenameFiles_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: TreeViewItem tvi } || tvi.Tag is not Node node)
            {
                return;
            }
            if (false == node.FolderExists || false == Directory.Exists(Path.Combine(this.RootPathToImages, node.Path)))
            {
                Flash(tvi);
                return;
            }
            RenameFilesInFolder dialog = new(ParentDialogWindow, FileDatabase, node.Path);
            dialog.ShowDialog();
            if (dialog.RenamedFiles.Count > 0)
            {
                string folderPath = node.Path ?? string.Empty;
                List<(long Id, string OldName, string NewName)> renamedFiles = [.. dialog.RenamedFiles];
                string folderName = string.IsNullOrEmpty(folderPath) ? "the root folder" : node.Name;
                AddUndoStep($"rename {renamedFiles.Count} files in {folderName}", null, MyPathList.DeepClone(),
                    () => UndoRenameFiles(folderPath, renamedFiles));
            }
            else if (dialog.RenamedCount > 0)
            {
                // Files were renamed that aren't recorded (e.g., an earlier, interrupted rename was finished), so earlier steps may not apply
                ClearUndoSteps();
            }
            if (dialog.RenamedCount > 0 || dialog.WereFilesReleased)
            {
                // The folders are unchanged, but the main window must re-select its files to show their new names (and to
                // show its files again, as it let go of them for the rename even if that failed)
                WereEditsMade = true;
            }
        }

        private void MenuItemDeleteFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi)
            {
                DeleteFolder((TreeViewItem)mi.Tag);
            }
        }
        private void MenuOpenInExplorer_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi)
            {
                TreeViewItem tvi = (TreeViewItem)mi.Tag;
                Node node = (Node)tvi.Tag;

                // If the folder doesn't exists, flash the node and don't start the editing operation
                if (node.FolderExists)
                {
                    ProcessExecution.TryProcessStartUsingFileExplorerOnFolder(Path.Combine(this.RootPathToImages,
                        node.Path));
                }
                //FLASH FLASH FLASH
            }
        }
        #endregion

        #region Crash safety (journal) and path lengths
        // Start a change that moves a folder, or files, on disk and then updates the database, by saving its journal (see FolderEditJournal).
        // Refused if an earlier change's journal is still there (it is finished or put back when the image set is next opened), or if the
        // journal can't be saved: then it says why (or, if quiet, puts it in quietMoveRefusal), returns false, and nothing should be changed
        private bool TryBeginJournal(FolderEditJournal.Journal journal, bool quiet)
        {
            string problem = FolderEditJournal.Exists(FileDatabase)
                ? "An earlier change in the Folder Editor couldn't be finished. Close and reopen the image set, so Timelapse can finish it or put it back, then try again."
                : FolderEditJournal.TryBegin(FileDatabase, journal, out string saveProblem) ? null : saveProblem;
            if (problem == null)
            {
                return true;
            }
            if (quiet)
            {
                quietMoveRefusal = problem;
            }
            else
            {
                DisplayFeedback("Nothing was changed", problem);
            }
            return false;
        }

        private void EndJournal()
        {
            FolderEditJournal.End(FileDatabase);
        }

        // The journal for moving (or renaming) a folder from fromPath to toPath. Its probe is one file in or under the folder, whose relative path
        // the database update changes as MoveFolderPath does (toPath followed by the rest of its path), or else (if useFolderDataProbe) one of its
        // folder data rows, which the update moves or deletes. Not for Undo, which can put back data at fromPath that was there before the move
        private FolderEditJournal.Journal FolderMoveJournal(string description, string fromPath, string toPath, bool useFolderDataProbe = true)
        {
            FolderEditJournal.Journal journal = new()
            {
                Description = description,
                MovesAreFolders = true,
                Moves = [new() { From = fromPath, To = toPath }]
            };
            (long id, string relativePath) = FileDatabase.GetOneFileInFolder(fromPath, false);
            if (id >= 0)
            {
                journal.ProbeFileId = id;
                journal.ProbeOldRelativePath = relativePath;
                journal.ProbeNewRelativePath = NewPathOf(relativePath, fromPath, toPath);
            }
            else if (useFolderDataProbe && FileDatabase.GetFolderDataInOrUnderFolder(fromPath) is { Count: > 0 } folderData)
            {
                journal.ProbeDataLevel = folderData[0].Level;
                journal.ProbeOldDataPath = folderData[0].Path;
            }
            return journal;
        }

        // The journal for moving the files directly in fromFolderPath (full paths) into toFolderPath, which is a sub-folder of it or (for Undo)
        // the folder it is a sub-folder of, with the new folders made for them. Its probe is one of the files, whose relative path the database
        // update changes as MoveFilesInFolderIntoSubfolder (or MoveFilesInSubfolderBackToFolder) does
        private FolderEditJournal.Journal FilesMoveJournal(string description, string fromFolderPath, string toFolderPath, List<(string From, string To)> files, List<string> createdFolders)
        {
            FolderEditJournal.Journal journal = new()
            {
                Description = description,
                MovesAreFolders = false,
                Moves = [.. files.Select(file => new FolderEditJournal.Move { From = Path.GetRelativePath(RootPathToImages, file.From), To = Path.GetRelativePath(RootPathToImages, file.To) })],
                CreatedFolders = [.. createdFolders]
            };
            (long id, string relativePath) = FileDatabase.GetOneFileInFolder(fromFolderPath, true);
            if (id >= 0)
            {
                journal.ProbeFileId = id;
                journal.ProbeOldRelativePath = relativePath;
                journal.ProbeNewRelativePath = toFolderPath.Length > fromFolderPath.Length
                    ? (string.IsNullOrEmpty(fromFolderPath) ? toFolderPath : relativePath + charSeparator + toFolderPath[(fromFolderPath.Length + 1)..])
                    : relativePath[..toFolderPath.Length];
            }
            return journal;
        }

        // Why moving or renaming a folder (with everything in it) from oldPath to newPath would make a file's full path longer than Windows allows,
        // or null if it wouldn't. Uses the files Timelapse has in or under it
        private string PathTooLongProblem(string oldPath, string newPath)
        {
            int longest = FileDatabase.LongestRelativeFilePathInOrUnderFolder(oldPath);
            return longest == 0 ? null : PathLengthProblem(RootPathToImages.Length + 1 + longest - oldPath.Length + newPath.Length);
        }

        // Why moving a folder's own files into newFolderPath would make a file's full path longer than Windows allows, or null if it wouldn't.
        // Uses the files Timelapse has directly in the folder, and those given (e.g., found on disk)
        private string FilesPathTooLongProblem(string folderPath, string newFolderPath, IEnumerable<string> filePaths)
        {
            int longestName = Math.Max(FileDatabase.LongestFileNameInFolder(folderPath), filePaths.Select(file => Path.GetFileName(file).Length).DefaultIfEmpty(0).Max());
            return longestName == 0 ? null : PathLengthProblem(RootPathToImages.Length + 1 + newFolderPath.Length + 1 + longestName);
        }

        private static string PathLengthProblem(int longestPathLength)
        {
            return longestPathLength <= Constant.File.MaxPathLength
                ? null
                : $"Some of its files' paths would be {longestPathLength} characters long, but Windows allows at most {Constant.File.MaxPathLength}. Use shorter folder names.";
        }
        #endregion

        #region Repair folder structure
        // The reason the latest move without confirmation (confirm false) was refused, for Repair's summary
        private string quietMoveRefusal;

        // Repair (the Repair button in the repair preview, see BuildRepairPreview): move every folder with files that doesn't fit the folder levels,
        // and can be fixed, to the lowest level, as planned by PlanRepair. In this order (the plan names new folders in the same order, so the
        // preview shows what the moves will make):
        // - Files moved down: each folder on disk above the lowest level with files of its own and sub-folders (or the root folder, with files)
        //   gets new sub-folders named after the levels below it, and its files are moved into the deepest (see MoveFilesDownToLowestLevel).
        // - Moves up: each folder below the lowest level with files of its own goes into its ancestor just above the lowest level, deepest first
        //   (so the paths of folders still to move don't change). Its sub-folders without files come with it (they fit, as they have no files).
        // - Moves down: each folder above the lowest level with files of its own and no sub-folders gets new folders above it, named after the levels.
        // Moves up and down are the same as the Move up/down commands, with the same folder data rules, but without confirming each.
        // Left as they are: missing folders above the lowest level, and folders whose files' paths would become longer than Windows allows.
        // The whole repair is one Undo step.
        // A summary is shown only if something wasn't moved; otherwise the tree and the levels status line show the result.
        private void RepairButton_Click(object sender, RoutedEventArgs e)
        {
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            RepairPlan plan = PlanRepair();
            ShowRepairPreview(false);
            if (plan == null || plan.IsEmpty)
            {
                return;
            }

            // The moves, as one undo step
            PathList pathListBefore = MyPathList.DeepClone();
            int undoStepCount = undoSteps.Count;
            int movedCount = 0;
            List<string> notMoved = [];
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                foreach (string path in plan.FilesDown.Select(item => item.Node.Path ?? string.Empty))
                {
                    quietMoveRefusal = null;
                    if (TreeViewFindMatchingPath(path)?.Tag is Node node && MoveFilesDownToLowestLevel(node))
                    {
                        movedCount++;
                    }
                    else
                    {
                        notMoved.Add($"{(string.IsNullOrEmpty(path) ? "The root folder" : $"[i]{path}[/i]")}'s files: {quietMoveRefusal ?? "they couldn't be moved."}");
                    }
                }
                foreach (Node node in plan.MovesUp.Select(item => item.Node))
                {
                    quietMoveRefusal = null;
                    string destinationPath = UpDestination(node.Path, lowestLevel);
                    TreeViewItem sourceTvi = TreeViewFindMatchingPath(node.Path);
                    TreeViewItem destinationTvi = destinationPath == null ? null : TreeViewFindMatchingPath(destinationPath);
                    if (sourceTvi != null && destinationTvi != null && MoveDraggedItem(sourceTvi, destinationTvi, null, false))
                    {
                        movedCount++;
                    }
                    else
                    {
                        notMoved.Add($"[i]{node.Path}[/i]: {quietMoveRefusal ?? "it couldn't be moved."}");
                    }
                }
                foreach (string path in plan.MovesDown.Select(item => item.Node.Path))
                {
                    quietMoveRefusal = null;
                    if (TreeViewFindMatchingPath(path)?.Tag is Node node && CanMoveDownToLowestLevel(node) && MoveDownToLowestLevel(node, false))
                    {
                        movedCount++;
                    }
                    else
                    {
                        notMoved.Add($"[i]{path}[/i]: {quietMoveRefusal ?? "it couldn't be moved."}");
                    }
                }
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
            if (undoSteps.Count > undoStepCount)
            {
                // Latest first. If one can't be undone, the steps before it stay undone, and Undo can be tried again from that one
                List<UndoStep> steps = [];
                while (undoSteps.Count > undoStepCount)
                {
                    steps.Add(undoSteps.Pop());
                }
                int undoneCount = 0;
                AddUndoStep($"repair the folder structure ({(steps.Count == 1 ? "1 move" : $"{steps.Count} moves")})",
                    "Every folder and file the repair moved, and the folder data it changed, will be put back.", pathListBefore, () =>
                    {
                        for (; undoneCount < steps.Count; undoneCount++)
                        {
                            if (false == steps[undoneCount].Undo().Done)
                            {
                                RebuildTreeAndNodes();
                                return (false, null);
                            }
                        }
                        return (true, null);
                    });
            }

            // A summary only if something wasn't moved (with the folders in Details if there are many)
            if (notMoved.Count > 0)
            {
                const int maximumNamed = 8;
                List<string> details = [];
                if (notMoved.Count > maximumNamed)
                {
                    details.Add(DetailsList("Folders not moved", notMoved));
                }
                string notMovedList = notMoved.Count <= maximumNamed
                    ? string.Concat(notMoved.Select(item => "[li]" + item))
                    : $"[li]{notMoved.Count} folders (listed in Details)";
                Dialogs.FolderEditorInformation(ParentDialogWindow, "Some folders weren't repaired",
                    (movedCount == 1 ? "1 move was made" : $"{movedCount} moves were made") +
                    (movedCount > 0 ? " ([i]Undo[/i] reverses them all)" : string.Empty) + ", but these weren't moved:" + notMovedList,
                    string.Join("[br 10]", details));
            }
        }

        private void CancelRepairButton_Click(object sender, RoutedEventArgs e)
        {
            ShowRepairPreview(false);
        }

        // What Repair would do: the folders whose files move down, and the folders moved up and down, each with the new paths planned in the
        // order the moves are made (so they are what the moves will make), and the folders left as they are, with why
        private sealed class RepairPlan
        {
            public List<(Node Node, List<string> NewFolders)> FilesDown { get; } = [];
            public List<(Node Node, string NewPath)> MovesUp { get; } = [];
            public List<(Node Node, List<string> NewFolders, string NewPath)> MovesDown { get; } = [];
            public List<(string Path, string Reason)> LeftAsTheyAre { get; } = [];
            public bool IsEmpty => FilesDown.Count == 0 && MovesUp.Count == 0 && MovesDown.Count == 0;
        }

        // Plan the repair of the folders as the tree shows them now (see RepairButton_Click), or null without folder levels
        private RepairPlan PlanRepair()
        {
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            if (lowestLevel <= 0 || TreeView.Items is not [TreeViewItem { Tag: Node rootNode }])
            {
                return null;
            }
            List<Node> nodes = [.. GetNodeAndDescendants(rootNode)];
            List<Node> movesUp = [.. nodes.Where(node => node.ContainsImages && CanMoveUpToLowestLevel(node)).OrderByDescending(node => LevelOf(node.Path))];
            List<Node> movesDown = [.. nodes.Where(CanMoveDownToLowestLevel)];
            List<Node> filesDown = [.. nodes.Where(node => node.ContainsImages && node.FolderExists && LevelOf(node.Path) < lowestLevel && false == movesDown.Contains(node))];
            RepairPlan plan = new();
            foreach (Node node in nodes.Where(node => node.ContainsImages && LevelOf(node.Path) != lowestLevel && lowestLevel > 1
                                                     && false == movesUp.Contains(node) && false == movesDown.Contains(node) && false == filesDown.Contains(node)))
            {
                plan.LeftAsTheyAre.Add((node.Path ?? string.Empty, "it is missing on disk, so its files can't be moved (use Find this missing folder... first)."));
            }

            // A move that would make a file's path longer than Windows allows is left out, and the names planned for it are freed again
            const string tooLongReason = "some of its files' paths would become longer than Windows allows (use shorter folder names).";
            HashSet<string> plannedFolderPaths = new(StringComparer.OrdinalIgnoreCase);
            foreach (Node node in filesDown)
            {
                List<string> newFolders = PlanNewFolderPaths(node.Path, LevelOf(node.Path) + 1, lowestLevel, plannedFolderPaths);
                if (FilesPathTooLongProblem(node.Path, newFolders[^1], []) == null)
                {
                    plan.FilesDown.Add((node, newFolders));
                    continue;
                }
                plannedFolderPaths.ExceptWith(newFolders);
                plan.LeftAsTheyAre.Add((node.Path ?? string.Empty, tooLongReason));
            }
            foreach (Node node in movesUp)
            {
                string newPath = PlanMovedFolderPath(UpDestination(node.Path, lowestLevel), node.Name, plannedFolderPaths);
                if (PathTooLongProblem(node.Path, newPath) == null)
                {
                    plan.MovesUp.Add((node, newPath));
                    continue;
                }
                plannedFolderPaths.Remove(newPath);
                plan.LeftAsTheyAre.Add((node.Path, tooLongReason));
            }
            foreach (Node node in movesDown)
            {
                List<string> newFolders = PlanNewFolderPaths(GetParent(node.Path), LevelOf(node.Path), lowestLevel - 1, plannedFolderPaths);
                string newPath = JoinPath(newFolders[^1], node.Name);
                if (PathTooLongProblem(node.Path, newPath) == null)
                {
                    plan.MovesDown.Add((node, newFolders, newPath));
                    continue;
                }
                plannedFolderPaths.ExceptWith(newFolders);
                plan.LeftAsTheyAre.Add((node.Path, tooLongReason));
            }
            return plan;
        }

        // The repair preview (Preview and repair...): beside the tree, the folders as Repair would leave them (from PlanRepair), read-only, with the
        // new and moved folders in blue and a tooltip saying what happens to each, above which are what Repair does and its Repair and Cancel buttons.
        // While shown, it is rebuilt whenever the tree is. Repair or Cancel hides it.
        private bool isRepairPreviewShown;

        private void RepairPreviewButton_Click(object sender, RoutedEventArgs e)
        {
            ShowRepairPreview(true);
        }

        private void ShowRepairPreview(bool show)
        {
            isRepairPreviewShown = show;
            PreviewColumn.Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            Visibility visibility = show ? Visibility.Visible : Visibility.Collapsed;
            OriginalHeader.Visibility = visibility;
            PreviewHeader.Visibility = visibility;
            PreviewTreeView.Visibility = visibility;
            RepairPreviewButton.IsEnabled = false == show;
            if (show)
            {
                BuildRepairPreview();
            }
            else
            {
                PreviewTreeView.Items.Clear();
            }
        }

        // Apply the plan to a copy of the folder list (with which folders have folder data, and which are missing), then show it as a tree.
        // Folder data follows the drag-move rules (see PlanFolderDataTransfers), and is never copied: a folder moved up has no data at the lowest
        // level (to be filled in); a folder moved down passes its data to the new folder at its old level; other data in a moved folder no longer fits, and goes
        private void BuildRepairPreview()
        {
            RepairPlan plan = PlanRepair();
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            if (plan == null || (plan.IsEmpty && plan.LeftAsTheyAre.Count == 0))
            {
                ShowRepairPreview(false);
                return;
            }
            List<PathItem> items = [.. MyPathList.Items.Select(item => new PathItem(item.Path ?? string.Empty, item.ContainsImages))];
            HashSet<string> withData = new(foldersWithData, StringComparer.OrdinalIgnoreCase);
            HashSet<string> missing = new(StringComparer.OrdinalIgnoreCase);
            if (TreeView.Items is [TreeViewItem { Tag: Node rootNode }])
            {
                missing.UnionWith(GetNodeAndDescendants(rootNode).Where(node => false == node.FolderExists).Select(node => node.Path ?? string.Empty));
            }
            Dictionary<string, string> changes = new(StringComparer.OrdinalIgnoreCase);
            // The folders left as they are: why, shown when pointing at one (they stay in red)
            foreach ((string path, string reason) in plan.LeftAsTheyAre)
            {
                changes[path] = CantBeRepaired + reason;
            }

            foreach ((Node node, List<string> newFolders) in plan.FilesDown)
            {
                string path = node.Path ?? string.Empty;
                items.ForEach(item => item.ContainsImages = item.ContainsImages && false == string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
                items.AddRange(newFolders.Select(newFolder => new PathItem(newFolder, newFolder == newFolders[^1])));
                newFolders.ForEach(newFolder => changes[newFolder] = "New folder");
                changes[newFolders[^1]] = $"New folder, with the files from {(string.IsNullOrEmpty(path) ? "the root folder" : path)}";
            }
            foreach ((Node node, string newPath) in plan.MovesUp)
            {
                MovePreviewPaths(items, [withData, missing], node.Path, newPath);
                withData.RemoveWhere(path => FileDatabase.IsSameOrUnderFolder(path, newPath));
                changes[newPath] = $"Moved up from {node.Path}. It has no {LevelName(lowestLevel)} data yet: fill it in after the repair, or paste data copied from another folder.";
            }
            foreach ((Node node, List<string> newFolders, string newPath) in plan.MovesDown)
            {
                bool passesData = withData.Contains(node.Path);
                items.AddRange(newFolders.Select(newFolder => new PathItem(newFolder, false)));
                MovePreviewPaths(items, [withData, missing], node.Path, newPath);
                withData.RemoveWhere(path => FileDatabase.IsSameOrUnderFolder(path, newPath));
                newFolders.ForEach(newFolder => changes[newFolder] = "New folder");
                if (passesData)
                {
                    withData.Add(newFolders[0]);
                    changes[newFolders[0]] = $"New folder, with {node.Name}'s {LevelName(LevelOf(node.Path))} data";
                }
                changes[newPath] = $"Moved down from {node.Path}";
            }

            // The tree, sorted by name, all open
            Node previewRoot = new()
            {
                FolderExists = true,
                ContainsImages = items.Any(item => string.IsNullOrEmpty(item.Path) && item.ContainsImages),
            };
            foreach (PathItem item in items.Where(item => false == string.IsNullOrEmpty(item.Path)).OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
            {
                previewRoot.AddPath(item);
            }
            List<(TextBlock Label, double UsedWidth)> labels = [];
            List<string> notFitting = [];
            PreviewTreeView.Items.Clear();
            PreviewTreeView.Items.Add(CreatePreviewTreeViewItem(previewRoot, RootFolderName, withData, missing, changes, labels, notFitting));
            if (labels.Count > 0)
            {
                double column = labels.Max(label => label.UsedWidth) + LevelLabelGap;
                foreach ((TextBlock label, double usedWidth) in labels)
                {
                    label.Margin = new(column - usedWidth, 0, 0, 0);
                }
            }
            // What Repair does, and what it leaves
            string left = plan.LeftAsTheyAre.Count switch
            {
                0 => string.Empty,
                1 => $" {(string.IsNullOrEmpty(plan.LeftAsTheyAre[0].Path) ? "The root folder" : plan.LeftAsTheyAre[0].Path)} can't be repaired: {plan.LeftAsTheyAre[0].Reason}",
                _ => $" {plan.LeftAsTheyAre.Count} folders can't be repaired (in red; point at one to see why)."
            };
            PreviewStatus.Text = plan.IsEmpty
                ? "Nothing can be repaired automatically." + left
                : "New and moved folders are in blue; point at one to see what happens to it." + left +
                  " Use the editor afterwards to fine tune the repair if needed. Undo reverses the whole repair.";
            RepairButton.IsEnabled = false == plan.IsEmpty;
        }

        // In the preview's folder list, move a folder and everything under it to newPath (also in the path sets, e.g., those with folder data),
        // keeping its old parent shown, as a move does
        private void MovePreviewPaths(List<PathItem> items, List<HashSet<string>> pathSets, string oldPath, string newPath)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (FileDatabase.IsSameOrUnderFolder(items[i].Path, oldPath))
                {
                    items[i] = new(NewPathOf(items[i].Path, oldPath, newPath), items[i].ContainsImages);
                }
            }
            foreach (HashSet<string> pathSet in pathSets)
            {
                List<string> moved = [.. pathSet.Where(path => FileDatabase.IsSameOrUnderFolder(path, oldPath))];
                pathSet.ExceptWith(moved);
                pathSet.UnionWith(moved.Select(path => NewPathOf(path, oldPath, newPath)));
            }
            string parent = GetParent(oldPath);
            if (false == string.IsNullOrEmpty(parent) && false == items.Any(item => string.Equals(item.Path, parent, StringComparison.OrdinalIgnoreCase)))
            {
                items.Add(new(parent, false));
            }
        }

        private const string CantBeRepaired = "Can't be repaired: ";

        private TreeViewItem CreatePreviewTreeViewItem(Node node, string name, HashSet<string> withData, HashSet<string> missing, Dictionary<string, string> changes,
            List<(TextBlock Label, double UsedWidth)> labels, List<string> notFitting)
        {
            string path = node.Path ?? string.Empty;
            StackPanel sp = CreateTreeViewItemHeaderAsStackPanel(name, node.ContainsImages, false == missing.Contains(path), withData.Contains(path));
            if (changes.TryGetValue(path, out string change))
            {
                // New and moved folders are in blue; those left as they are keep their color (their level label is red)
                TextBlock nameTextBlock = sp.Children.OfType<TextBlock>().First();
                nameTextBlock.ToolTip = change;
                if (false == change.StartsWith(CantBeRepaired, StringComparison.Ordinal))
                {
                    nameTextBlock.Foreground = Brushes.RoyalBlue;
                    nameTextBlock.FontWeight = FontWeights.SemiBold;
                }
            }
            AddLevelLabel(sp, node, node.ContainsImages, labels, notFitting);
            TreeViewItem tvi = new()
            {
                Header = sp,
                IsExpanded = true,
                Focusable = false,
            };
            foreach (Node child in node.Children.Values)
            {
                tvi.Items.Add(CreatePreviewTreeViewItem(child, child.Name, withData, missing, changes, labels, notFitting));
            }
            return tvi;
        }

        // Where Move up puts a folder: its ancestor just above the lowest level (the root folder if that is level 1)
        private static string UpDestination(string path, int lowestLevel)
        {
            return lowestLevel == 2 ? string.Empty : AncestorAtLevel(path, lowestLevel - 1);
        }

        // Where a folder moved without confirmation will end up: in the destination, renamed Name_1... if the name is taken there, or has
        // leftover folder data (as MoveDraggedItem does with confirm false), or is in reservedPaths (planned earlier); the result is added to it
        private string PlanMovedFolderPath(string destinationPath, string name, HashSet<string> reservedPaths)
        {
            string newName = name;
            for (int suffix = 1; IsNameTakenInFolder(destinationPath, newName) || FileDatabase.GetFolderDataInOrUnderFolder(JoinPath(destinationPath, newName)).Count > 0
                                 || reservedPaths.Contains(JoinPath(destinationPath, newName)); suffix++)
            {
                newName = $"{name}_{suffix}";
            }
            reservedPaths.Add(JoinPath(destinationPath, newName));
            return JoinPath(destinationPath, newName);
        }

        // Repair: move a folder's own image/video files into new sub-folders named after the levels below it, down to the lowest level
        // (e.g., with levels Root › Station › Deployment, the files of Station1, which also has sub-folders, go into Station1\Deployment_1).
        // The files keep all the folders they were in above them, so they keep showing the same folder data; the new folders have none.
        // No confirmation (Repair's preview covers it): a refusal is put in quietMoveRefusal. Undo moves the files back and removes the new folders.
        private bool MoveFilesDownToLowestLevel(Node node)
        {
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            string folderPath = node.Path ?? string.Empty;
            string fullFolderPath = Path.Combine(RootPathToImages, folderPath);
            if (false == Directory.Exists(fullFolderPath))
            {
                quietMoveRefusal = "It is missing on disk.";
                return false;
            }
            List<string> files = FilesFolders.GetAllImageAndVideoFilesInASingleFolder(fullFolderPath);
            if (files == null || files.Count == 0)
            {
                quietMoveRefusal = "It has no image or video files on disk to move.";
                return false;
            }

            // Refuse it if a file's path would become longer than Windows allows
            List<string> newFolderPaths = PlanNewFolderPaths(folderPath, LevelOf(folderPath) + 1, lowestLevel, null);
            string tooLong = FilesPathTooLongProblem(folderPath, newFolderPaths[^1], files);
            if (tooLong != null)
            {
                quietMoveRefusal = tooLong;
                return false;
            }

            // Create the new folders, and show them in the tree after the folder
            PathList pathListBefore = MyPathList.DeepClone();
            List<string> createdFolderPaths = [];
            foreach (string newFolderPath in newFolderPaths)
            {
                if (DoCreateNewFolder(GetParent(newFolderPath), Path.GetFileName(newFolderPath)) != CreateSubfolderResultEnum.Success)
                {
                    RemoveEmptyCreatedFolders(createdFolderPaths);
                    quietMoveRefusal = $"Windows could not create the new folder [i]{newFolderPath}[/i].";
                    return false;
                }
                createdFolderPaths.Add(newFolderPath);
            }
            int index = MyPathList.Items.FindIndex(item => string.Equals(item.Path ?? string.Empty, folderPath, StringComparison.OrdinalIgnoreCase));
            MyPathList.Items.InsertRange(index + 1, newFolderPaths.Select(path => new PathItem(path, false)));

            // Record the moves in the journal (for crash recovery), move the files on disk, stopping at the first that can't be moved,
            // then update the database
            string deepestPath = newFolderPaths[^1];
            string fullDeepestPath = Path.Combine(RootPathToImages, deepestPath);
            if (false == TryBeginJournal(FilesMoveJournal($"move the files of {(string.IsNullOrEmpty(folderPath) ? "the root folder" : folderPath)} into {deepestPath}", folderPath,
                    deepestPath, [.. files.Select(file => (file, Path.Combine(fullDeepestPath, Path.GetFileName(file))))], createdFolderPaths), true))
            {
                RemoveEmptyCreatedFolders(createdFolderPaths);
                RebuildTreeAndNodes();
                return false;
            }
            GlobalReferences.MainWindow.ReleaseFilesForRenaming(FileIDsDirectlyInFolder(folderPath));
            WereEditsMade = true;
            List<(string From, string To)> movedFiles = [];
            string failureReason = null;
            foreach (string file in files)
            {
                try
                {
                    string destinationFile = Path.Combine(fullDeepestPath, Path.GetFileName(file));
                    FilesFolders.RetryIfBriefIOFailure(() => File.Move(file, destinationFile));
                    movedFiles.Add((file, destinationFile));
                }
                catch (Exception e)
                {
                    failureReason = $"Windows could not move the file [i]{Path.GetFileName(file)}[/i]: {e.Message}";
                    break;
                }
            }
            if (failureReason == null && false == FileDatabase.MoveFilesInFolderIntoSubfolder(folderPath, deepestPath[(string.IsNullOrEmpty(folderPath) ? 0 : folderPath.Length + 1)..]))
            {
                failureReason = "Timelapse could not update its data file to the files' new folder.";
            }
            if (failureReason != null)
            {
                // Put back the files that were moved, and remove the new folders if that leaves them empty
                List<string> notMovedBack = [];
                for (int i = movedFiles.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        (string from, string to) = movedFiles[i];
                        FilesFolders.RetryIfBriefIOFailure(() => File.Move(to, from));
                    }
                    catch
                    {
                        notMovedBack.Add(Path.GetFileName(movedFiles[i].To));
                    }
                }
                RemoveEmptyCreatedFolders(createdFolderPaths);
                if (notMovedBack.Count > 0)
                {
                    // Not everything was put back, so earlier undo steps may no longer apply. The journal stays, so they're put back when
                    // the image set is next opened
                    ClearUndoSteps();
                    failureReason += $" {notMovedBack.Count} file(s) couldn't be put back, and are still in [i]{deepestPath}[/i]. " +
                                     "Close and reopen the image set: Timelapse will then put them back.";
                }
                else
                {
                    EndJournal();
                }
                RebuildTreeAndNodes();
                quietMoveRefusal = failureReason;
                return false;
            }

            EndJournal();

            // The folder no longer has files of its own, while the deepest new folder does
            foreach (PathItem pathItem in MyPathList.Items)
            {
                if (string.Equals(pathItem.Path ?? string.Empty, folderPath, StringComparison.OrdinalIgnoreCase))
                {
                    pathItem.ContainsImages = false;
                }
                else if (string.Equals(pathItem.Path, deepestPath, StringComparison.OrdinalIgnoreCase))
                {
                    pathItem.ContainsImages = true;
                }
            }
            RebuildTreeAndNodes();
            AddUndoStep($"move {movedFiles.Count} files into the new folder {Path.GetFileName(deepestPath)}", null, pathListBefore, () =>
            {
                (bool done, string flashPath) = UndoMoveFilesIntoNewFolder(folderPath, deepestPath, movedFiles);
                if (done)
                {
                    RemoveEmptyCreatedFolders(createdFolderPaths);
                }
                return (done, flashPath);
            });
            return true;
        }

        private string JoinPath(string folderPath, string name)
        {
            return string.IsNullOrEmpty(folderPath) ? name : folderPath + charSeparator + name;
        }
        #endregion

        #region Undo (while the folder editor is open)
        // Each change made in the folder editor that can be undone adds a step, and Undo reverses the latest one (one at a time).
        // The history lasts only while the editor is open. Every change can be undone; the history is cleared only if a change fails
        // part way and can't put everything back, as the earlier steps may no longer apply after that.
        // Before undoing, each step checks that the folders are as the change left them, and refuses otherwise (e.g., if changed in Windows Explorer).
        // pathListBefore: the folder list before the change, so after undoing it the folders are shown in the same order as before.
        // undo returns whether it was undone, and the folder to flash (or null)
        private sealed class UndoStep(string description, string note, PathList pathListBefore, Func<(bool Done, string FlashPath)> undo)
        {
            public string Description { get; } = description;
            public string Note { get; } = note;
            public PathList PathListBefore { get; } = pathListBefore;
            public Func<(bool Done, string FlashPath)> Undo { get; } = undo;
        }

        private readonly Stack<UndoStep> undoSteps = new();

        // Raised when steps are added, undone or cleared, so the editor can update its Undo button
        public event EventHandler UndoStateChanged;
        public bool CanUndo => undoSteps.Count > 0;
        public string UndoDescription => undoSteps.Count > 0 ? undoSteps.Peek().Description : null;

        private void AddUndoStep(string description, string note, PathList pathListBefore, Func<(bool Done, string FlashPath)> undo)
        {
            undoSteps.Push(new(description, note, pathListBefore, undo));
            UndoStateChanged?.Invoke(this, EventArgs.Empty);
        }

        // Whether every change made in the editor was undone (or none was made), so the data, folders and files are as they were when it opened.
        // Not if steps were cleared, which happens only when a change failed part way and couldn't put everything back.
        public bool AreAllChangesUndone => undoSteps.Count == 0 && false == wereUndoStepsCleared;
        private bool wereUndoStepsCleared;

        private void ClearUndoSteps()
        {
            wereUndoStepsCleared = true;
            if (undoSteps.Count > 0)
            {
                undoSteps.Clear();
                UndoStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        // Undo the latest change, after confirming it. If it can't be undone, the step stays, so it can be tried again
        // (e.g., after putting a folder back in Windows Explorer)
        public void UndoLastChange()
        {
            if (undoSteps.Count == 0)
            {
                return;
            }
            UndoStep step = undoSteps.Peek();
            if (false == Dialogs.FolderEditorUndoDialog(ParentDialogWindow, step.Description, step.Note))
            {
                return;
            }
            (bool done, string flashPath) = step.Undo();
            if (done)
            {
                undoSteps.Pop();
                RestorePathListOrder(step.PathListBefore);
                RebuildTreeAndNodes();
                if (flashPath != null)
                {
                    Flash(TreeViewFindMatchingPath(flashPath));
                }
                UndoStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        // Put the folder list back in the order it had before a change, so the undone folders appear where they were.
        // Folders not in that list (if any) keep their order, after the others
        private void RestorePathListOrder(PathList pathListBefore)
        {
            if (pathListBefore == null)
            {
                return;
            }
            Dictionary<string, int> positionBefore = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < pathListBefore.Items.Count; i++)
            {
                positionBefore.TryAdd(pathListBefore.Items[i].Path ?? string.Empty, i);
            }
            // OrderBy is stable, so folders not in the earlier list keep their order among themselves
            MyPathList.Items = [.. MyPathList.Items.OrderBy(item => positionBefore.GetValueOrDefault(item.Path ?? string.Empty, int.MaxValue))];
        }

        private void DisplayUndoRefused(string details)
        {
            DisplayFeedback("Nothing was undone",
                $"{details} so it can't be undone safely.[br 6]" +
                "If you put things back as they were (e.g., in Windows Explorer), you can try Undo again. " +
                "Otherwise, close and reopen the folder editor to see the folders as they are now.");
        }

        // Replace the start of each path in the path list that is the folder or under it
        private void ReplacePathPrefixInPathList(string oldPath, string newPath)
        {
            MyPathList.Items = [.. MyPathList.Items.Select(item => FileDatabase.IsSameOrUnderFolder(item.Path, oldPath)
                ? new PathItem(newPath + item.Path[oldPath.Length..], item.ContainsImages)
                : item)];
        }

        // Undo renaming originalPath to currentPath: rename it back, on disk (if it exists) and in the database, which moves its folder data back too
        private (bool Done, string FlashPath) UndoRenameFolder(string originalPath, string currentPath, bool existedOnDisk)
        {
            string currentFullPath = Path.Combine(RootPathToImages, currentPath);
            string originalFullPath = Path.Combine(RootPathToImages, originalPath);
            bool isCapitalizationOnly = string.Equals(originalPath, currentPath, StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(currentFullPath) != existedOnDisk
                || (false == isCapitalizationOnly && (Directory.Exists(originalFullPath) || File.Exists(originalFullPath)
                                                     || MyPathList.Items.Any(item => FileDatabase.IsSameOrUnderFolder(item.Path, originalPath)))))
            {
                DisplayUndoRefused($"[i]{currentPath}[/i] or [i]{originalPath}[/i] changed since the rename,");
                return (false, null);
            }
            MoveFolderResultEnum? result = DoRenameFolder(currentPath, originalPath);
            if (result != MoveFolderResultEnum.Success)
            {
                if (result != null)
                {
                    Dialogs.RenameRelativePathError(ParentDialogWindow, result.Value, currentPath, originalPath);
                }
                RebuildTreeAndNodes();
                return (false, null);
            }
            ReplacePathPrefixInPathList(currentPath, originalPath);
            return (true, originalPath);
        }

        // Undo moving originalPath to currentPath: move it back on disk (if it exists), then in one database transaction move its files' paths back
        // and put back the folder data in or under both paths as it was before the move (savedFolderData), so data the move deleted or replaced returns
        private (bool Done, string FlashPath) UndoMoveFolder(string originalPath, string currentPath, bool existedOnDisk, List<FileDatabase.FolderDataRowCopy> savedFolderData,
            List<(int Level, string Path)> movedToParents)
        {
            string currentFullPath = Path.Combine(RootPathToImages, currentPath);
            string originalFullPath = Path.Combine(RootPathToImages, originalPath);
            if (Directory.Exists(currentFullPath) != existedOnDisk
                || Directory.Exists(originalFullPath) || File.Exists(originalFullPath)
                || (existedOnDisk && false == Directory.Exists(Path.Combine(RootPathToImages, GetParent(originalPath))))
                || MyPathList.Items.Any(item => FileDatabase.IsSameOrUnderFolder(item.Path, originalPath)))
            {
                DisplayUndoRefused($"[i]{currentPath}[/i], or where it came from ([i]{originalPath}[/i]), changed since the move,");
                return (false, null);
            }
            if (existedOnDisk)
            {
                if (false == TryBeginJournal(FolderMoveJournal($"undo moving {originalPath}", currentPath, originalPath, false), false))
                {
                    return (false, null);
                }
                GlobalReferences.MainWindow.ReleaseFilesForRenaming(FileIDsInFolder(currentPath));
                WereEditsMade = true;
                MoveFolderResultEnum moveResult = FilesFolders.TryMoveFolderIfExists(currentFullPath, originalFullPath);
                if (moveResult != MoveFolderResultEnum.Success)
                {
                    EndJournal();
                    Dialogs.RenameRelativePathError(ParentDialogWindow, moveResult, currentPath, originalPath, true);
                    return (false, null);
                }
            }
            if (false == FileDatabase.UndoMoveFolderPath(currentPath, originalPath, savedFolderData, movedToParents))
            {
                if (existedOnDisk && FilesFolders.TryMoveFolderIfExists(originalFullPath, currentFullPath) != MoveFolderResultEnum.Success)
                {
                    // The folder and Timelapse's data now disagree, so no undo step applies any more. The journal stays, so the folder
                    // is put back where Timelapse's data has it when the image set is next opened
                    ClearUndoSteps();
                    Dialogs.DisplayError(ParentDialogWindow, "The folder was moved back, but Timelapse's data wasn't updated",
                        $"Timelapse couldn't update its data file to undo the move, and then couldn't put the folder where it was. It is now at [i]{originalPath}[/i], " +
                        $"but Timelapse still expects it at [i]{currentPath}[/i], so it will show as missing.[br 6]" +
                        "Close and reopen the image set: Timelapse will then put the folder where its data has it.");
                    return (false, null);
                }
                if (existedOnDisk)
                {
                    EndJournal();
                }
                Dialogs.RenameRelativePathError(ParentDialogWindow, MoveFolderResultEnum.FailAsDatabaseCouldNotBeUpdated, currentPath, originalPath, true);
                return (false, null);
            }
            if (existedOnDisk)
            {
                EndJournal();
            }
            WereEditsMade = true;
            UpdatePathListAfterMove(currentPath, originalPath, GetParent(originalPath));
            return (true, originalPath);
        }

        // Undo moving a folder's image/video files into a new sub-folder: move them back on disk, then in the database,
        // then remove the new folder if that leaves it empty. If anything fails, the files already moved back go into the new folder again.
        private (bool Done, string FlashPath) UndoMoveFilesIntoNewFolder(string originalFolderPath, string createdFolderPath, List<(string From, string To)> movedFiles)
        {
            string createdFullPath = Path.Combine(RootPathToImages, createdFolderPath);
            string originalName = string.IsNullOrEmpty(originalFolderPath) ? "the root folder" : $"[i]{originalFolderPath}[/i]";
            if (false == Directory.Exists(createdFullPath)
                || movedFiles.Any(file => false == File.Exists(file.To) || File.Exists(file.From) || Directory.Exists(file.From)))
            {
                DisplayUndoRefused($"The files in [i]{createdFolderPath}[/i] or in {originalName} changed since they were moved,");
                return (false, null);
            }

            // The created folder's path inside the original folder (e.g., Station\Deployment when Repair made two)
            string createdSubfolderPath = createdFolderPath[(string.IsNullOrEmpty(originalFolderPath) ? 0 : originalFolderPath.Length + 1)..];
            if (false == TryBeginJournal(FilesMoveJournal($"undo moving the files of {(string.IsNullOrEmpty(originalFolderPath) ? "the root folder" : originalFolderPath)}",
                    createdFolderPath, originalFolderPath, [.. movedFiles.Select(file => (file.To, file.From))], []), false))
            {
                return (false, null);
            }
            GlobalReferences.MainWindow.ReleaseFilesForRenaming(FileIDsDirectlyInFolder(createdFolderPath));
            WereEditsMade = true;
            List<(string From, string To)> movedBack = [];
            string failureReason = null;
            foreach ((string from, string to) in movedFiles)
            {
                try
                {
                    FilesFolders.RetryIfBriefIOFailure(() => File.Move(to, from));
                    movedBack.Add((from, to));
                }
                catch (Exception e)
                {
                    failureReason = $"Windows could not move the file [i]{Path.GetFileName(to)}[/i] back. The Windows error message was: {e.Message}";
                    break;
                }
            }
            if (failureReason == null && false == FileDatabase.MoveFilesInSubfolderBackToFolder(originalFolderPath, createdSubfolderPath))
            {
                failureReason = "Timelapse could not update its data file to the files' old folder.";
            }
            if (failureReason != null)
            {
                List<string> notReturned = [];
                for (int i = movedBack.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        (string from, string to) = movedBack[i];
                        FilesFolders.RetryIfBriefIOFailure(() => File.Move(from, to));
                    }
                    catch
                    {
                        notReturned.Add(Path.GetFileName(movedBack[i].From));
                    }
                }
                string outcome = notReturned.Count == 0
                    ? "Nothing was changed: the files are still in the new folder."
                    : $"{notReturned.Count} file(s) are back in {originalName} on disk, but Timelapse expects them in [i]{createdFolderPath}[/i]: " +
                      string.Join(", ", notReturned.Take(10)) + (notReturned.Count > 10 ? ", ..." : string.Empty) +
                      $". Close and reopen the image set: Timelapse will then put them where its data has them.";
                if (notReturned.Count > 0)
                {
                    // The journal stays, so they're put back when the image set is next opened
                    ClearUndoSteps();
                }
                else
                {
                    EndJournal();
                }
                DisplayFeedback("Nothing was undone", $"{failureReason}[br 6]{outcome}");
                return (false, null);
            }

            EndJournal();

            // Remove the new folder, if that leaves it empty
            bool createdFolderRemoved = false;
            try
            {
                if (false == Directory.EnumerateFileSystemEntries(createdFullPath).Any())
                {
                    Directory.Delete(createdFullPath);
                    createdFolderRemoved = true;
                }
            }
            catch
            {
                // The new folder stays, and is shown as such
            }
            foreach (PathItem pathItem in MyPathList.Items)
            {
                if (string.Equals(pathItem.Path ?? string.Empty, originalFolderPath, StringComparison.OrdinalIgnoreCase))
                {
                    pathItem.ContainsImages = true;
                }
                else if (string.Equals(pathItem.Path, createdFolderPath, StringComparison.OrdinalIgnoreCase))
                {
                    pathItem.ContainsImages = false;
                }
            }
            if (createdFolderRemoved)
            {
                MyPathList.Items.RemoveAll(item => string.Equals(item.Path, createdFolderPath, StringComparison.OrdinalIgnoreCase));
            }
            return (true, originalFolderPath);
        }

        // Undo renaming files in a folder: rename them back with the same renamer, which checks the names and puts everything back if any rename fails
        private (bool Done, string FlashPath) UndoRenameFiles(string folderPath, List<(long Id, string OldName, string NewName)> renamedFiles)
        {
            if (false == Directory.Exists(Path.Combine(RootPathToImages, folderPath)))
            {
                DisplayUndoRefused($"[i]{folderPath}[/i] is no longer there,");
                return (false, null);
            }
            List<FileRenamer.PlannedRename> plan = [.. renamedFiles.Select(file => new FileRenamer.PlannedRename { Id = file.Id, OldName = file.NewName, NewName = file.OldName })];
            GlobalReferences.MainWindow.ReleaseFilesForRenaming(renamedFiles.Select(file => file.Id));
            WereEditsMade = true;
            FileRenamer.RenameResult result = FileRenamer.Rename(FileDatabase, folderPath, plan);
            if (false == result.Success)
            {
                DisplayFeedback("Nothing was undone", result.Message);
                return (false, null);
            }
            return (true, folderPath);
        }

        // Undo finding a missing folder: in Timelapse's data only (as finding it changed nothing on disk), give its files their old paths back
        // and put back the folder data as it was, then show the folders as they were before
        private (bool Done, string FlashPath) UndoFindMissingFolder(string folderPath, List<(long Id, string RelativePath)> oldFilePaths,
            List<FileDatabase.FolderDataRowCopy> savedFolderData, PathList pathListBefore)
        {
            WereEditsMade = true;
            if (false == FileDatabase.UndoFindMissingFolders(oldFilePaths, savedFolderData))
            {
                DisplayFeedback("Nothing was undone", "Timelapse couldn't update its data file, so nothing was changed.");
                return (false, null);
            }
            MyPathList = pathListBefore.DeepClone();
            return (true, folderPath);
        }

        // Undo creating a new folder: remove it, if it is still empty
        private (bool Done, string FlashPath) UndoCreateFolder(string folderPath)
        {
            string fullPath = Path.Combine(RootPathToImages, folderPath);
            if (false == Directory.Exists(fullPath) || Directory.EnumerateFileSystemEntries(fullPath).Any() || FileDatabase.CountFilesInOrUnderFolder(folderPath) > 0)
            {
                DisplayUndoRefused($"[i]{folderPath}[/i] is no longer an empty folder,");
                return (false, null);
            }
            try
            {
                Directory.Delete(fullPath);
            }
            catch (Exception e)
            {
                DisplayFeedback("Nothing was undone", $"Windows could not remove the folder [i]{folderPath}[/i]: {e.Message}");
                return (false, null);
            }
            MyPathList.Items.RemoveAll(item => item.Path.Equals(folderPath, StringComparison.OrdinalIgnoreCase));
            return (true, null);
        }

        // Undo deleting an empty folder: create it again, and put back its folder data if that was deleted too (deletedFolderData, otherwise null)
        private (bool Done, string FlashPath) UndoDeleteFolder(string folderPath, List<FileDatabase.FolderDataRowCopy> deletedFolderData)
        {
            string fullPath = Path.Combine(RootPathToImages, folderPath);
            if (Directory.Exists(fullPath) || File.Exists(fullPath) || false == Directory.Exists(Path.Combine(RootPathToImages, GetParent(folderPath))))
            {
                DisplayUndoRefused($"[i]{folderPath}[/i] or the folder it was in changed since it was deleted,");
                return (false, null);
            }
            try
            {
                Directory.CreateDirectory(fullPath);
            }
            catch (Exception e)
            {
                DisplayFeedback("Nothing was undone", $"Windows could not create the folder [i]{folderPath}[/i] again: {e.Message}");
                return (false, null);
            }
            if (deletedFolderData is { Count: > 0 } && false == FileDatabase.RestoreFolderDataRows(deletedFolderData))
            {
                try
                {
                    Directory.Delete(Path.Combine(RootPathToImages, folderPath));
                }
                catch
                {
                    // It stays, empty, as it was before the undo was tried
                }
                DisplayFeedback("Nothing was undone", "Timelapse couldn't update its data file to put the folder data back.");
                return (false, null);
            }
            if (false == MyPathList.Items.Any(item => item.Path.Equals(folderPath, StringComparison.OrdinalIgnoreCase)))
            {
                MyPathList.Items.Add(new(folderPath, false));
            }
            return (true, folderPath);
        }
        #endregion

        #region Treeview and TreeViewItem helpers
        // A TreeViewItem's header is a stackpanel comprising an icon and a textbox
        // A folder with folder data gets the same icon with a red bar on its left (the _Data versions)
        private static StackPanel CreateTreeViewItemHeaderAsStackPanel(string text, bool containsPhotos, bool folderExists, bool hasFolderData = false)
        {
            StackPanel sp = new()
            {
                Name = "StackPanel",
                Orientation = Orientation.Horizontal
            };
            string iconName = (containsPhotos ? "FolderPhotos" : "FolderEmpty")
                              + (folderExists ? string.Empty : "_Missing")
                              + (hasFolderData ? "_Data" : string.Empty);
            BitmapImage bi = new(new($"/Icons/{iconName}.png", UriKind.Relative));

            Image image = new()
            {
                Source = bi
            };
            if (hasFolderData)
            {
                image.ToolTip = "This folder has folder data";
            }

            TextBlock tb = new()
            {
                Name = "TextBlock",
                Text = text,
                Foreground = containsPhotos
                    ? Brushes.Black
                    : Colours.VeryDarkGray
            };
            sp.Children.Add(image);
            sp.Children.Add(tb);
            return sp;
        }

        // With folder levels, show the folder's level after its name, as Edit | Analyze folder structure does: its level name in gray,
        // or in red if the folder doesn't fit the levels (deeper than the lowest level, or files outside the lowest level).
        // It's added after the folder name's TextBlock, so GetTextBlockFromTreeViewItem (used to rename and flash) still finds the name.
        // The level labels, with the width used before each one (the folder name and its indentation), so they can be lined up in a column
        private readonly List<(TextBlock Label, double UsedWidth)> levelLabels = [];
        private const double TreeViewIndentPerLevel = 19; // as in MetadataFolderComplianceControl
        private const double LevelLabelGap = 40;

        // The folders that don't fit the folder levels (shown in red), found while building the tree
        private readonly List<string> foldersNotFitting = [];

        // A folder doesn't fit the levels if it has files but isn't at the lowest level, or if it is below the lowest level and has files in or under it.
        // As in Edit | Analyze folder structure, only folders with files count, so an empty folder below the lowest level fits (its label is gray).
        // labels, notFitting: where to add the label and (if it doesn't fit) the folder; the editor's own lists if null (the repair preview has its own)
        private void AddLevelLabel(StackPanel sp, Node node, bool containsImages, List<(TextBlock Label, double UsedWidth)> labels = null, List<string> notFitting = null)
        {
            labels ??= levelLabels;
            notFitting ??= foldersNotFitting;
            int lowestLevel = FileDatabase.MetadataInfo?.RowCount ?? 0;
            if (lowestLevel <= 0)
            {
                return;
            }
            string path = node.Path ?? string.Empty;
            int level = LevelOf(path);
            string lowestName = LevelName(lowestLevel);
            string label;
            bool fits = true;
            // With only one level (the root folder), sub-folders with files aren't flagged: every file is still under the root folder,
            // so it shows the only folder data there is, and the only fix would be to put all the files in the root folder
            bool oneLevel = lowestLevel == 1;
            if (level > lowestLevel)
            {
                label = $"below the {lowestName} level";
                fits = oneLevel || false == (containsImages || GetNodeAndDescendants(node).Skip(1).Any(descendant => descendant.ContainsImages));
            }
            else
            {
                label = LevelName(level);
            }
            if (containsImages && level != lowestLevel && false == oneLevel)
            {
                label += $" - files belong only in {lowestName} folders";
                fits = false;
            }
            if (false == fits)
            {
                notFitting.Add(path);
            }
            TextBlock levelLabel = new()
            {
                Text = label,
                FontStyle = FontStyles.Italic,
                Foreground = fits ? Colours.VeryDarkGray : Brushes.Crimson,
                ToolTip = fits ? null : "This folder doesn't fit your folder levels"
            };
            sp.Children.Add(levelLabel);

            // Its margin is set once all the rows are made (see RebuildTreeAndNodes)
            TextBlock nameTextBlock = sp.Children.OfType<TextBlock>().First();
            int depth = string.IsNullOrEmpty(path) ? 0 : path.Split(charSeparator).Length;
            labels.Add((levelLabel, depth * TreeViewIndentPerLevel + nameTextBlock.MeasureStringWidth(nameTextBlock.Text)));
        }

        // Whether the Preview and repair... button is shown, and an event when that changes, so the editor's message can mention it only then
        public bool CanRepair { get; private set; }
        public event EventHandler CanRepairChanged;

        private void SetCanRepair(bool canRepair)
        {
            if (CanRepair != canRepair)
            {
                CanRepair = canRepair;
                CanRepairChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        // With folder levels, say above the tree whether all folders fit them, and offer to show those that don't, and to preview and repair them
        private void UpdateLevelsStatus()
        {
            if ((FileDatabase?.MetadataInfo?.RowCount ?? 0) <= 0)
            {
                LevelsStatusPanel.Visibility = Visibility.Collapsed;
                SetCanRepair(false);
                return;
            }
            LevelsStatus.Inlines.Clear();
            if (foldersNotFitting.Count == 0)
            {
                LevelsStatus.Inlines.Add(new Run("\u2713 All folders fit your folder levels.") { Foreground = Brushes.DarkGreen });
                ShowFoldersNotFittingButton.Visibility = Visibility.Collapsed;
                RepairPreviewButton.Visibility = Visibility.Collapsed;
                SetCanRepair(false);
            }
            else
            {
                LevelsStatus.Inlines.Add(new Run("\u26A0 ") { Foreground = Brushes.Goldenrod });
                LevelsStatus.Inlines.Add(new Run(foldersNotFitting.Count == 1
                    ? "1 folder doesn't fit your folder levels (shown in red)."
                    : $"{foldersNotFitting.Count} folders don't fit your folder levels (shown in red).") { Foreground = Brushes.Crimson });
                ShowFoldersNotFittingButton.Visibility = Visibility.Visible;
                RepairPreviewButton.Visibility = Visibility.Visible;
                SetCanRepair(true);
            }
            LevelsStatusPanel.Visibility = Visibility.Visible;
        }

        // Collapse the tree, then expand it just enough to show the folders that don't fit the levels, and bring the first into view
        private void ShowFoldersNotFittingButton_Click(object sender, RoutedEventArgs e)
        {
            ExpandTreeView(false);
            TreeViewItem first = null;
            foreach (string path in foldersNotFitting)
            {
                TreeViewItem tvi = TreeViewFindMatchingPath(path);
                if (tvi == null)
                {
                    continue;
                }
                first ??= tvi;
                for (TreeViewItem parent = tvi.Parent as TreeViewItem; parent != null; parent = parent.Parent as TreeViewItem)
                {
                    parent.IsExpanded = true;
                }
            }
            first?.BringIntoView();
        }

        private static TextBlock GetTextBlockFromTreeViewItem(TreeViewItem tvi)
        {
            // If the folder doesn't exists, flash the node and don't start the editing operation
            StackPanel sp = (StackPanel)tvi.Header;
            foreach (UIElement child in sp.Children)
            {
                if (child is TextBlock headerTextBlock)
                {
                    return headerTextBlock;
                }
            }
            return null;
        }

        // Walk up the element tree to the nearest tree view item.
        private static TreeViewItem GetNearestContainer(UIElement element)
        {
            TreeViewItem container = element as TreeViewItem;
            while (container == null && element != null)
            {
                element = VisualTreeHelper.GetParent(element) as UIElement;
                container = element as TreeViewItem;
            }
            return container;
        }

        // Automatically scroll the treeview if needed during a drag operation
        private void TreeViewAutoScrollDuringDrag(double verticalPos)
        {
            ScrollViewer sv = VisualChildren.GetVisualChild<ScrollViewer>(TreeView);
            if (sv == null)
            {
                return;
            }

            double tolerance = 10;
            double offset = 7;

            if (verticalPos < tolerance) // Top of visible list?
            {
                sv.ScrollToVerticalOffset(sv.VerticalOffset - offset); //Scroll up.
            }
            else if (verticalPos > TreeView.ActualHeight - tolerance) //Bottom of visible list?
            {
                sv.ScrollToVerticalOffset(sv.VerticalOffset + offset); //Scroll down.    
            }
        }


        // Return the TreeViewItem that contains the provided path
        // The initial form is used to get the Root TreeViewItem from the TreeView
        private TreeViewItem TreeViewFindMatchingPath(string path)
        {
            if (TreeView.Items.Count != 1)
            {
                // there should be a single item representing the root sourceTvi
                return null;
            }
            TreeViewItem rootTreeViewItem = (TreeViewItem)TreeView.Items[0];
            return TreeViewFindMatchingPath(rootTreeViewItem, path);
        }

        // Recurse through the TreeViewItem hierarchy to find the first match.
        private static TreeViewItem TreeViewFindMatchingPath(TreeViewItem tvi, string path)
        {
            Node node = (Node)tvi.Tag;
            if (node.Path == path)
            {
                return tvi;
            }
            foreach (TreeViewItem childTvi in tvi.Items)
            {
                TreeViewItem returnedTvi = TreeViewFindMatchingPath(childTvi, path);
                if (returnedTvi != null)
                {
                    return returnedTvi;
                }
            }
            return null;
        }
        #endregion

        #region Path manipulations

        private string GetParent(string path)
        {
            string parentPath = string.Empty;
            int index = path.LastIndexOf(charSeparator);
            if (index >= 0)
            {
                parentPath = path[..index];
                if (false == string.IsNullOrEmpty(parentPath))
                {
                    return parentPath;
                }
            }
            return parentPath;
        }
        #endregion

        #region Flash animations
        private static void Flash(TextBox tb)
        {
            if (tb == null)
            {
                return;
            }

            ColorAnimation animation = GetFlashAnimation();
            tb.Background = new SolidColorBrush(Colors.White);
            tb.Background.BeginAnimation(SolidColorBrush.ColorProperty, animation);
        }

        private static void Flash(TreeViewItem tvi)
        {
            if (tvi == null)
            {
                return;
            }

            TextBlock headerTextBlock = GetTextBlockFromTreeViewItem(tvi);
            if (headerTextBlock != null)
            {
                ColorAnimation animation = GetFlashAnimation();
                headerTextBlock.Background = new SolidColorBrush(Colors.White);
                headerTextBlock.Background.BeginAnimation(SolidColorBrush.ColorProperty, animation);
            }
        }

        private static ColorAnimation GetFlashAnimation()
        {
            return new()
            {
                To = Colors.Red,
                Duration = new(TimeSpan.FromSeconds(0.1)),
                AutoReverse = true,
                RepeatBehavior = new(1)
            };
        }

        #endregion

        #region Scrolling helpers, used during Rename operations
        // Activate or deactivate the ScrollViewer's ScrollChanged callback.
        private void ScrollViewerActivateScrollChangedEvent(bool activateScrollChangedEvent)
        {
            ScrollViewer sv = VisualChildren.GetVisualChild<ScrollViewer>(TreeView);
            if (sv == null)
            {
                return;
            }

            if (activateScrollChangedEvent)
            {
                sv.ScrollChanged += Sv_ScrollChanged;
            }
            else
            {
                sv.ScrollChanged -= Sv_ScrollChanged;
            }
        }

        // If a user is scrolling during the rename operation, move the textbox position to stay over its TreeViewItem
        // However, if the textbox scrolls outside the canvas, then consider the edit complete
        // Note that the ybottom is not quite right, but its close enough to more or less acheive the desired effect.
        private void Sv_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (TextBoxEditNode.Visibility == Visibility.Visible && (sender is ScrollViewer sv))
            {
                double y = Canvas.GetTop(TextBoxEditNode);
                double ybottom = y + TextBoxEditNode.ActualHeight - 25;
                if (y < 0 || ybottom >= sv.ViewportHeight)
                {
                    // Treeviewitem has scrolled out of view, so accept and end the edit.
                    RenameEditCompleted();
                }
                else
                {
                    // Treeviewitem is still in view, so reposition the textbox
                    TextBoxPositionOverTreeViewItem((TreeViewItem)TextBoxEditNode.Tag);
                }
            }
        }
        #endregion

        #region Feedback Dialog
        private void DisplayFeedback(string title, string reason)
        {
            Dialogs.DisplayError(ParentDialogWindow, title, reason);
        }

        #endregion

        #region Class: Node

        // The Node structure represents a hierarchical tree.
        // Each node contains
        // - Name (except for the root node which is empty,
        // - Name: the path so far to it.
        private class Node
        {
            // The dictionary represents a node in a hierarchical tree, where:
            // Name is the name of the node
            // Children are the child nodes, if any, contained by the node
            // For example, the hierarchical structure
            //  @"a\b"'
            //  @"a\c",
            //  @"d"
            // would be represented as:
            // Name = "", Path = "", Children = 
            //      Name="a", Path="a", Children =
            //          Name="b", Path="a\b", Children = <empty>
            //          Name="c", Path="a\c", Chldren=<empty>
            //      Name="d", Path="d", Children =<empty>
            public readonly IDictionary<string, Node> Children = new Dictionary<string, Node>();
            public string Name { get; private init; } = string.Empty;
            public string Path { get; private init; } = string.Empty;
            public bool ContainsImages { get; set; }
            public bool FolderExists { get; set; }

            private readonly char[] charSeparators = ['\\'];

            public void AddPath(PathItem pathItem)
            {
                string path = pathItem.Path;
                bool containsPhotos = pathItem.ContainsImages;
                // Split the path into its constituent names e.g., a\b would be a, b
                string[] names = pathItem.Path.Split(charSeparators, StringSplitOptions.RemoveEmptyEntries);

                // For each constutuent part
                Node currentNode = this;
                string pathSoFar = string.Empty; // represents the path to that constient part 
                foreach (string name in names)
                {
                    pathSoFar = System.IO.Path.Combine(pathSoFar, name);

                    // Check if the constituent name already exists as a child, which happens if it was already created from a previous path.
                    if (!currentNode.Children.TryGetValue(name, out Node childNode))
                    {
                        // There is no child with that part, so create a new childNode representing it
                        childNode = new()
                        {
                            Name = name,
                            Path = pathSoFar,
                            ContainsImages = containsPhotos && pathSoFar == path
                        };
                        currentNode.Children[name] = childNode;
                    }

                    // The name already exists, so lets go to that node
                    currentNode = childNode;

                    // If the path is the same, update the currentPhotos attribute to match the original PathItem
                    if (pathItem.Path.Equals(pathSoFar, StringComparison.OrdinalIgnoreCase))
                    {
                        currentNode.ContainsImages = containsPhotos;
                    }
                }
            }
        }

        #endregion

        #region Class: PathList and PathItem
        private class PathItem(string path, bool containsImages)
        {
            public string Path { get; } = path;
            public bool ContainsImages { get; set; } = containsImages;
        }

        private class PathList
        {
            public List<PathItem> Items { get; set; } = [];

            public void OrderInPlace()
            {
                Items = [.. Items.OrderBy(s => s.Path)];
            }

            public PathList DeepClone()
            {
                PathList clonedPathList = new();
                foreach (PathItem item in Items)
                {
                    clonedPathList.Items.Add(new(item.Path, item.ContainsImages));
                }

                return clonedPathList;
            }
        }
        #endregion

    }
}
