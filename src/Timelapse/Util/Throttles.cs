using System;
using Timelapse.Constant;

namespace Timelapse.Util
{
    /// <summary>
    /// Throttles slow down image display while dragging the file navigation slider, so that it shows images at a steady rate.
    /// (Held arrow keys keep pace with how fast images can be shown instead: see TimelapseWindow's keyboard shortcuts.)
    /// This used to be adjustable in Preferences, but read-ahead and the image cache made that unnecessary, so it's now fixed.
    /// </summary>
    public class Throttles
    {
        #region Public Properties
        // The rate at which images are shown while dragging the slider
        public double DesiredImageRendersPerSecond { get; } = ThrottleValues.DesiredMaximumImageRendersPerSecondDefault;
        public TimeSpan DesiredIntervalBetweenRenders { get; } = TimeSpan.FromSeconds(1.0 / ThrottleValues.DesiredMaximumImageRendersPerSecondDefault);
        #endregion
    }
}
