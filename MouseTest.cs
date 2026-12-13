using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Velocity;

/// <summary>Measures foreground movement delivery on the WPF dispatcher.</summary>
internal sealed class MouseTest(Window window) : IDisposable
{
    private const int WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint Remove = 1;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<RawHeader>();
    private static readonly uint PacketSize = (uint)Marshal.SizeOf<MousePacket>();
    private readonly List<double> intervals = new(10000);
    private HwndSource? source;
    private nint? device;
    private long started;
    private long previous;
    private double activeMs;
    private bool disposed;

    public void Start()
    {
        window.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (source != null)
            return;
        if (!window.IsActive || PresentationSource.FromVisual(window) is not HwndSource target)
            throw new InvalidOperationException("Focus Velocity and start the mouse test again.");

        // No INPUTSINK or NOLEGACY. Windows delivers only foreground input
        // and normal pointer behaviour continues during the test.
        target.AddHook(OnMessage);
        if (!Register(target.Handle, 0))
        {
            int error = Marshal.GetLastWin32Error();
            target.RemoveHook(OnMessage);
            throw new Win32Exception(error);
        }
        source = target;
        intervals.Clear();
        activeMs = 0;
        device = null;
        started = Stopwatch.GetTimestamp();
    }

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        // Leave WM_INPUT unhandled for default window-procedure cleanup.
        if (message != WmInput || wParam != 0 || !window.IsActive)
            return 0;

        long now = Stopwatch.GetTimestamp(); // QueryPerformanceCounter on Windows
        if (Stopwatch.GetElapsedTime(started, now).TotalSeconds > 10)
            return 0;
        uint size = PacketSize;
        if (GetRawInputData(lParam, RidInput, out var packet, ref size, HeaderSize) != PacketSize
            || packet.Header.Type != 0 || (packet.Flags & 1) != 0
            || (packet.X == 0 && packet.Y == 0))
            return 0;

        // Avoid mixing reports from multiple pointing devices.
        if (device == null)
            device = packet.Header.Device;
        else if (device != packet.Header.Device)
            return 0;
        else
        {
            double ms = Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
            if (ms < 100) // Treat longer pauses as idle, not a polling interval.
            {
                intervals.Add(ms);
                activeMs += ms;
            }
        }
        previous = now;
        return 0;
    }

    public string Stop()
    {
        window.VerifyAccess();
        if (source == null)
            return "Mouse test inactive.";
        bool removed = Detach();
        if (!removed)
            return "Could not unregister Raw Input. Close Velocity before playing.";
        if (activeMs < 7000 || intervals.Count < 100)
            return $"Incomplete ({activeMs / 1000:F1} s of motion). Move in continuous circles for 10 seconds.";

        intervals.Sort();
        int count = intervals.Count;
        double median = (intervals[(count - 1) / 2] + intervals[count / 2]) / 2;
        double p95 = intervals[(int)Math.Ceiling(count * 0.95) - 1];
        int gaps = count - 1 - intervals.FindLastIndex(ms => ms <= 16.67);
        return $"Median {median:F2} ms · 95th percentile {p95:F2} ms · {gaps} gaps over 16.67 ms"
             + $"\n{count:N0} local intervals over {activeMs / 1000:F1} s of motion. Pauses ≥100 ms excluded.";
    }

    private bool Detach()
    {
        if (source == null)
            return true;
        bool removed = Register(0, Remove);
        if (!source.IsDisposed)
            source.RemoveHook(OnMessage);
        source = null;
        return removed;
    }

    public void Dispose()
    {
        window.VerifyAccess();
        Detach();
        disposed = true;
    }

    private static bool Register(nint target, uint flags)
    {
        RawDevice mouse = new() { UsagePage = 1, Usage = 2, Flags = flags, Target = target };
        return RegisterRawInputDevices(ref mouse, 1, (uint)Marshal.SizeOf<RawDevice>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawDevice
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawHeader
    {
        public uint Type, Size;
        public nint Device, Param;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MousePacket
    {
        public RawHeader Header;
        public ushort Flags;
        public uint Buttons, RawButtons;
        public int X, Y;
        public uint Extra;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(ref RawDevice device, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint input, uint command, out MousePacket packet,
        ref uint size, uint headerSize);
}
