using BatteryWidget.Models;
using BatteryWidget.Providers;

namespace BatteryWidget.Services;

public sealed class BatteryMonitorService : IDisposable
{
    private readonly IReadOnlyList<IBatteryProvider> _providers;
    private readonly NotificationService _notificationService;
    private readonly AppSettings _settings;
    private readonly Dictionary<string, (int Percent, string? DisplayLevel, int? VisualFill)> _lastKnownStates =
        new(StringComparer.OrdinalIgnoreCase);
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private List<DeviceBatteryInfo> _rawDevices = [];
    private IReadOnlyList<PollDecisionEntry> _lastPollTrace = [];
    private int _completedPollCount;

    public event EventHandler<IReadOnlyList<DeviceBatteryInfo>>? DevicesUpdated;
    public IReadOnlyList<DeviceBatteryInfo> CurrentDevices { get; private set; } = [];
    public IReadOnlyList<DeviceBatteryInfo> AllDetectedDevices => _rawDevices;
    public IReadOnlyList<PollDecisionEntry> LastPollTrace => _lastPollTrace;

    public BatteryMonitorService(
        IReadOnlyList<IBatteryProvider> providers,
        NotificationService notificationService,
        AppSettings settings)
    {
        _providers = providers;
        _notificationService = notificationService;
        _settings = settings;
    }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var interval = TimeSpan.FromSeconds(Math.Clamp(_settings.PollIntervalSeconds, 10, 300));
        _timer = new PeriodicTimer(interval);
        _ = RunLoopAsync(_cts.Token);
    }

    public void RestartWithNewInterval()
    {
        if (_cts is not null)
            Start();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        _cts?.Dispose();
        _timer = null;
        _cts = null;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        await PollNowAsync(ct);

        while (_timer is not null)
        {
            try
            {
                if (!await _timer.WaitForNextTickAsync(ct))
                    break;
                await PollNowAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task<IReadOnlyList<DeviceBatteryInfo>> PollNowAsync(CancellationToken ct = default)
    {
        if (!await _pollLock.WaitAsync(0, ct))
            return CurrentDevices;

        try
        {
            var hidProviders = _providers.OfType<IHidAwareBatteryProvider>().ToList();
            var nonHidProviders = _providers.Where(p => p is not IHidAwareBatteryProvider).ToList();

            var nonHidTasks = nonHidProviders.Select(async p =>
            {
                try
                {
                    var items = await p.PollDevicesAsync(ct);
                    return items
                        .Select(item => string.IsNullOrWhiteSpace(item.ProviderSource)
                            ? item with { ProviderSource = p.ProviderName }
                            : item)
                        .ToList();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return (IReadOnlyList<DeviceBatteryInfo>)[];
                }
            }).ToList();

            Task<List<DeviceBatteryInfo>> hidTask = hidProviders.Count > 0
                ? Task.Run(async () =>
                {
                    var snapshot = HidBusCoordinator.SnapshotHidDevices();
                    return await HidBusCoordinator.PollHidProvidersSequentiallyAsync(hidProviders, snapshot, ct);
                }, ct)
                : Task.FromResult(new List<DeviceBatteryInfo>());

            await Task.WhenAll([hidTask, .. nonHidTasks]);

            var trace = new List<PollDecisionEntry>();
            var gatedResults = new List<DeviceBatteryInfo>();

            foreach (var raw in hidTask.Result)
            {
                var gated = BatteryConfidenceEngine.ApplyZeroPercentGate(raw, _lastKnownStates, trace);
                if (gated is not null)
                    gatedResults.Add(gated);
            }

            foreach (var t in nonHidTasks)
            {
                foreach (var raw in t.Result)
                {
                    var gated = BatteryConfidenceEngine.ApplyZeroPercentGate(raw, _lastKnownStates, trace);
                    if (gated is not null)
                        gatedResults.Add(gated);
                }
            }

            var merged = gatedResults
                .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(BatteryConfidenceEngine.ComputeCompositeRank).First())
                .ToList();

            DeduplicateByHardwareIdentity(merged);
            BatteryConfidenceEngine.MergeCrossChannelSiblings(merged, trace);
            DeduplicateBluetoothAndXInputGamepads(merged);

            merged = merged
                .Select(ApplyLastKnownState)
                .OrderByDescending(d => d.IsConnected)
                .ThenBy(d => d.Name)
                .ToList();

            foreach (var accepted in merged)
            {
                string outcome = accepted.IsConnected ? "Kabul" : "Uyku";
                string detail = accepted.IsConnected
                    ? $"{accepted.PercentText} (Güven: {BatteryConfidenceEngine.ResolveConfidence(accepted)})"
                    : $"Önceki okuma: {accepted.PercentText}";
                trace.Add(new PollDecisionEntry(
                    accepted.Name,
                    BatteryConfidenceEngine.FormatHardwareKey(accepted),
                    accepted.ProviderSource ?? HidBusCoordinator.ExtractProviderPrefix(accepted.Id),
                    outcome,
                    detail));
            }

            _lastPollTrace = trace;
            _rawDevices = merged;

            var visible = FilterHiddenDevices(merged, _settings.HiddenDevices);
            CurrentDevices = visible;
            _notificationService.Evaluate(visible, _settings);
            DevicesUpdated?.Invoke(this, visible);

            int count = Interlocked.Increment(ref _completedPollCount);
            if (MemoryTrimService.ShouldTrimAfterPoll(count, 20))
                _ = Task.Run(() => MemoryTrimService.TrimWorkingSet(collectManaged: true));

            return visible;
        }
        finally
        {
            _pollLock.Release();
        }
    }

    public void HideDevice(string id, string name)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        if (!_settings.HiddenDevices.Any(h => string.Equals(h.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.HiddenDevices.Add(new HiddenDeviceEntry { Id = id, Name = name });
            _settings.Save();
        }

        RefreshVisibleFromRaw();
    }

    public void UnhideDevice(string id)
    {
        int removed = _settings.HiddenDevices.RemoveAll(h => string.Equals(h.Id, id, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            _settings.Save();
            RefreshVisibleFromRaw();
        }
    }

    public void UnhideAllDevices()
    {
        if (_settings.HiddenDevices.Count > 0)
        {
            _settings.HiddenDevices.Clear();
            _settings.Save();
            RefreshVisibleFromRaw();
        }
    }

    private void RefreshVisibleFromRaw()
    {
        var visible = FilterHiddenDevices(_rawDevices, _settings.HiddenDevices);
        CurrentDevices = visible;
        DevicesUpdated?.Invoke(this, visible);
    }

    public static List<DeviceBatteryInfo> FilterHiddenDevices(
        IEnumerable<DeviceBatteryInfo> devices,
        IReadOnlyCollection<HiddenDeviceEntry> hidden)
    {
        if (hidden.Count == 0)
            return devices.ToList();

        var hiddenIds = hidden.Select(h => h.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return devices.Where(d => !hiddenIds.Contains(d.Id)).ToList();
    }

    public static void DeduplicateByHardwareIdentity(List<DeviceBatteryInfo> devices)
    {
        var kept = new List<DeviceBatteryInfo>(devices.Count);
        var keptMeta = new List<(HashSet<(int Vid, int Pid)> Pairs, string Prefix)>(devices.Count);

        foreach (var item in devices)
        {
            var pairs = HidBusCoordinator.ExtractHardwarePairs(item).ToHashSet();
            if (pairs.Count == 0)
            {
                kept.Add(item);
                keptMeta.Add((pairs, string.Empty));
                continue;
            }

            string prefix = HidBusCoordinator.ExtractProviderPrefix(item.Id);
            int conflictIdx = -1;
            for (int i = 0; i < kept.Count; i++)
            {
                if (!string.Equals(keptMeta[i].Prefix, prefix, StringComparison.OrdinalIgnoreCase) &&
                    keptMeta[i].Pairs.Overlaps(pairs))
                {
                    conflictIdx = i;
                    break;
                }
            }

            if (conflictIdx < 0)
            {
                kept.Add(item);
                keptMeta.Add((pairs, prefix));
            }
            else if (BatteryConfidenceEngine.ComputeCompositeRank(item) >
                     BatteryConfidenceEngine.ComputeCompositeRank(kept[conflictIdx]))
            {
                kept[conflictIdx] = item;
                keptMeta[conflictIdx] = (pairs, prefix);
            }
        }

        if (kept.Count != devices.Count)
        {
            devices.Clear();
            devices.AddRange(kept);
        }
    }

    public static void DeduplicateBluetoothAndXInputGamepads(List<DeviceBatteryInfo> devices)
    {
        int btGamepadsWithPercent = devices.Count(d =>
            d.IsConnected &&
            d.Connection == ConnectionKind.Bluetooth &&
            d.Category == DeviceCategory.Gamepad &&
            d.BatteryPercent >= 0);

        if (btGamepadsWithPercent == 0)
            return;

        int toRemove = btGamepadsWithPercent;
        for (int i = devices.Count - 1; i >= 0 && toRemove > 0; i--)
        {
            var d = devices[i];
            if (d.Id.StartsWith("xbox-pad-", StringComparison.OrdinalIgnoreCase) && d.BatteryPercent < 0)
            {
                devices.RemoveAt(i);
                toRemove--;
            }
        }
    }

    private DeviceBatteryInfo ApplyLastKnownState(DeviceBatteryInfo device)
    {
        if (device.IsConnected && (device.BatteryPercent >= 0 || !string.IsNullOrEmpty(device.DisplayLevelText)))
        {
            BatteryConfidenceEngine.RecordPriorState(device, _lastKnownStates);
            return device;
        }

        if (!device.IsConnected && device.BatteryPercent < 0 && string.IsNullOrEmpty(device.DisplayLevelText))
        {
            var cached = BatteryConfidenceEngine.LookupPriorState(device, _lastKnownStates);
            if (cached.HasValue)
            {
                return device with
                {
                    BatteryPercent = cached.Value.Percent,
                    DisplayLevelText = cached.Value.DisplayLevel,
                    VisualFillPercent = cached.Value.VisualFill,
                    StatusNote = "Uyku"
                };
            }
        }

        return device;
    }

    public void Dispose()
    {
        Stop();
        foreach (var provider in _providers)
        {
            if (provider is IDisposable disposable)
                disposable.Dispose();
        }
        _pollLock.Dispose();
    }
}
