using System.Windows.Input;

namespace CommandCenter.Core;

/// <summary>A global shortcut such as "Ctrl+Alt+M".</summary>
public sealed record HotkeyGesture(ModifierKeys Modifiers, Key Key)
{
    public static bool TryParse(string? text, out HotkeyGesture? gesture, out string? error)
    {
        gesture = null;
        error = null;

        var parts = (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            error = $"'{text}' needs at least one modifier and a key, e.g. Ctrl+Alt+M.";
            return false;
        }

        var modifiers = ModifierKeys.None;
        foreach (var part in parts[..^1])
        {
            var mod = part.ToLowerInvariant() switch
            {
                "ctrl" or "control" => ModifierKeys.Control,
                "alt" => ModifierKeys.Alt,
                "shift" => ModifierKeys.Shift,
                "win" or "windows" => ModifierKeys.Windows,
                _ => (ModifierKeys?)null,
            };
            if (mod == null)
            {
                error = $"Unknown modifier '{part}' in '{text}'. Use Ctrl, Alt, Shift or Win.";
                return false;
            }
            modifiers |= mod.Value;
        }

        var keyText = parts[^1];
        // Allow "1" for the D1 key.
        if (keyText.Length == 1 && char.IsDigit(keyText[0]))
            keyText = "D" + keyText;

        if (!Enum.TryParse<Key>(keyText, ignoreCase: true, out var key) || key == Key.None)
        {
            error = $"Unknown key '{parts[^1]}' in '{text}'.";
            return false;
        }

        gesture = new HotkeyGesture(modifiers, key);
        return true;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        var key = Key is >= Key.D0 and <= Key.D9 ? Key.ToString()[1..] : Key.ToString();
        parts.Add(key);
        return string.Join("+", parts);
    }
}
