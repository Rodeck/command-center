using System.Runtime.InteropServices;

namespace CommandCenter.Core;

/// <summary>
/// Turns the PC's displays back on after Windows switched them off (idle timeout).
/// Needed when the monitors come back from the Mac: keyboard and mouse may still be on the
/// Mac, so nothing on the PC would wake the screens, and they stay black.
/// </summary>
public static class DisplayWaker
{
    /// <summary>How long the "display required" request is held.</summary>
    private static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(10);

    /// <summary>Returns a short description of what worked, for the log.</summary>
    public static async Task<string> WakeAsync()
    {
        var results = new List<string>();

        // 1. Power request "display required": a system power request, so it also works on the lock screen.
        var request = CreateDisplayRequest();
        if (request != IntPtr.Zero)
            results.Add("power request");

        // 2. Reset the display idle timer.
        if (SetThreadExecutionState(EsDisplayRequired) != 0)
            results.Add("idle timer reset");

        // 3. A 1-pixel mouse move and back. Works when the PC is unlocked; fails on the lock screen.
        if (NudgeMouse())
            results.Add("mouse nudge");

        if (request != IntPtr.Zero)
        {
            await Task.Delay(HoldTime);
            PowerClearRequest(request, PowerRequestDisplayRequired);
            CloseHandle(request);
        }

        return results.Count == 0 ? "nothing worked" : string.Join(", ", results);
    }

    private static IntPtr CreateDisplayRequest()
    {
        var context = new REASON_CONTEXT
        {
            Version = PowerRequestContextVersion,
            Flags = PowerRequestContextSimpleString,
            SimpleReasonString = "Command Center: monitors switched back to the PC",
        };
        var handle = PowerCreateRequest(ref context);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            return IntPtr.Zero;
        if (!PowerSetRequest(handle, PowerRequestDisplayRequired))
        {
            CloseHandle(handle);
            return IntPtr.Zero;
        }
        return handle;
    }

    private static bool NudgeMouse()
    {
        var inputs = new[]
        {
            new INPUT { Type = InputMouse, Mouse = new MOUSEINPUT { Dx = 1, Flags = MouseEventMove } },
            new INPUT { Type = InputMouse, Mouse = new MOUSEINPUT { Dx = -1, Flags = MouseEventMove } },
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    private const uint EsDisplayRequired = 0x00000002;
    private const int PowerRequestDisplayRequired = 0;
    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 0x1;
    private const uint InputMouse = 0;
    private const uint MouseEventMove = 0x0001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct REASON_CONTEXT
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string SimpleReasonString;
        // The union in the native struct is larger than one pointer; pad it.
        private IntPtr _pad1;
        private IntPtr _pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint Type;
        // MOUSEINPUT is the largest member of the native union; 8-byte aligned on x64.
        [FieldOffset(8)] public MOUSEINPUT Mouse;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr handle, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr handle, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);
}
