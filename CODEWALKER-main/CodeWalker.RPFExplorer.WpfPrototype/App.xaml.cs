using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class App : Application
    {
        private static int childWindowCascadeStep;
        private static ImageSource sharedAppIcon;
        private static bool crashHooked;

        private static ImageSource GetSharedAppIcon()
        {
            if (sharedAppIcon != null) return sharedAppIcon;
            try
            {
                var uri = new Uri("pack://application:,,,/Assets/AppIcon.ico", UriKind.Absolute);
                var frame = BitmapFrame.Create(uri, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (frame != null)
                {
                    frame.Freeze();
                    sharedAppIcon = frame;
                }
            }
            catch
            {
            }
            return sharedAppIcon;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += HandleDispatcherException;
            if (!crashHooked)
            {
                crashHooked = true;
                AppDomain.CurrentDomain.UnhandledException += HandleDomainUnhandledException;
                TaskScheduler.UnobservedTaskException += HandleUnobservedTaskException;
            }

            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) =>
                {
                    if (sender is Window w)
                    {
                        var icon = GetSharedAppIcon();
                        if (icon != null && w.Icon == null)
                        {
                            w.Icon = icon;
                        }
                        if (Current?.Resources["AppFont"] is FontFamily appFont)
                        {
                            w.FontFamily = appFont;
                        }
                        ThemeManager.ApplyWindowChrome(w);
                        if (w is ModelViewerWindow || w is TextureViewerWindow || w is SettingsWindow)
                        {
                            ApplyResponsiveCenteredViewerBounds(w);
                        }
                        else
                        {
                            ApplyStandaloneChildCascade(w);
                        }
                        HookChildWindowOwnerRestore(w);
                        UiAnimations.AnimateWindowEntrance(w);
                    }
                }));
            EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent,
                new KeyEventHandler(HandleViewerEscape));
            ThemeManager.Apply(ExplorerSettings.Current.Theme);
            UiAnimations.Initialize();
            base.OnStartup(e);
            _ = CacheManager.CleanupAsync();
        }

        private static void ApplyResponsiveCenteredViewerBounds(Window window)
        {
            if (window == null) return;
            if (window.WindowState == WindowState.Maximized) window.WindowState = WindowState.Normal;

            FitViewerToWorkArea(window, GetHostMonitorWorkArea(window));
        }

        private static void FitViewerToWorkArea(Window window, Rect area)
        {
            var availableWidth = Math.Max(1, area.Width - 40);
            var availableHeight = Math.Max(1, area.Height - 40);
            window.MinWidth = Math.Min(window.MinWidth, availableWidth);
            window.MinHeight = Math.Min(window.MinHeight, availableHeight);

            var maxWidth = Math.Min(availableWidth, Math.Max(window.MinWidth, 1240));
            var maxHeight = Math.Min(availableHeight, Math.Max(window.MinHeight, 780));
            var minWidth = Math.Min(maxWidth, Math.Max(window.MinWidth, 860));
            var minHeight = Math.Min(maxHeight, Math.Max(window.MinHeight, 560));
            var targetWidth = Math.Clamp(Math.Round(area.Width * 0.78), minWidth, maxWidth);
            var targetHeight = Math.Clamp(Math.Round(area.Height * 0.78), minHeight, maxHeight);
            window.Width = targetWidth;
            window.Height = targetHeight;
            window.Left = Math.Round(area.Left + Math.Max(0, (area.Width - targetWidth) * 0.5));
            window.Top = Math.Round(area.Top + Math.Max(0, (area.Height - targetHeight) * 0.5));
        }

        private static void ApplyStandaloneChildCascade(Window window)
        {
            if (window == null || ReferenceEquals(window, Current?.MainWindow)) return;
            if (window.Owner == null && window.WindowStartupLocation != WindowStartupLocation.CenterScreen) return;
            if (window.WindowState == WindowState.Maximized) window.WindowState = WindowState.Normal;

            var area = GetHostMonitorWorkArea(window);
            var w = Math.Min(window.ActualWidth > 0 ? window.ActualWidth : window.Width, area.Width - 32);
            var h = Math.Min(window.ActualHeight > 0 ? window.ActualHeight : window.Height, area.Height - 32);
            if (double.IsNaN(w) || w <= 0) w = 720;
            if (double.IsNaN(h) || h <= 0) h = 480;

            var owner = window.Owner ?? Current?.MainWindow;
            if (owner != null && owner.IsLoaded)
            {
                var step = (childWindowCascadeStep++ % 4) * 20;
                var ownerW = owner.WindowState == WindowState.Maximized ? area.Width : owner.ActualWidth;
                var ownerH = owner.WindowState == WindowState.Maximized ? area.Height : owner.ActualHeight;
                var ownerL = owner.WindowState == WindowState.Maximized ? area.Left : owner.Left;
                var ownerT = owner.WindowState == WindowState.Maximized ? area.Top : owner.Top;
                var targetLeft = ownerL + (ownerW - w) * 0.5 + step;
                var targetTop = ownerT + (ownerH - h) * 0.5 + step;
                window.Left = Math.Round(Math.Clamp(targetLeft, area.Left + 16, Math.Max(area.Left + 16, area.Right - w - 16)));
                window.Top = Math.Round(Math.Clamp(targetTop, area.Top + 16, Math.Max(area.Top + 16, area.Bottom - h - 16)));
            }
            else
            {
                window.Left = Math.Round(area.Left + Math.Max(0, (area.Width - w) * 0.5));
                window.Top = Math.Round(area.Top + Math.Max(0, (area.Height - h) * 0.5));
            }
        }

        private static Rect GetHostMonitorWorkArea(Window window)
        {
            var host = window?.Owner ?? Current?.MainWindow ?? window;
            try
            {
                if (host != null)
                {
                    var hwnd = new WindowInteropHelper(host).Handle;
                    if (hwnd == IntPtr.Zero && Current?.MainWindow != null)
                    {
                        hwnd = new WindowInteropHelper(Current.MainWindow).Handle;
                        host = Current.MainWindow;
                    }
                    if (hwnd != IntPtr.Zero)
                    {
                        var hMonitor = MonitorFromWindow(hwnd, 2);
                        if (hMonitor != IntPtr.Zero)
                        {
                            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                            if (GetMonitorInfoW(hMonitor, ref info))
                            {
                                var work = info.rcWork;
                                var source = PresentationSource.FromVisual(host);
                                if (source?.CompositionTarget != null)
                                {
                                    var m = source.CompositionTarget.TransformFromDevice;
                                    var tl = m.Transform(new Point(work.Left, work.Top));
                                    var br = m.Transform(new Point(work.Right, work.Bottom));
                                    return new Rect(tl, br);
                                }
                                return new Rect(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top);
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return SystemParameters.WorkArea;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        private static readonly System.Collections.Generic.HashSet<Window> HookedChildWindows =
            new System.Collections.Generic.HashSet<Window>();

        private static void HookChildWindowOwnerRestore(Window window)
        {
            if (window == null || ReferenceEquals(window, Current?.MainWindow)) return;
            if (!window.ShowActivated || window is DarkConfirmDialog) return;
            if (string.Equals(window.GetType().Name, "ModelBatchRenderWindow", StringComparison.Ordinal)) return;
            lock (HookedChildWindows)
            {
                if (!HookedChildWindows.Add(window)) return;
            }

            window.Closing += (_, args) =>
            {
                if (args.Cancel) return;
                var target = window.Owner ?? Current?.MainWindow;
                if (target != null && !ReferenceEquals(target, window) && target.IsLoaded && target.IsVisible)
                {
                    RestoreWindowForeground(target);
                }
            };

            window.Closed += (_, __) =>
            {
                lock (HookedChildWindows) { HookedChildWindows.Remove(window); }
                var target = window.Owner ?? Current?.MainWindow;
                if (target == null || ReferenceEquals(target, window) || !target.IsLoaded || !target.IsVisible) return;
                RestoreWindowForeground(target);
                target.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => RestoreWindowForeground(target)));
            };
        }

        private static void RestoreWindowForeground(Window target)
        {
            if (target == null || !target.IsLoaded || !target.IsVisible) return;
            try
            {
                if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
                target.Activate();
                var hwnd = new WindowInteropHelper(target).Handle;
                if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
            }
            catch
            {
            }
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private static void HandleViewerEscape(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || !(sender is Window window) || ReferenceEquals(window, Current?.MainWindow) || window is DarkConfirmDialog) return;
            if (window is PreviewWindow pw && pw.FindName("FindBar") is FrameworkElement fb && fb.Visibility == Visibility.Visible) return;
            e.Handled = true;
            var target = window.Owner ?? Current?.MainWindow;
            if (target != null && target.IsVisible && !ReferenceEquals(target, window))
            {
                // Transfer Win32 foreground to owner BEFORE child HWND closes so Windows never surfaces an unrelated app
                RestoreWindowForeground(target);
            }
            window.Close();
            if (target != null && target.IsVisible && !ReferenceEquals(target, window))
            {
                RestoreWindowForeground(target);
            }
        }

        private static void HandleDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            // Vortice.Wpf 3.8 can call ClearState on an already released context while a
            // DrawingSurface is being removed. It is a teardown-only library defect: the
            // viewer is already closed and the Explorer process must not be terminated.
            if (e.Exception is NullReferenceException &&
                (e.Exception.StackTrace?.IndexOf("Vortice.Wpf.DrawingSurface.EndD3D", StringComparison.Ordinal) ?? -1) >= 0)
            {
                e.Handled = true;
                return;
            }

            try
            {
                AppLog.Write("DISPATCHER EXCEPTION: " + e.Exception);
            }
            catch
            {
            }

            // Recover gracefully from non-corrupting UI/IO exceptions instead of crashing the whole shell.
            if (e.Exception is InvalidOperationException ||
                e.Exception is ArgumentException ||
                e.Exception is IOException ||
                e.Exception is COMException ||
                e.Exception is UnauthorizedAccessException)
            {
                e.Handled = true;
                return;
            }

            AppLog.WriteCrashReportToDesktop("WPF DispatcherUnhandledException", e.Exception);
        }

        private static void HandleDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                AppLog.Write("DOMAIN UNHANDLED (" + (e.IsTerminating ? "terminating" : "non-terminating") + "): " + e.ExceptionObject);
                AppLog.WriteCrashReportToDesktop(
                    e.IsTerminating ? "AppDomain Fatal UnhandledException" : "AppDomain UnhandledException",
                    e.ExceptionObject as Exception,
                    e.ExceptionObject?.ToString());
            }
            catch
            {
            }
        }

        private static void HandleUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            try
            {
                AppLog.Write("UNOBSERVED TASK EXCEPTION: " + e.Exception);
            }
            catch
            {
            }
            e.SetObserved();
        }
    }
}
