using System.Text;
using static CommandCenter.Displays.NativeMethods;

namespace CommandCenter.Displays;

public sealed record DisplayInfo(
    string Device,
    string Model,
    bool DdcSupported,
    byte? CurrentInput,
    IReadOnlyList<byte> SupportedInputs);

public enum SetInputOutcome { Switched, AlreadyActive, NotFound, Failed }

public sealed record SetInputResult(string Model, byte Input, SetInputOutcome Outcome);

/// <summary>
/// Reads and switches monitor inputs over DDC/CI (VCP code 0x60).
/// Monitors are identified by the model name in their DDC capabilities string.
/// All DDC traffic is serialized, because monitors handle parallel requests badly.
/// </summary>
public sealed class DdcService
{
    private const byte VcpInputSource = 0x60;
    private const int Retries = 3;
    private const int RetryDelayMs = 120;

    private readonly SemaphoreSlim _lock = new(1, 1);

    // Device key -> model ("" = no DDC answer). Reading capabilities is slow (~0.5-1 s),
    // so it is cached until the display layout changes.
    private readonly Dictionary<string, string> _modelCache = new();

    private sealed record PhysicalMonitor(string Key, IntPtr Handle);

    /// <summary>Call when Windows reports a display change.</summary>
    public void InvalidateCache()
    {
        lock (_modelCache) _modelCache.Clear();
    }

    public Task<IReadOnlyList<DisplayInfo>> ScanAsync() => RunLocked<IReadOnlyList<DisplayInfo>>(() =>
        WithMonitors(monitors => monitors.Select(pm =>
        {
            var caps = ReadCapabilities(pm.Handle);
            var parsed = Capabilities.Parse(caps);
            lock (_modelCache) _modelCache[pm.Key] = parsed.Model;
            var current = ReadInput(pm.Handle);
            return new DisplayInfo(pm.Key, parsed.Model, caps != null || current != null, current, parsed.InputSources);
        }).ToList()));

    public Task<byte?> ReadInputAsync(string model) => RunLocked(() =>
        WithMonitors(monitors => Find(monitors, model) is { } pm ? ReadInput(pm.Handle) : null));

    public Task<SetInputResult> SetInputAsync(string model, byte input) => RunLocked(() =>
        WithMonitors(monitors =>
        {
            var pm = Find(monitors, model);
            if (pm == null)
                return new SetInputResult(model, input, SetInputOutcome.NotFound);

            // Setting the active input again can make some monitors blank for a moment.
            if (ReadInput(pm.Handle) == input)
                return new SetInputResult(model, input, SetInputOutcome.AlreadyActive);

            for (var i = 0; i < Retries; i++)
            {
                if (SetVCPFeature(pm.Handle, VcpInputSource, input))
                    return new SetInputResult(model, input, SetInputOutcome.Switched);
                Thread.Sleep(RetryDelayMs);
            }
            return new SetInputResult(model, input, SetInputOutcome.Failed);
        }));

    private async Task<T> RunLocked<T>(Func<T> work)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(work).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Find a monitor by model. Uses the cache first; probes unknown or silent monitors only if needed.</summary>
    private PhysicalMonitor? Find(List<PhysicalMonitor> monitors, string model)
    {
        bool Matches(PhysicalMonitor pm)
        {
            lock (_modelCache)
                return _modelCache.TryGetValue(pm.Key, out var m) && string.Equals(m, model, StringComparison.OrdinalIgnoreCase);
        }

        var cached = monitors.FirstOrDefault(Matches);
        if (cached != null)
            return cached;

        foreach (var pm in monitors)
        {
            string? known;
            lock (_modelCache) _modelCache.TryGetValue(pm.Key, out known);
            if (!string.IsNullOrEmpty(known))
                continue; // Known and not the one we want.

            var parsed = Capabilities.Parse(ReadCapabilities(pm.Handle));
            lock (_modelCache) _modelCache[pm.Key] = parsed.Model;
            if (string.Equals(parsed.Model, model, StringComparison.OrdinalIgnoreCase))
                return pm;
        }
        return null;
    }

    private static T WithMonitors<T>(Func<List<PhysicalMonitor>, T> work)
    {
        var opened = new List<PHYSICAL_MONITOR[]>();
        var list = new List<PhysicalMonitor>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            var device = GetMonitorInfo(hMonitor, ref info) ? info.szDevice : hMonitor.ToString();

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var count) || count == 0)
                return true;

            var arr = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, arr))
                return true;

            opened.Add(arr);
            for (var i = 0; i < arr.Length; i++)
                list.Add(new PhysicalMonitor($"{device}/{i}", arr[i].hPhysicalMonitor));
            return true;
        }, IntPtr.Zero);

        try
        {
            return work(list);
        }
        finally
        {
            foreach (var arr in opened)
                DestroyPhysicalMonitors((uint)arr.Length, arr);
        }
    }

    private static string? ReadCapabilities(IntPtr handle)
    {
        for (var i = 0; i < Retries; i++)
        {
            if (GetCapabilitiesStringLength(handle, out var length) && length > 0)
            {
                var sb = new StringBuilder((int)length + 1);
                if (CapabilitiesRequestAndCapabilitiesReply(handle, sb, length) && sb.Length > 0)
                    return sb.ToString();
            }
            Thread.Sleep(RetryDelayMs);
        }
        return null;
    }

    private static byte? ReadInput(IntPtr handle)
    {
        for (var i = 0; i < Retries; i++)
        {
            // Some monitors (e.g. Dell) put extra data in the high byte: 0x0F0F means 0x0F.
            if (GetVCPFeatureAndVCPFeatureReply(handle, VcpInputSource, IntPtr.Zero, out var current, out _))
                return (byte)(current & 0xFF);
            Thread.Sleep(RetryDelayMs);
        }
        return null;
    }
}
