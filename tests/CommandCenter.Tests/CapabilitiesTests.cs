using CommandCenter.Displays;

namespace CommandCenter.Tests;

public class CapabilitiesTests
{
    // Real strings read from this PC's monitors.
    private const string Gigabyte =
        "(prot(monitor)type(LCD)model(GIGABYTE)cmds(01 02 03 07 0C E3 F3)vcp(02 04 05 06 08 0B 0C 10 12 14(01 02 04 05 06 08 0B) 16 18 1A 52 60(01 03 0F 11) 87 AC AE B2 B6 C6 C8 CA CC(01 02 03 04 06 0A 0D) D6(01 04 05) DF FD FF)mswhql(1)asset_eep(40)mccs_ver(2.2))";

    private const string Dell =
        "(prot(monitor)type(lcd)model(P2423DE)cmds(01 02 03 07 0C E3 F3)vcp(02 04 05 08 10 12 14(05 08 0B 0C) 16 18 1A 52 60( 1B 0F 11) AA(01 02 04) AC AE B2 B6 C6 C8 C9 CC(02 03 04 06 09 0A 0D 0E) D6(01 04 05) DC(00 03 05) DF E0 E1 E2(00 02 04 0E 12 14) F1 F2 FE FD)mccs_ver(2.1)mswhql(1))";

    [Fact]
    public void Parses_gigabyte_model_and_inputs()
    {
        var caps = Capabilities.Parse(Gigabyte);
        Assert.Equal("GIGABYTE", caps.Model);
        Assert.Equal(new byte[] { 0x01, 0x03, 0x0F, 0x11 }, caps.InputSources);
    }

    [Fact]
    public void Parses_dell_inputs_with_leading_space()
    {
        var caps = Capabilities.Parse(Dell);
        Assert.Equal("P2423DE", caps.Model);
        Assert.Equal(new byte[] { 0x1B, 0x0F, 0x11 }, caps.InputSources);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    public void Handles_missing_or_invalid_strings(string? input)
    {
        var caps = Capabilities.Parse(input);
        Assert.Equal("", caps.Model);
        Assert.Empty(caps.InputSources);
    }

    [Fact]
    public void Does_not_match_60_inside_another_code()
    {
        var caps = Capabilities.Parse("model(X)vcp(E60(01 02) 10)");
        Assert.Empty(caps.InputSources);
    }

    [Theory]
    [InlineData(0x0F, "DisplayPort-1 (0x0F)")]
    [InlineData(0x11, "HDMI-1 (0x11)")]
    [InlineData(0xAB, "0xAB")]
    public void Describes_input_codes(int code, string expected) =>
        Assert.Equal(expected, InputNames.Describe((byte)code));
}
