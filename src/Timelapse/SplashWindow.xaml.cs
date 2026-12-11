using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Timelapse.Constant;
using Timelapse.Extensions;

namespace Timelapse
{
    // Lightweight window shown immediately at startup while the (heavier) main TimelapseWindow
    // is constructed and loaded. Closed by App.OnStartup once the main window has rendered.
    public partial class SplashWindow
    {
        private readonly DispatcherTimer dotsTimer;
        private int dotCount = 1;

        // The splash being shown, if any. It runs on its own thread (see App.OnStartup)
        private static SplashWindow current;

        // Show the splash on the calling thread, which must be the splash's own thread
        public void ShowAsSplash()
        {
            current = this;
            Show();
        }

        // Close the splash, if it is still shown. Safe to call from any thread, and more than once.
        // Called once the Timelapse window has rendered, and before any other window or message is shown during startup
        // (e.g., an error message), as the splash is topmost and would otherwise hide it.
        public static void CloseIfShown()
        {
            SplashWindow splash = Interlocked.Exchange(ref current, null);
            if (splash == null)
            {
                return;
            }
            try
            {
                splash.Dispatcher.Invoke(() =>
                {
                    splash.Close();
                    splash.Dispatcher.InvokeShutdown();
                });
            }
            catch
            {
                // The splash's thread has already ended, so there is nothing to close
            }
        }

        public SplashWindow()
        {
            InitializeComponent();
            PositionAtTimelapseWindowCenter();

            dotsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            dotsTimer.Tick += (_, _) =>
            {
                dotCount = dotCount % 3 + 1;
                DotsText.Text = new string('.', dotCount);
            };
            dotsTimer.Start();
            Closed += (_, _) => dotsTimer.Stop();
        }

        // Place the splash at the center of where the Timelapse window will be.
        // This mirrors how the Timelapse window restores its last-used position (see AvalonLayout_TryLoad):
        // the saved position fitted into a single screen, or that screen's working area if it was maximized.
        // The splash is then nudged, if needed, so all of it is on that screen (e.g., when a small Timelapse window is near the screen's bottom right).
        // If there is no saved position (e.g., Timelapse's first run), or anything goes wrong, the splash is centered on the primary screen.
        private void PositionAtTimelapseWindowCenter()
        {
            try
            {
                string windowKey = AvalonLayoutTags.LastUsed + AvalonDockValues.WindowRegistryKeySuffix;
                Rect windowRect;
                bool isMaximized;
                using (RegistryKey registryKey = Registry.CurrentUser.OpenSubKey(WindowRegistryKeys.RootKey))
                {
                    if (registryKey?.GetValue(windowKey) == null)
                    {
                        CenterOnPrimaryScreen();
                        return;
                    }
                    windowRect = registryKey.GetRect(windowKey, new(0.0, 0.0, AvalonDockValues.DefaultTimelapseWindowWidth, AvalonDockValues.DefaultTimelapseWindowHeight));
                    isMaximized = registryKey.GetBoolean(AvalonLayoutTags.LastUsed + AvalonDockValues.WindowMaximizeStateRegistryKeySuffix, false);
                }
                windowRect.Height = Math.Abs(windowRect.Height);
                windowRect.Width = Math.Abs(windowRect.Width);

                // The splash isn't shown yet, so this is the system DPI, which is what Timelapse windows use
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                Matrix transformFromDevice = new(1.0 / dpi.DpiScaleX, 0, 0, 1.0 / dpi.DpiScaleY, 0, 0);
                windowRect = TimelapseAvalonExtensions.FitRectIntoASingleScreen(windowRect, transformFromDevice);

                if (isMaximized)
                {
                    // A maximized window fills the working area of the screen it was restored to
                    Matrix transformToDevice = transformFromDevice;
                    transformToDevice.Invert();
                    Point deviceTopLeft = transformToDevice.Transform(windowRect.TopLeft);
                    System.Drawing.Rectangle workingArea = System.Windows.Forms.Screen.FromPoint(new((int)deviceTopLeft.X, (int)deviceTopLeft.Y)).WorkingArea;
                    windowRect = new(transformFromDevice.Transform(new Point(workingArea.Left, workingArea.Top)),
                                     transformFromDevice.Transform(new Point(workingArea.Right, workingArea.Bottom)));
                }

                // The splash's top left, so its center is the window's
                Point topLeft = new(windowRect.Left + (windowRect.Width - Width) / 2, windowRect.Top + (windowRect.Height - Height) / 2);
                if (double.IsNaN(topLeft.X) || double.IsNaN(topLeft.Y))
                {
                    CenterOnPrimaryScreen();
                    return;
                }

                // Keep all of the splash on the screen, as it may be larger than the Timelapse window
                Rect splashRect = TimelapseAvalonExtensions.FitRectIntoASingleScreen(new(topLeft, new Size(Width, Height)), transformFromDevice);
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = splashRect.Left;
                Top = splashRect.Top;
            }
            catch
            {
                CenterOnPrimaryScreen();
            }
        }

        // Center the splash in the primary screen's working area.
        // (WindowStartupLocation.CenterScreen would instead use the screen containing the mouse.)
        private void CenterOnPrimaryScreen()
        {
            Rect workArea = SystemParameters.WorkArea;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = workArea.Left + (workArea.Width - Width) / 2;
            Top = workArea.Top + (workArea.Height - Height) / 2;
        }
    }
}
