using System;
using System.Windows.Threading;
using Timelapse.DataTables;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Updating the data entry fields during rapid navigation (the FilePlayer, or a held arrow key).
    // Each field update raises UI Automation (accessibility) events. When an accessibility client is listening (Windows' own text input
    // features and many utilities do) and it's busy, each event can hold up the UI thread for a while, so updating every field for every
    // image made playback pause now and then for most of a second. Users rely on seeing each image's values go by (e.g., to spot a filled
    // field among empty ones), so every image's values are still shown, but during rapid navigation only the fields whose value changes
    // are updated. Once navigation stops, every field is refreshed fully.
    public partial class TimelapseWindow
    {
        #region Private variables
        // After rapid navigation, every field is refreshed fully once no image has been shown for this long (a safety net in case
        // navigation stops some way other than the FilePlayer stopping or the arrow key being released)
        private const int RapidNavigationFieldsCatchUpMilliseconds = 250;

        // Whether fields were updated only partly (only the changed ones) since the last full refresh
        private bool rapidNavigationFieldsArePending;
        private DispatcherTimer rapidNavigationFieldsCatchUpTimer;
        #endregion

        #region Showing the fields
        // Show the fields for the file just moved to: only the changed ones during rapid navigation, otherwise all of them
        private void RapidNavigationFieldsShow(ImageRow file)
        {
            bool isRapidNavigation = FilePlayerTimer.IsEnabled || _keyNavSkipSideEffects;
            if (isRapidNavigation)
            {
                DataEntryFieldsShowValues(file, onlyChangedFields: true);
                rapidNavigationFieldsArePending = true;
                rapidNavigationFieldsCatchUpTimer ??= CreateRapidNavigationFieldsCatchUpTimer();
                rapidNavigationFieldsCatchUpTimer.Stop();
                rapidNavigationFieldsCatchUpTimer.Start();
                return;
            }
            rapidNavigationFieldsCatchUpTimer?.Stop();
            DataEntryFieldsShowValues(file, onlyChangedFields: false);
            rapidNavigationFieldsArePending = false;
        }

        // If fields were updated only partly during rapid navigation, refresh them all for the current file.
        // Called when the FilePlayer stops and when the arrow key is released (and by the catch-up timer).
        private void RapidNavigationFieldsShowPending()
        {
            rapidNavigationFieldsCatchUpTimer?.Stop();
            if (false == rapidNavigationFieldsArePending)
            {
                return;
            }
            rapidNavigationFieldsArePending = false;
            if (DataHandler?.ImageCache?.Current != null && DataHandler.FileDatabase != null)
            {
                DataEntryFieldsShowValues(DataHandler.ImageCache.Current, onlyChangedFields: false);
            }
        }

        private DispatcherTimer CreateRapidNavigationFieldsCatchUpTimer()
        {
            DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(RapidNavigationFieldsCatchUpMilliseconds) };
            timer.Tick += (_, _) => RapidNavigationFieldsShowPending();
            return timer;
        }
        #endregion
    }
}
