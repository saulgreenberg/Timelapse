using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Timelapse.ControlsMetadata;
using Timelapse.Util;

namespace Timelapse.Dialog
{
    /// <summary>
    /// Folder editor | Edit folder data: one folder's data at its level, in the same panel as the main window's folder data tab
    /// (without its folder navigation). The folder's data can be created there, and its fields edited. Changes are saved as they are made.
    /// </summary>
    public partial class FolderDataEditor
    {
        // level: the folder's level; folderDataPath: its path as its folder data is stored (if it has data); title, what: the heading, and a line
        // saying whose data it is (both may use formatting directives)
        public FolderDataEditor(Window owner, int level, string folderDataPath, string title, string what)
        {
            InitializeComponent();
            Owner = owner;
            Message.DialogTitle = title;
            Message.What = what;
            PanelHost.Content = new MetadataDataEntryPanel(level, folderDataPath);
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            FormattedDialogHelper.SetupStaticReferenceResolver(Message);
            Message.BuildContentFromProperties();
            Dialogs.TryPositionAndFitDialogIntoWindow(this);
        }

        // A field saves its value when it loses the focus, so move the focus off it first (e.g., if the dialog is closed with its X button)
        private void Window_Closing(object sender, CancelEventArgs e)
        {
            DoneButton.Focus();
            Keyboard.Focus(DoneButton);
        }

        private void DoneButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }
    }
}
