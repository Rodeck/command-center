using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace CommandCenter.Core;

/// <summary>System-wide shortcuts via RegisterHotKey, received on a hidden message-only window.</summary>
public sealed class GlobalHotkeys : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8, ModNoRepeat = 0x4000;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSource _source;
    private readonly Dictionary<int, string> _actions = new();
    private int _nextId = 1;

    public GlobalHotkeys()
    {
        _source = new HwndSource(new HwndSourceParameters("CommandCenterHotkeys") { ParentWindow = HwndMessage });
        _source.AddHook(WndProc);
    }

    /// <summary>Raised on the UI thread with the action id bound to the pressed shortcut.</summary>
    public event Action<string>? Pressed;

    /// <summary>Returns false if another app already uses this shortcut.</summary>
    public bool Register(HotkeyGesture gesture, string actionId)
    {
        var id = _nextId++;
        var vk = (uint)KeyInterop.VirtualKeyFromKey(gesture.Key);
        if (!RegisterHotKey(_source.Handle, id, ToNative(gesture.Modifiers) | ModNoRepeat, vk))
            return false;
        _actions[id] = actionId;
        return true;
    }

    public void UnregisterAll()
    {
        foreach (var id in _actions.Keys)
            UnregisterHotKey(_source.Handle, id);
        _actions.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _actions.TryGetValue(wParam.ToInt32(), out var actionId))
        {
            handled = true;
            Pressed?.Invoke(actionId);
        }
        return IntPtr.Zero;
    }

    private static uint ToNative(ModifierKeys m) =>
        (m.HasFlag(ModifierKeys.Alt) ? ModAlt : 0) |
        (m.HasFlag(ModifierKeys.Control) ? ModControl : 0) |
        (m.HasFlag(ModifierKeys.Shift) ? ModShift : 0) |
        (m.HasFlag(ModifierKeys.Windows) ? ModWin : 0);

    public void Dispose()
    {
        UnregisterAll();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
