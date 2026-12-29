using System.Globalization;
using System.Text.RegularExpressions;

namespace CommandCenter.Displays;

/// <summary>Parsed DDC/CI (MCCS) capabilities string.</summary>
public sealed record Capabilities(string Model, IReadOnlyList<byte> InputSources)
{
    private static readonly Regex ModelRegex = new(@"model\(([^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "60(" not preceded by another hex digit, e.g. "... 52 60(01 03 0F 11) 87 ...".
    private static readonly Regex InputsRegex = new(@"(?<![0-9A-Fa-f])60\(([0-9A-Fa-f\s]*)\)", RegexOptions.Compiled);

    public static Capabilities Parse(string? caps)
    {
        if (string.IsNullOrWhiteSpace(caps))
            return new Capabilities("", []);

        var model = ModelRegex.Match(caps) is { Success: true } m ? m.Groups[1].Value.Trim() : "";

        var inputs = new List<byte>();
        var im = InputsRegex.Match(caps);
        if (im.Success)
        {
            foreach (var token in im.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                    inputs.Add(b);
            }
        }

        return new Capabilities(model, inputs);
    }
}

/// <summary>Standard MCCS names for VCP 0x60 (input source). Vendors do not always follow them.</summary>
public static class InputNames
{
    private static readonly Dictionary<byte, string> Names = new()
    {
        [0x01] = "VGA-1",
        [0x02] = "VGA-2",
        [0x03] = "DVI-1",
        [0x04] = "DVI-2",
        [0x0F] = "DisplayPort-1",
        [0x10] = "DisplayPort-2",
        [0x11] = "HDMI-1",
        [0x12] = "HDMI-2",
        [0x1B] = "USB-C",
    };

    public static string Describe(byte code) =>
        Names.TryGetValue(code, out var name) ? $"{name} (0x{code:X2})" : $"0x{code:X2}";
}
