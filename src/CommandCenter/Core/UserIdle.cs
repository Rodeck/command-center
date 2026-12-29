using System.Runtime.InteropServices;

namespace CommandCenter.Core;

/// <summary>
/// Time since the last keyboard or mouse input on this PC (Windows' own idle counter).
/// Unlike "is the PC awake", this drops to zero only when someone uses it. Keyboard and mouse
/// that the KVM moved to the Mac do not count. Safe to call from any thread.
/// </summary>
public static class UserIdle
{
    public static TimeSpan Get()
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;
        // Both are milliseconds since boot as 32-bit values; unsigned subtraction handles the 49-day wrap.
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(idleMs);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);
}
