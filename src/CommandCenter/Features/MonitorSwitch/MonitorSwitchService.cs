using CommandCenter.Core;
using CommandCenter.Displays;
using CommandCenter.Settings;

namespace CommandCenter.Features.MonitorSwitch;

/// <summary>Runs monitor profiles and the "return watch" that brings other monitors back to the PC.</summary>
public sealed class MonitorSwitchService : IDisposable
{
    private static readonly TimeSpan ArmTimeout = TimeSpan.FromSeconds(30);

    private readonly DdcService _ddc;
    private readonly ActivityLog _log;
    private readonly HttpCaller _http;
    private readonly Func<AppSettings> _settings;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private CancellationTokenSource? _watchCts;

    public MonitorSwitchService(DdcService ddc, ActivityLog log, HttpCaller http, Func<AppSettings> settings)
    {
        _ddc = ddc;
        _log = log;
        _http = http;
        _settings = settings;
    }

    /// <summary>Raised with a status text while the return watch runs, or null when it stops.</summary>
    public event Action<string?>? WatchStatusChanged;

    public async Task ApplyProfileAsync(string profileId)
    {
        var settings = _settings();
        var profile = settings.MonitorProfiles.FirstOrDefault(p => p.Id == profileId);
        if (profile == null)
        {
            _log.Error($"Monitor profile '{profileId}' not found in settings.");
            return;
        }

        var watch = settings.ReturnWatch;
        if (watch.Enabled && profileId == watch.ThenProfile)
            StopWatch(); // Going back to the PC by hand: no need to watch any more.

        // Back on the PC: Windows may have turned the screens off while the Mac had them, and
        // keyboard/mouse may still be on the Mac, so wake the screens from here. Start first:
        // while the screens are off, the monitors may not answer DDC/CI.
        var wake = profileId == watch.ThenProfile ? DisplayWaker.WakeAsync() : null;

        await _runLock.WaitAsync();
        try
        {
            var failed = 0;
            foreach (var target in profile.Targets)
            {
                var result = await _ddc.SetInputAsync(target.Model, target.Input);
                var what = target.Describe();
                switch (result.Outcome)
                {
                    case SetInputOutcome.Switched: _log.Info($"{what}: switched"); break;
                    case SetInputOutcome.AlreadyActive: _log.Info($"{what}: already active"); break;
                    case SetInputOutcome.NotFound: failed++; _log.Error($"{what}: monitor not found over DDC/CI"); break;
                    default: failed++; _log.Error($"{what}: monitor did not accept the command"); break;
                }
            }

            // Requests run after the switch, e.g. so the Mac can wake the displays it now owns.
            var failedRequests = 0;
            foreach (var request in profile.Requests)
            {
                if (!await _http.SendAsync(request))
                    failedRequests++;
            }

            if (failed == 0 && failedRequests == 0)
                _log.Success($"{profile.Name}: done");
            else if (failed > 0)
                _log.Warning($"{profile.Name}: {failed} of {profile.Targets.Count} monitors failed");
            else
                _log.Warning($"{profile.Name}: monitors switched, {failedRequests} of {profile.Requests.Count} requests failed");
        }
        finally
        {
            _runLock.Release();
        }

        if (watch.Enabled && profileId == watch.AfterProfile)
            StartWatch(watch);

        if (wake != null)
            _log.Info($"Waking the PC displays: {await wake}");
    }

    public void StopWatch()
    {
        var cts = Interlocked.Exchange(ref _watchCts, null);
        if (cts == null)
            return;
        cts.Cancel();
        cts.Dispose();
        WatchStatusChanged?.Invoke(null);
    }

    private void StartWatch(ReturnWatchSettings watch)
    {
        StopWatch();
        var cts = new CancellationTokenSource();
        _watchCts = cts;
        _ = RunWatchAsync(watch, cts);
    }

    private async Task RunWatchAsync(ReturnWatchSettings watch, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var detector = new ReturnDetector(watch.LeaderPcInput);
        var started = DateTime.UtcNow;
        WatchStatusChanged?.Invoke($"Waiting for {watch.LeaderModel} to come back to the PC (press its KVM button)");

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(0.5, watch.PollSeconds)));
            while (await timer.WaitForNextTickAsync(token))
            {
                var reading = await _ddc.ReadInputAsync(watch.LeaderModel);
                if (detector.Observe(reading))
                {
                    _log.Info($"{watch.LeaderModel} is back on the PC. Bringing the other monitors back.");
                    break;
                }

                if (!detector.Armed && DateTime.UtcNow - started > ArmTimeout)
                {
                    _log.Warning($"Return watch stopped: {watch.LeaderModel} never left the PC input.");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _watchCts, null, cts) == cts)
            {
                cts.Dispose();
                WatchStatusChanged?.Invoke(null);
            }
        }

        if (!token.IsCancellationRequested)
            await ApplyProfileAsync(watch.ThenProfile);
    }

    public void Dispose() => StopWatch();
}
