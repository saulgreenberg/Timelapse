using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Timelapse.Util;

namespace Timelapse.Dialog
{
    /// <summary>
    /// Folder editor | Show folder data: a folder's data at its level, as a table of field labels and their values, with an OK button
    /// </summary>
    public partial class FolderDataViewer
    {
        // One row of the table
        public sealed record FieldAndValue(string Field, string Value);

        // title: the dialog's heading; what: a line saying whose data it is (both may use formatting directives); fields: (label, value) in order
        public FolderDataViewer(Window owner, string title, string what, IEnumerable<(string Label, string Value)> fields)
        {
            InitializeComponent();
            Owner = owner;
            Message.DialogTitle = title;
            Message.What = what;
            FolderDataGrid.ItemsSource = fields.Select(field => new FieldAndValue(field.Label, field.Value)).ToList();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            FormattedDialogHelper.SetupStaticReferenceResolver(Message);
            Message.BuildContentFromProperties();
            Dialogs.TryPositionAndFitDialogIntoWindow(this);
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }
    }
}
