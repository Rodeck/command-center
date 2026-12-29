namespace CommandCenter.Features.MonitorSwitch;

/// <summary>
/// Decides when the leader monitor has come back to the PC input.
/// It must first see the monitor on another input (so a slow switch is not read as "back"),
/// then see the PC input on <see cref="RequiredMatches"/> reads in a row (reads can be noisy).
/// Failed reads (null) are ignored.
/// </summary>
public sealed class ReturnDetector
{
    private readonly byte _pcInput;
    private int _streak;

    public ReturnDetector(byte pcInput, int requiredMatches = 2)
    {
        _pcInput = pcInput;
        RequiredMatches = requiredMatches;
    }

    public int RequiredMatches { get; }

    /// <summary>True once the monitor was seen away from the PC input.</summary>
    public bool Armed { get; private set; }

    /// <summary>Returns true when the monitor is confirmed back on the PC input.</summary>
    public bool Observe(byte? reading)
    {
        if (reading == null)
            return false;

        if (reading != _pcInput)
        {
            Armed = true;
            _streak = 0;
            return false;
        }

        if (!Armed)
            return false;

        _streak++;
        return _streak >= RequiredMatches;
    }
}
