using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Navigation;
using Timelapse.Constant;
using Timelapse.Util;

namespace Timelapse.Dialog
{
    /// <summary>
    /// NewVersionNotification.xaml
    /// Displays a dialog box with pretty-printed version change information retrieved from the web.
    /// </summary>
    public partial class NewVersionNotification
    {
        #region Constructor, Loaded
        public NewVersionNotification(Window owner, string applicationName, Version currentVersionNumber, Version latestVersionNumber)
        {

            InitializeComponent();
            FormattedDialogHelper.SetupStaticReferenceResolver(Message);
            Owner = owner;

            // A patch is a release that only bumps Revision - Major.Minor.Build (the "real"
            // release) is unchanged - so it warrants gentler wording than a full new version.
            bool isPatchOnly = currentVersionNumber.Major == latestVersionNumber.Major
                               && currentVersionNumber.Minor == latestVersionNumber.Minor
                               && currentVersionNumber.Build == latestVersionNumber.Build;

            // Construct the template message
            Title = isPatchOnly
                ? $"An update to your current version of {applicationName} is available."
                : $"A new version of {applicationName} is available.";

            Message.DialogTitle = Title;
            Message.What = $"A new {applicationName} version is available: [b]{latestVersionNumber}[/b]";
            Message.What += "[br]";
            Message.What += $"You are running an older version:       [b]{currentVersionNumber}[/b] ";

            Message.Reason = "We always recommend updating. Updates include bug fixes, enhancements, new features, and more.";
            if (isPatchOnly)
            {
                Message.Reason = "This is a modest change (a patch) to the current release, usually to address a bug or issue.[br]" + Message.Reason;
                // A patch shows no version notes below (see the pane below), so say where to find what changed.
                // The window sizes its height to its content for a patch, so this line doesn't push the buttons out of view.
                Message.Hint = "See the Timelapse [link:https://timelapse.ucalgary.ca/versions/|Version history] page to see what has changed.";
            }
            Message.Solution = "Select [e]Download New Version[/e] to download it at the [link:{x:Static constant:ExternalLinks.TimelapseDownloadPage}|Timelapse download page].";

            // Create a flow document and load it with the contents of the file. Skipped for a
            // patch - the change notes file is keyed to full releases, not patch revisions, so
            // there's nothing meaningful to show here. Collapse the whole pane (separator lines
            // included), not just the FlowDocumentScrollViewer, and let the window shrink to fit
            // rather than leaving a blank gap where a fixed Height would otherwise still reserve
            // that pane's space.
            if (isPatchOnly)
            {
                ChangeDescriptionPane.Visibility = Visibility.Collapsed;
                SizeToContent = SizeToContent.Height;
                MinHeight = 0;
            }
            else
            {
                try
                {
                    // Create a flow document
                    FlowDocument content = new()
                    {
                        FontFamily = new("Segui UI"),
                        FontSize = 12
                    };
                    TextRange textRange = new(content.ContentStart, content.ContentEnd);

                    // Try to load the rtf file pointed at by the URI as a string
                    string filename = VersionUpdates.LatestVersionFileNamePrefix + $"{latestVersionNumber}" + VersionUpdates.LatestVersionFileNameSuffix;
                    Uri uri = new(VersionUpdates.LatestVersionBaseAddress, filename);
                    using HttpClient httpClient = new();
                    using HttpResponseMessage response = httpClient.GetAsync(uri).GetAwaiter().GetResult();
                    response.EnsureSuccessStatusCode();
                    using Stream streamfromuri = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                    if (streamfromuri == null)
                    {
                        // ReSharper disable once LocalizableElement
                        throw new ArgumentNullException(nameof(streamfromuri), "Unexpected null");
                    }

                    using StreamReader reader = new(streamfromuri);
                    string s = reader.ReadToEnd();

                    // Convert the string to a stream
                    MemoryStream stream = new();
                    using StreamWriter writer = new(stream);
                    writer.Write(s);
                    writer.Flush();
                    stream.Position = 0;

                    // Load the stream into the Flow Document, converting hyperlinks to active links
                    textRange.Load(stream, DataFormats.Rtf);
                    SubscribeToAllHyperlinks(content);

                    // Add the document to the FlowDocumentScollViewer
                    ChangeDescription.Document = content;
                }
                catch
                {
                    // We couldn't get the version notes. Display a generic message instead
                    FlowDocument content = new()
                    {
                        FontFamily = new("Segui UI"),
                        FontSize = 12
                    };
                    Paragraph p1 = new();
                    p1.Inlines.Add("See version change details at: ");
                    Hyperlink h1 = new();
                    h1.Inlines.Add("Timelapse Version History Page");
                    h1.NavigateUri = ExternalLinks.TimlapseVersionChangesLink;
                    h1.RequestNavigate += Link_RequestNavigate;
                    p1.Inlines.Add(h1);
                    content.Blocks.Add(p1);
                    ChangeDescription.Document = content;
                }
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            this.Message.BuildContentFromProperties();
            Dialogs.TryPositionAndFitDialogIntoWindow(this);
        }
        #endregion

        #region Activate Hyperlinks in the flow document
        private void SubscribeToAllHyperlinks(FlowDocument flowDocument)
        {
            var hyperlinks = GetVisuals(flowDocument).OfType<Hyperlink>();
            foreach (var link in hyperlinks)
            {
                link.RequestNavigate += Link_RequestNavigate;
            }
        }

        private static IEnumerable<DependencyObject> GetVisuals(DependencyObject root)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var descendants in GetVisuals(child))
                {
                    yield return descendants;
                }
            }
        }

        private void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            ProcessExecution.TryProcessStart(e.Uri);
            e.Handled = true;
        }
        #endregion Activate Hyperlinks in the Rich Text box

        #region Button Callbacks

        private void YesButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }

        private void NoButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
        #endregion
    }
}
