using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;

namespace Velocity;

// SDL attaches its child HWND to this window. Keep the parent alive until
// streamer.stop has returned, including during cancellation and Alt+F4.
internal sealed class StreamWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    struct RectPx { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    static extern bool GetClientRect(nint hwnd, out RectPx rect);

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public RectPx Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint="GetMonitorInfoW")]
    static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    Rect normalBounds;
    bool wasMaximized;
    public bool Fullscreen => WindowStyle == WindowStyle.None;

    readonly CancellationTokenSource stop;
    bool releasing;
    public bool Changed { get; private set; } = true;
    Window? hud;
    readonly System.Windows.Controls.TextBlock rate = new() {
        Foreground = Brushes.White, FontSize = 13, Padding = new Thickness(9,4,9,4)
    };

    [DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")]
    static extern nint GetStyle(nint handle, int index);
    [DllImport("user32.dll", EntryPoint="SetWindowLongPtrW")]
    static extern nint SetStyle(nint handle, int index, nint style);

    public void ShowFrameRate(string text)
    {
        if (rate.Text == text) return;
        rate.Text = text;
        if (hud == null)
        {
            // An owned, click-through window sits above the native video child.
            hud = new Window {
                Owner = this, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true, Background = new SolidColorBrush(Color.FromArgb(202,12,18,27)),
                ShowActivated = false, ShowInTaskbar = false, Focusable = false,
                SizeToContent = SizeToContent.WidthAndHeight, Content = rate
            };
            hud.SourceInitialized += (_,_) => {
                var h = new WindowInteropHelper(hud).Handle;
                SetStyle(h, -20, GetStyle(h,-20) | 0x08000020); // NOACTIVATE | TRANSPARENT
            };
            hud.SizeChanged += (_,_) => PositionHud();
            hud.Show();
        }
        PositionHud();
    }

    void PositionHud()
    {
        if (hud == null || WindowState == WindowState.Minimized || !IsVisible) return;
        var pos = PointToScreen(new Point(12, 10));
        SetWindowPos(new WindowInteropHelper(hud).Handle,0,(int)pos.X,(int)pos.Y,0,0,0x15);
    }

    public StreamWindow(CancellationTokenSource stop)
    {
        this.stop = stop;
        Title = "Fortnite • Velocity";
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        MinWidth = 320;
        MinHeight = 240;
        Width = Math.Min(1296,SystemParameters.WorkArea.Width);
        Height = Math.Min(759,SystemParameters.WorkArea.Height);
        SizeChanged += (_,_) => Changed = true;
        LocationChanged += (_,_) => Changed = true;
        StateChanged += (_,_) => Changed = true;
        DpiChanged += (_,_) => Changed = true;
        PreviewKeyDown += (_,e) =>
        {
            if (e.Key != Key.F11) return;
            e.Handled = true;
            if (!e.IsRepeat) ToggleFullscreen();
        };
        Closing += (_,e) =>
        {
            if (releasing) return;
            e.Cancel = true;
            stop.Cancel();
        };
    }

    public void Release()
    {
        releasing = true;
        Close();
    }

    public void ToggleFullscreen()
    {
        if (!Fullscreen)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info)) return;
            normalBounds = RestoreBounds;
            wasMaximized = WindowState == WindowState.Maximized;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            var r = info.Monitor;
            // Use the full monitor in physical pixels, including the taskbar area.
            const uint noZOrder = 4, frameChanged = 32, noActivate = 16;
            if (!SetWindowPos(hwnd,0,r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top,
                noZOrder | frameChanged | noActivate))
                WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            Left = normalBounds.Left;
            Top = normalBounds.Top;
            Width = normalBounds.Width;
            Height = normalBounds.Height;
            if (wasMaximized) WindowState = WindowState.Maximized;
        }
        UpdateLayout();
        Changed = true;
    }

    internal void VerifyFullscreen()
    {
        var before = RestoreBounds;
        ToggleFullscreen();
        var hwnd = new WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!Fullscreen || !GetMonitorInfo(MonitorFromWindow(hwnd, 2),ref info) ||
            !GetClientRect(hwnd,out var size) || size.Right != info.Monitor.Right-info.Monitor.Left ||
            size.Bottom != info.Monitor.Bottom-info.Monitor.Top)
            throw new InvalidOperationException("Fullscreen did not fill the monitor.");
        ToggleFullscreen();
        if (Fullscreen || Math.Abs(Width-before.Width)>1 || Math.Abs(Height-before.Height)>1)
            throw new InvalidOperationException("Window size did not restore.");
    }

    public object Surface()
    {
        PositionHud();
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || !GetClientRect(handle,out var bounds))
            throw new InvalidOperationException("The game window is unavailable.");
        // NativeSurface consumes physical pixels. Preserve the 16:9 stream
        // even when the desktop or the resized window is a different shape.
        var w = Math.Max(320,bounds.Right);
        var h = Math.Max(180,bounds.Bottom);
        var width = Math.Min(w,h*16/9);
        var height = width*9/16;
        var x = (w-width)/2;
        var y = (h-height)/2;
        var origin = PointToScreen(new Point(0,0));
        Changed = false;
        return new {
            windowHandle = handle.ToInt64().ToString(CultureInfo.InvariantCulture),
            visible = IsVisible && WindowState != WindowState.Minimized,
            rect = new {x,y,width,height},
            screenRect = new { x=(int)origin.X+x, y=(int)origin.Y+y, width,height },
            deviceScaleFactor = VisualTreeHelper.GetDpi(this).DpiScaleX
        };
    }
}
