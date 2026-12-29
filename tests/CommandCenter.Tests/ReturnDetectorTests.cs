using CommandCenter.Features.MonitorSwitch;

namespace CommandCenter.Tests;

public class ReturnDetectorTests
{
    private const byte Pc = 0x0F;
    private const byte Mac = 0x10;

    [Fact]
    public void Ignores_pc_input_before_monitor_has_left()
    {
        // Right after the switch command the monitor can still report the old input.
        var d = new ReturnDetector(Pc);
        Assert.False(d.Observe(Pc));
        Assert.False(d.Observe(Pc));
        Assert.False(d.Observe(Pc));
        Assert.False(d.Armed);
    }

    [Fact]
    public void Triggers_after_two_pc_reads_once_armed()
    {
        var d = new ReturnDetector(Pc);
        Assert.False(d.Observe(Mac));
        Assert.True(d.Armed);
        Assert.False(d.Observe(Pc));
        Assert.True(d.Observe(Pc));
    }

    [Fact]
    public void Failed_reads_do_not_reset_or_trigger()
    {
        var d = new ReturnDetector(Pc);
        Assert.False(d.Observe(null));
        Assert.False(d.Armed);
        d.Observe(Mac);
        Assert.False(d.Observe(Pc));
        Assert.False(d.Observe(null));
        Assert.True(d.Observe(Pc));
    }

    [Fact]
    public void A_mac_read_resets_the_streak()
    {
        var d = new ReturnDetector(Pc);
        d.Observe(Mac);
        Assert.False(d.Observe(Pc));
        Assert.False(d.Observe(Mac));
        Assert.False(d.Observe(Pc));
        Assert.True(d.Observe(Pc));
    }
}
