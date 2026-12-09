using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace LocalMusic
{
    internal static class WindowGeometry
    {
        private const int GetMinMaxInfoMessage = 0x0024;
        private const int NearestMonitor = 2;
        private const uint NoOwnerZOrder = 0x0200;
        private static readonly IntPtr Topmost = new IntPtr(-1);

        public static void UseMonitorWorkArea(Window window)
        {
            window.SourceInitialized += delegate
            {
                IntPtr handle = new WindowInteropHelper(window).Handle;
                HwndSource.FromHwnd(handle).AddHook(ConstrainMaximizedBounds);
            };
        }

        private static IntPtr ConstrainMaximizedBounds(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            MonitorInfo monitor;
            if (message != GetMinMaxInfoMessage || !TryGetMonitor(window, out monitor))
                return IntPtr.Zero;

            var bounds = (MinMaxInfo)Marshal.PtrToStructure(lParam, typeof(MinMaxInfo));
            bounds.MaxPosition.X = monitor.Work.Left - monitor.Screen.Left;
            bounds.MaxPosition.Y = monitor.Work.Top - monitor.Screen.Top;
            bounds.MaxSize.X = monitor.Work.Width;
            bounds.MaxSize.Y = monitor.Work.Height;
            Marshal.StructureToPtr(bounds, lParam, false);
            return IntPtr.Zero;
        }

        public static void FillOwnerMonitor(Window window, Window owner)
        {
            IntPtr ownerHandle = new WindowInteropHelper(owner).Handle;
            MonitorInfo monitor;
            if (!TryGetMonitor(ownerHandle, out monitor))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr handle = new WindowInteropHelper(window).Handle;
            NativeRect screen = monitor.Screen;
            if (!SetWindowPos(handle, Topmost, screen.Left, screen.Top, screen.Width, screen.Height, NoOwnerZOrder))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        private static bool TryGetMonitor(IntPtr window, out MonitorInfo info)
        {
            info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            IntPtr monitor = MonitorFromWindow(window, NearestMonitor);
            return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
            public int Width { get { return Right - Left; } }
            public int Height { get { return Bottom - Top; } }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Screen, Work;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetMonitorInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    }

    internal sealed class PlaybackFullscreen
    {
        private readonly Window _owner;
        public Window View { get; private set; }

        public PlaybackFullscreen(Window owner, ResourceDictionary theme, Grid stageSlot, Grid barSlot,
            Border videoMatte, Button exit, Action togglePlayback, Func<bool> keepControlsVisible)
        {
            _owner = owner;
            var stage = (Border)stageSlot.Children[0];
            var bar = (Border)barSlot.Children[0];
            var root = new Grid { Background = Brushes.Black, Focusable = true };
            var stagePadding = stage.Padding;
            var stageFrame = stage.BorderThickness;
            var stageCorners = stage.CornerRadius;
            var videoCorners = videoMatte.CornerRadius;
            var controlsOverlay = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Height = barSlot.ActualHeight > 0 ? barSlot.ActualHeight : 104,
                Visibility = Visibility.Collapsed
            };

            View = new Window
            {
                Owner = owner,
                Title = "全屏播放",
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                Background = Brushes.Black,
                FontFamily = owner.FontFamily,
                Opacity = 0,
                Content = root,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = owner.Left,
                Top = owner.Top
            };
            View.Resources.MergedDictionaries.Add(theme);

            stageSlot.Children.Remove(stage);
            barSlot.Children.Remove(bar);
            stage.Padding = new Thickness(0);
            stage.BorderThickness = new Thickness(0);
            stage.CornerRadius = new CornerRadius(0);
            videoMatte.CornerRadius = new CornerRadius(0);
            controlsOverlay.Child = bar;
            root.Children.Add(stage);
            root.Children.Add(controlsOverlay);
            root.Children.Add(exit);

            exit.Click += delegate { View.Close(); };
            View.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.Escape || args.Key == Key.F11)
                {
                    args.Handled = true;
                    View.Close();
                }
                else if (args.Key == Key.Space && !(Keyboard.FocusedElement is Button) && !(Keyboard.FocusedElement is Slider))
                {
                    args.Handled = true;
                    togglePlayback();
                }
            };
            root.PreviewMouseMove += (sender, args) =>
            {
                bool nearBottom = args.GetPosition(root).Y >= root.ActualHeight - controlsOverlay.Height - 28;
                controlsOverlay.Visibility = nearBottom || controlsOverlay.IsKeyboardFocusWithin || keepControlsVisible()
                    ? Visibility.Visible : Visibility.Collapsed;
            };
            root.MouseLeave += delegate
            {
                if (!controlsOverlay.IsKeyboardFocusWithin && !keepControlsVisible())
                    controlsOverlay.Visibility = Visibility.Collapsed;
            };
            View.Activated += delegate { View.Topmost = true; };
            View.Deactivated += delegate { if (View.IsVisible) View.Topmost = false; };
            View.Closed += delegate
            {
                root.Children.Remove(stage);
                controlsOverlay.Child = null;
                stage.Padding = stagePadding;
                stage.BorderThickness = stageFrame;
                stage.CornerRadius = stageCorners;
                videoMatte.CornerRadius = videoCorners;
                stageSlot.Children.Add(stage);
                barSlot.Children.Add(bar);
            };
        }

        public void Show()
        {
            try
            {
                View.Show();
                WindowGeometry.FillOwnerMonitor(View, _owner);
                View.Opacity = 1;
                ((Grid)View.Content).Focus();
            }
            catch
            {
                View.Close();
                throw;
            }
        }

        public void Close() { View.Close(); }
    }
}
