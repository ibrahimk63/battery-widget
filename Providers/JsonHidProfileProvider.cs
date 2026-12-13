using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BatteryWidget.Models;
using BatteryWidget.Services;
using HidSharp;

namespace BatteryWidget.Providers;

/// <summary>
/// Loads USB/2.4GHz HID device profiles in priority order:
/// 1) User Auto-Learn profiles (%AppData%\BatteryWidget\profiles\*.json)
/// 2) Remote synced / embedded baseline catalog (profiles-db.json)
/// 3) App-local profiles\*.json
/// </summary>
public sealed class JsonHidProfileProvider : IHidAwareBatteryProvider, IDisposable
{
    public readonly record struct ParsedProfileFrame(int Percent, bool IsCharging, bool IsOnline);

    public sealed record PassiveCandidateReading(
        int Pid,
        int Percent,
        bool IsCharging,
        bool IsOnline,
        bool IsFresh,
        DateTimeOffset UpdatedUtc,
        string? ProductName);

    private sealed class PassiveListenerSession : IDisposable
    {
        private readonly HidDevice _device;
        private readonly HidDeviceProfile _profile;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();
        private HidStream? _stream;
        private ParsedProfileFrame? _latestFrame;
        private DateTimeOffset _latestUtc;
        private volatile bool _exited;
        private int _disposed;

        public int VendorId { get; }
        public int ProductId { get; }
        public string? ProductName { get; }
        public string ProfileSignature { get; }
        public ManualResetEventSlim FirstFrameEvent { get; } = new(false);
        public bool IsExited => _exited || Volatile.Read(ref _disposed) != 0;

        public PassiveListenerSession(HidDevice device, HidDeviceProfile profile, string profileSignature)
        {
            _device = device;
            _profile = profile;
            ProfileSignature = profileSignature;
            VendorId = device.VendorID;
            ProductId = device.ProductID;
            ProductName = TryGetProductName(device);

            var thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = $"HidPassive-{VendorId:X4}-{ProductId:X4}"
            };
            thread.Start();
        }

        public bool TryGetReading(out ParsedProfileFrame frame, out DateTimeOffset updatedUtc)
        {
            lock (_lock)
            {
                if (_latestFrame.HasValue)
                {
                    frame = _latestFrame.Value;
                    updatedUtc = _latestUtc;
                    return true;
                }
            }

            frame = default;
            updatedUtc = default;
            return false;
        }

        private void RunLoop()
        {
            try
            {
                if (!_device.TryOpen(out var stream))
                    return;

                lock (_lock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        stream.Dispose();
                        return;
                    }
                    _stream = stream;
                }

                stream.ReadTimeout = 1500;
                int inLen = Math.Max(1, _device.GetMaxInputReportLength());
                var buf = new byte[inLen];

                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        int read = stream.Read(buf, 0, buf.Length);
                        if (read <= 0)
                            continue;

                        var parsed = ParseFrameWithProfile(_profile, buf.AsSpan(0, read));
                        if (parsed.HasValue)
                        {
                            lock (_lock)
                            {
                                _latestFrame = parsed.Value;
                                _latestUtc = DateTimeOffset.UtcNow;
                            }
                            FirstFrameEvent.Set();
                        }
                    }
                    catch (TimeoutException)
                    {
                        // Normal idle wait between 3-5s device heartbeats
                    }
                    catch
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Ignore open/read errors on unplugged device
            }
            finally
            {
                _exited = true;
                try { FirstFrameEvent.Set(); } catch { /* disposed */ }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _cts.Cancel();
            HidStream? streamToClose;
            lock (_lock)
            {
                streamToClose = _stream;
                _stream = null;
            }
            try { streamToClose?.Dispose(); } catch { /* ignore */ }
            try { FirstFrameEvent.Dispose(); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }

    private readonly string[] _profilesDirectories;
    private readonly bool _includeRemoteCatalog;
    private readonly object _profileCacheLock = new();
    private string? _cachedProfileSignature;
    private IReadOnlyList<HidDeviceProfile> _cachedProfiles = [];
    private readonly ConcurrentDictionary<string, PassiveListenerSession> _passiveListeners =
        new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string UserProfilesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BatteryWidget",
        "profiles");

    public string ProviderName => "JSON & Uzak HID Profilleri";

    public JsonHidProfileProvider(string? profilesDirectory = null)
    {
        if (profilesDirectory is not null)
        {
            _profilesDirectories = [profilesDirectory];
            _includeRemoteCatalog = false;
        }
        else
        {
            _profilesDirectories = [UserProfilesDirectory, Path.Combine(AppContext.BaseDirectory, "profiles")];
            _includeRemoteCatalog = true;
        }
    }

    public IReadOnlyList<HidDeviceProfile> LoadProfiles()
    {
        RemoteProfilesDatabase? remoteDb = _includeRemoteCatalog
            ? RemoteProfileSyncService.LoadCachedOrEmbeddedDatabase()
            : null;

        string signature = BuildProfilesSignature(remoteDb);
        lock (_profileCacheLock)
        {
            if (string.Equals(_cachedProfileSignature, signature, StringComparison.Ordinal))
                return _cachedProfiles;
        }

        var list = new List<HidDeviceProfile>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddProfileIfNew(HidDeviceProfile? profile)
        {
            if (profile is null || string.IsNullOrWhiteSpace(profile.Name))
                return;

            var pids = string.Join(",", profile.ProductIdsHex.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            string key = $"{profile.VendorIdHex}:{pids}:{profile.Name}";
            if (seenKeys.Add(key))
                list.Add(profile);
        }

        // 1) User Auto-Learn profiles take highest priority
        if (_profilesDirectories.Length > 0 && Directory.Exists(_profilesDirectories[0]))
        {
            foreach (var file in Directory.EnumerateFiles(_profilesDirectories[0], "*.json"))
            {
                try
                {
                    AddProfileIfNew(JsonSerializer.Deserialize<HidDeviceProfile>(File.ReadAllText(file), JsonOptions));
                }
                catch
                {
                    // Skip invalid profile files
                }
            }
        }

        // 2) Remote synced or embedded baseline profiles-db.json (exact PID profiles before wildcards)
        if (remoteDb is not null)
        {
            foreach (var profile in remoteDb.Profiles.OrderByDescending(p => p.ProductIdsHex.Count > 0))
                AddProfileIfNew(profile);
        }

        // 3) Remaining app-local directories (exact PID profiles before wildcards)
        var localExtras = new List<HidDeviceProfile>();
        for (int i = 1; i < _profilesDirectories.Length; i++)
        {
            string dir = _profilesDirectories[i];
            if (!Directory.Exists(dir))
                continue;

            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<HidDeviceProfile>(File.ReadAllText(file), JsonOptions);
                    if (loaded is not null)
                        localExtras.Add(loaded);
                }
                catch
                {
                    // Skip invalid profile files
                }
            }
        }
        foreach (var profile in localExtras.OrderByDescending(p => p.ProductIdsHex.Count > 0))
            AddProfileIfNew(profile);

        lock (_profileCacheLock)
        {
            _cachedProfileSignature = signature;
            _cachedProfiles = list;
        }

        return list;
    }

    private string BuildProfilesSignature(RemoteProfilesDatabase? remoteDb)
    {
        var sb = new StringBuilder();
        if (remoteDb is not null)
            sb.Append("R:").Append(remoteDb.UpdatedAt).Append(':').Append(remoteDb.Profiles.Count).Append('|');

        for (int i = 0; i < _profilesDirectories.Length; i++)
        {
            string dir = _profilesDirectories[i];
            sb.Append(i).Append('=');
            if (!Directory.Exists(dir))
            {
                sb.Append("missing|");
                continue;
            }

            try
            {
                var files = new DirectoryInfo(dir)
                    .EnumerateFiles("*.json")
                    .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase);
                foreach (var fi in files)
                {
                    sb.Append(fi.Name)
                      .Append(':')
                      .Append(fi.LastWriteTimeUtc.Ticks)
                      .Append(':')
                      .Append(fi.Length)
                      .Append(';');
                }
            }
            catch
            {
                sb.Append("err");
            }
            sb.Append('|');
        }

        return sb.ToString();
    }

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default) =>
        PollDevicesAsync(DeviceList.Local.GetHidDevices().Where(d => d.VendorID > 0).ToList(), cancellationToken);

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
        IReadOnlyList<HidDevice> availableHidDevices,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DeviceBatteryInfo>>(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
                return [];

            var results = new List<DeviceBatteryInfo>();
            var profiles = LoadProfiles();
            if (profiles.Count == 0)
                return results;

            var allHidDevices = availableHidDevices.Where(d => d.VendorID > 0).ToList();
            PrunePassiveListeners(allHidDevices);

            var resolvedPairs = new HashSet<(int Vid, int Pid)>();

            foreach (var profile in profiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool isWildcard = profile.ParseProductIds().Count == 0;
                var candidateHidDevices = isWildcard && resolvedPairs.Count > 0
                    ? allHidDevices.Where(d => !resolvedPairs.Contains((d.VendorID, d.ProductID))).ToList()
                    : allHidDevices;

                var info = profile.ReadPassiveInput
                    ? PollPassiveProfile(profile, candidateHidDevices, cancellationToken)
                    : PollActiveProfile(profile, candidateHidDevices);

                if (info is not null)
                {
                    results.Add(info);
                    if (info.IsConnected && info.BatteryPercent >= 1)
                    {
                        foreach (var pair in HidBusCoordinator.ExtractHardwarePairs(info))
                            resolvedPairs.Add(pair);
                    }
                }
            }

            return results;
        }, cancellationToken);
    }

    private void PrunePassiveListeners(IReadOnlyList<HidDevice> allHidDevices)
    {
        if (_passiveListeners.IsEmpty)
            return;

        var activePaths = new HashSet<string>(allHidDevices.Select(d => d.DevicePath), StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _passiveListeners)
        {
            if (!activePaths.Contains(kv.Key) || kv.Value.IsExited)
            {
                if (_passiveListeners.TryRemove(kv.Key, out var removed))
                    removed.Dispose();
            }
        }
    }

    private DeviceBatteryInfo? PollPassiveProfile(
        HidDeviceProfile profile,
        IReadOnlyList<HidDevice> allHidDevices,
        CancellationToken cancellationToken)
    {
        int vid = profile.ParseVendorId();
        var pids = profile.ParseProductIds();
        var wiredPids = profile.ParseWiredProductIds();

        var devices = allHidDevices
            .Where(d => d.VendorID == vid &&
                        (pids.Count == 0 || pids.Contains(d.ProductID)) &&
                        d.GetMaxInputReportLength() > 0 &&
                        MatchesDescriptor(d, profile))
            .OrderByDescending(d => wiredPids.Contains(d.ProductID))
            .ToList();

        if (devices.Count == 0)
            return null;

        string sig = $"{profile.Name}|{profile.ExpectedReportId}|{profile.BatteryByteIndex}|{profile.LinkStatusByteIndex}";
        var sessions = new List<PassiveListenerSession>(devices.Count);

        foreach (var device in devices)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;

            var session = _passiveListeners.GetOrAdd(
                device.DevicePath,
                _ => new PassiveListenerSession(device, profile, sig));

            if (!string.Equals(session.ProfileSignature, sig, StringComparison.Ordinal) || session.IsExited)
            {
                if (_passiveListeners.TryRemove(device.DevicePath, out var old))
                    old.Dispose();

                session = _passiveListeners.GetOrAdd(
                    device.DevicePath,
                    _ => new PassiveListenerSession(device, profile, sig));
            }

            sessions.Add(session);
        }

        // Wait up to 3.5s on cold start if no session has received an initial heartbeat yet
        if (!sessions.Any(s => s.TryGetReading(out _, out _)) && sessions.Any(s => !s.IsExited))
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(3500);
            while (DateTimeOffset.UtcNow < deadline &&
                   !cancellationToken.IsCancellationRequested &&
                   Volatile.Read(ref _disposed) == 0)
            {
                if (sessions.Any(s => s.TryGetReading(out _, out _)) || sessions.All(s => s.IsExited))
                    break;

                Thread.Sleep(50);
            }
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        int staleSeconds = Math.Max(10, profile.PassiveStaleSeconds);
        var readings = new List<PassiveCandidateReading>();

        foreach (var session in sessions)
        {
            if (!session.TryGetReading(out var frame, out var updatedUtc))
                continue;

            bool isFresh = (now - updatedUtc).TotalSeconds <= staleSeconds;
            readings.Add(new PassiveCandidateReading(
                session.ProductId,
                frame.Percent,
                frame.IsCharging,
                frame.IsOnline,
                isFresh,
                updatedUtc,
                session.ProductName));
        }

        var selected = SelectBestPassiveCandidate(profile, readings);
        if (selected is null)
            return null;

        int canonicalPid = ResolveCanonicalPid(profile, selected.Pid);
        ConnectionKind conn = wiredPids.Contains(selected.Pid)
            ? ConnectionKind.UsbWired
            : ConnectionKind.Wireless24Ghz;

        var claimedPairs = BuildClaimedPairs(profile, vid, selected.Pid);

        if (!selected.IsOnline || !selected.IsFresh)
        {
            return new DeviceBatteryInfo
            {
                Id = $"profile-{vid:X4}-{canonicalPid:X4}",
                Name = ResolveDisplayName(profile, selected.ProductName),
                Category = profile.Category,
                Connection = conn,
                BatteryPercent = -1,
                IsConnected = false,
                StatusNote = "Uyku",
                VendorId = vid,
                ProductId = selected.Pid,
                ClaimedHardwarePairs = claimedPairs
            };
        }

        return new DeviceBatteryInfo
        {
            Id = $"profile-{vid:X4}-{canonicalPid:X4}",
            Name = ResolveDisplayName(profile, selected.ProductName),
            Category = profile.Category,
            Connection = conn,
            BatteryPercent = selected.Percent,
            IsCharging = selected.IsCharging,
            IsConnected = true,
            VendorId = vid,
            ProductId = selected.Pid,
            ClaimedHardwarePairs = claimedPairs
        };
    }

    private static DeviceBatteryInfo? PollActiveProfile(HidDeviceProfile profile, IReadOnlyList<HidDevice> allHidDevices)
    {
        int vid = profile.ParseVendorId();
        var pids = profile.ParseProductIds();
        var wiredPids = profile.ParseWiredProductIds();
        var devices = allHidDevices
            .Where(d => d.VendorID == vid &&
                        (pids.Count == 0 || pids.Contains(d.ProductID)) &&
                        MatchesDescriptor(d, profile))
            .OrderByDescending(d => wiredPids.Contains(d.ProductID))
            .ToList();

        if (devices.Count == 0)
            return null;

        var query = profile.ParseQueryPacket();
        var wakeup = profile.ParseWakeupPacket();
        int readTimeout = Math.Clamp(profile.ReadTimeoutMs, 100, 5000);

        if (profile.MultiCollectionRead && !profile.UseFeatureReport)
            return PollActiveMultiCollection(profile, vid, wiredPids, devices, query, wakeup, readTimeout);

        foreach (var device in devices)
        {
            try
            {
                if (!device.TryOpen(out var stream))
                    continue;

                using (stream)
                {
                    stream.ReadTimeout = readTimeout;
                    stream.WriteTimeout = Math.Min(1000, readTimeout);

                    if (wakeup is not null && device.GetMaxOutputReportLength() > 0)
                    {
                        var wakeBuf = new byte[device.GetMaxOutputReportLength()];
                        Array.Copy(wakeup, wakeBuf, Math.Min(wakeup.Length, wakeBuf.Length));
                        try
                        {
                            stream.Write(wakeBuf, 0, wakeBuf.Length);
                            Thread.Sleep(15);
                        }
                        catch { /* optional wakeup */ }
                    }

                    if (profile.UseFeatureReport && device.GetMaxFeatureReportLength() > 0)
                    {
                        var buf = new byte[device.GetMaxFeatureReportLength()];
                        if (query is not null)
                        {
                            Array.Copy(query, buf, Math.Min(query.Length, buf.Length));
                            profile.ApplyChecksum(buf);
                            try { stream.SetFeature(buf); Thread.Sleep(15); } catch { /* some devices only support GetFeature */ }
                        }
                        else if (profile.ExpectedReportId >= 0)
                        {
                            buf[0] = (byte)profile.ExpectedReportId;
                        }

                        stream.GetFeature(buf);
                        var frame = ParseFrameWithProfile(profile, buf, query ?? ReadOnlySpan<byte>.Empty);
                        if (frame is { IsOnline: true } f)
                        {
                            bool isChg = f.IsCharging;
                            if (TryQuerySecondaryCharging(stream, device, profile, out bool secChg))
                                isChg = secChg;
                            return BuildInfo(profile, vid, device.ProductID, (f.Percent, isChg), TryGetProductName(device), wiredPids);
                        }
                    }
                    else if (device.GetMaxInputReportLength() > 0)
                    {
                        if (query is not null && device.GetMaxOutputReportLength() > 0)
                        {
                            var outBuf = new byte[device.GetMaxOutputReportLength()];
                            Array.Copy(query, outBuf, Math.Min(query.Length, outBuf.Length));
                            profile.ApplyChecksum(outBuf);
                            stream.Write(outBuf, 0, outBuf.Length);
                        }

                        var inBuf = new byte[device.GetMaxInputReportLength()];
                        for (int i = 0; i < 3; i++)
                        {
                            int read = stream.Read(inBuf, 0, inBuf.Length);
                            if (read <= 0)
                                break;

                            var frame = ParseFrameWithProfile(profile, inBuf.AsSpan(0, read), query ?? ReadOnlySpan<byte>.Empty);
                            if (frame.HasValue && !frame.Value.IsOnline)
                                break; // Sleep/offline indicator

                            if (frame is { IsOnline: true } f)
                            {
                                bool isChg = f.IsCharging;
                                if (TryQuerySecondaryCharging(stream, device, profile, out bool secChg))
                                    isChg = secChg;
                                return BuildInfo(profile, vid, device.ProductID, (f.Percent, isChg), TryGetProductName(device), wiredPids);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Try next HID collection
            }
        }

        if (!profile.MultiCollectionRead && !profile.UseFeatureReport && devices.Count > 1 && query is { Length: > 0 })
            return PollActiveMultiCollection(profile, vid, wiredPids, devices, query, wakeup, readTimeout);

        return null;
    }

    private static DeviceBatteryInfo? PollActiveMultiCollection(
        HidDeviceProfile profile,
        int vid,
        HashSet<int> wiredPids,
        List<HidDevice> matchingDevices,
        byte[]? query,
        byte[]? wakeup,
        int readTimeoutMs)
    {
        if (query is null || query.Length == 0)
            return null;

        foreach (var group in matchingDevices.GroupBy(d => d.ProductID))
        {
            var opened = new List<(HidDevice Dev, HidStream Stream)>();
            try
            {
                foreach (var dev in group)
                {
                    if (!dev.TryOpen(out var stream))
                        continue;

                    stream.ReadTimeout = 20;
                    stream.WriteTimeout = Math.Min(500, readTimeoutMs);
                    opened.Add((dev, stream));
                }

                if (opened.Count == 0)
                    continue;

                var outHandles = opened.Where(x => x.Dev.GetMaxOutputReportLength() >= query.Length).ToList();
                var inHandles = opened
                    .Where(x => x.Dev.GetMaxInputReportLength() > 0)
                    .Select(x => (x.Dev, x.Stream, Buf: new byte[x.Dev.GetMaxInputReportLength()]))
                    .ToList();

                if (outHandles.Count == 0 || inHandles.Count == 0)
                    continue;

                if (wakeup is not null)
                {
                    foreach (var (wDev, wStream) in outHandles)
                    {
                        try
                        {
                            var wakeBuf = new byte[wDev.GetMaxOutputReportLength()];
                            Array.Copy(wakeup, wakeBuf, Math.Min(wakeup.Length, wakeBuf.Length));
                            wStream.Write(wakeBuf, 0, wakeBuf.Length);
                            Thread.Sleep(15);
                            break;
                        }
                        catch { /* try next out handle */ }
                    }
                }

                (HidDevice Dev, HidStream Stream)? writerUsed = null;
                foreach (var candidate in outHandles)
                {
                    try
                    {
                        var outBuf = new byte[candidate.Dev.GetMaxOutputReportLength()];
                        Array.Copy(query, outBuf, Math.Min(query.Length, outBuf.Length));
                        profile.ApplyChecksum(outBuf);
                        candidate.Stream.Write(outBuf, 0, outBuf.Length);
                        writerUsed = candidate;
                        break;
                    }
                    catch { /* try next out collection */ }
                }

                if (writerUsed is null)
                    continue;

                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < readTimeoutMs)
                {
                    bool anyRead = false;
                    foreach (var (inDev, inStream, inBuf) in inHandles)
                    {
                        try
                        {
                            int read = inStream.Read(inBuf, 0, inBuf.Length);
                            if (read <= 0)
                                continue;

                            anyRead = true;
                            var frame = ParseFrameWithProfile(profile, inBuf.AsSpan(0, read), query);
                            if (frame.HasValue && !frame.Value.IsOnline)
                                return null;

                            if (frame is { IsOnline: true } f)
                            {
                                bool isChg = f.IsCharging;
                                var chgQuery = profile.ParseChargingQueryPacket();
                                if (chgQuery is { Length: > 0 } && writerUsed.Value.Dev.GetMaxOutputReportLength() >= chgQuery.Length)
                                {
                                    if (TryQuerySecondaryChargingMulti(profile, writerUsed.Value.Dev, writerUsed.Value.Stream, inHandles, chgQuery, Math.Min(1000, readTimeoutMs), out bool secChg))
                                        isChg = secChg;
                                }

                                return BuildInfo(profile, vid, inDev.ProductID, (f.Percent, isChg), TryGetProductName(inDev), wiredPids);
                            }
                        }
                        catch (TimeoutException) { }
                        catch { }
                    }

                    if (!anyRead)
                        Thread.Sleep(10);
                }
            }
            catch
            {
                // Ignore group errors
            }
            finally
            {
                foreach (var (_, s) in opened)
                {
                    try { s.Dispose(); } catch { }
                }
            }
        }

        return null;
    }

    private static bool TryQuerySecondaryCharging(
        HidStream stream,
        HidDevice device,
        HidDeviceProfile profile,
        out bool isCharging)
    {
        isCharging = false;
        var chgQuery = profile.ParseChargingQueryPacket();
        if (chgQuery is null || chgQuery.Length == 0 || device.GetMaxOutputReportLength() < chgQuery.Length || device.GetMaxInputReportLength() <= 0)
            return false;

        try
        {
            var outBuf = new byte[device.GetMaxOutputReportLength()];
            Array.Copy(chgQuery, outBuf, Math.Min(chgQuery.Length, outBuf.Length));
            profile.ApplyChecksum(outBuf);
            stream.Write(outBuf, 0, outBuf.Length);

            var inBuf = new byte[device.GetMaxInputReportLength()];
            for (int i = 0; i < 3; i++)
            {
                int read = stream.Read(inBuf, 0, inBuf.Length);
                if (read <= 0)
                    break;

                var parsedChg = ParseChargingReplyWithProfile(profile, inBuf.AsSpan(0, read));
                if (parsedChg.HasValue)
                {
                    isCharging = parsedChg.Value;
                    return true;
                }
            }
        }
        catch
        {
            // Optional secondary charging query
        }

        return false;
    }

    private static bool TryQuerySecondaryChargingMulti(
        HidDeviceProfile profile,
        HidDevice writerDev,
        HidStream writerStream,
        List<(HidDevice Dev, HidStream Stream, byte[] Buf)> inHandles,
        byte[] chgQuery,
        int timeoutMs,
        out bool isCharging)
    {
        isCharging = false;
        try
        {
            var outBuf = new byte[writerDev.GetMaxOutputReportLength()];
            Array.Copy(chgQuery, outBuf, Math.Min(chgQuery.Length, outBuf.Length));
            profile.ApplyChecksum(outBuf);
            writerStream.Write(outBuf, 0, outBuf.Length);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                bool anyRead = false;
                foreach (var (_, inStream, inBuf) in inHandles)
                {
                    try
                    {
                        int read = inStream.Read(inBuf, 0, inBuf.Length);
                        if (read <= 0)
                            continue;

                        anyRead = true;
                        var parsedChg = ParseChargingReplyWithProfile(profile, inBuf.AsSpan(0, read));
                        if (parsedChg.HasValue)
                        {
                            isCharging = parsedChg.Value;
                            return true;
                        }
                    }
                    catch (TimeoutException) { }
                    catch { }
                }

                if (!anyRead)
                    Thread.Sleep(10);
            }
        }
        catch { }

        return false;
    }

    private static bool MatchesDescriptor(HidDevice device, HidDeviceProfile profile)
    {
        int? targetUsagePage = profile.ParseUsagePage();
        int? targetUsage = profile.ParseUsage();
        bool checkInputReportId = profile.ReadPassiveInput && profile.ExpectedReportId >= 0;
        if (!targetUsagePage.HasValue && !targetUsage.HasValue && !checkInputReportId)
            return true;

        try
        {
            var desc = device.GetReportDescriptor();
            if (targetUsagePage.HasValue && targetUsage.HasValue)
            {
                bool hasExactUsage = desc.DeviceItems.Any(di =>
                    di.Usages.GetAllValues().Any(u =>
                        (int)(u >> 16) == targetUsagePage.Value &&
                        (int)(u & 0xFFFF) == targetUsage.Value));
                if (!hasExactUsage)
                    return false;
            }
            else if (targetUsagePage.HasValue)
            {
                bool hasUsagePage = desc.DeviceItems.Any(di =>
                    di.Usages.GetAllValues().Any(u => (int)(u >> 16) == targetUsagePage.Value));
                if (!hasUsagePage)
                    return false;
            }
            else if (targetUsage.HasValue)
            {
                bool hasUsage = desc.DeviceItems.Any(di =>
                    di.Usages.GetAllValues().Any(u => (int)(u & 0xFFFF) == targetUsage.Value));
                if (!hasUsage)
                    return false;
            }

            if (checkInputReportId && !desc.InputReports.Any(r => r.ReportID == profile.ExpectedReportId))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ResolveCanonicalPid(HidDeviceProfile profile, int devicePid)
    {
        if (!profile.MergeProductIds || profile.ProductIdsHex.Count == 0)
            return devicePid;

        try
        {
            string clean = profile.ProductIdsHex[0].Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase);
            return Convert.ToInt32(clean, 16);
        }
        catch
        {
            return devicePid;
        }
    }

    private static string ResolveDisplayName(HidDeviceProfile profile, string? deviceProductName)
    {
        if (!string.IsNullOrWhiteSpace(deviceProductName) && profile.ProductIdsHex.Count == 0)
            return deviceProductName.Trim();

        return profile.Name;
    }

    private static IReadOnlyList<(int Vid, int Pid)>? BuildClaimedPairs(HidDeviceProfile profile, int vid, int pid)
    {
        var allPids = profile.ParseProductIds();
        if (allPids.Count <= 1)
            return null;

        return allPids.Select(p => (vid, p)).Append((vid, pid)).Distinct().ToList();
    }

    private static DeviceBatteryInfo BuildInfo(
        HidDeviceProfile profile,
        int vid,
        int pid,
        (int Percent, bool IsCharging) parsed,
        string? deviceProductName,
        HashSet<int> wiredPids)
    {
        int canonicalPid = ResolveCanonicalPid(profile, pid);
        return new DeviceBatteryInfo
        {
            Id = $"profile-{vid:X4}-{canonicalPid:X4}",
            Name = ResolveDisplayName(profile, deviceProductName),
            Category = profile.Category,
            Connection = wiredPids.Contains(pid) ? ConnectionKind.UsbWired : ConnectionKind.Wireless24Ghz,
            BatteryPercent = parsed.Percent,
            IsCharging = parsed.IsCharging,
            IsConnected = true,
            VendorId = vid,
            ProductId = pid,
            ClaimedHardwarePairs = BuildClaimedPairs(profile, vid, pid)
        };
    }

    public static PassiveCandidateReading? SelectBestPassiveCandidate(
        HidDeviceProfile profile,
        IReadOnlyList<PassiveCandidateReading> candidates)
    {
        if (candidates.Count == 0)
            return null;

        var wiredPids = profile.ParseWiredProductIds();
        return candidates
            .OrderByDescending(c => c.IsOnline && c.IsFresh)
            .ThenByDescending(c => wiredPids.Contains(c.Pid))
            .ThenByDescending(c => c.IsFresh)
            .ThenByDescending(c => c.UpdatedUtc)
            .First();
    }

    public static bool IsEchoFrame(ReadOnlySpan<byte> response, ReadOnlySpan<byte> query)
    {
        if (query.IsEmpty || response.Length < query.Length)
            return false;

        if (!response[..query.Length].SequenceEqual(query))
            return false;

        for (int i = query.Length; i < response.Length; i++)
        {
            if (response[i] != 0)
                return false;
        }

        return true;
    }

    public static ParsedProfileFrame? ParseFrameWithProfile(HidDeviceProfile profile, ReadOnlySpan<byte> data) =>
        ParseFrameWithProfile(profile, data, ReadOnlySpan<byte>.Empty);

    public static ParsedProfileFrame? ParseFrameWithProfile(
        HidDeviceProfile profile,
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> sentQuery)
    {
        if (profile.ExpectedReportId >= 0 && (data.Length == 0 || data[0] != profile.ExpectedReportId))
            return null;

        if (profile.SleepByteIndex.HasValue &&
            profile.SleepByteIndex.Value >= 0 &&
            profile.SleepByteIndex.Value < data.Length &&
            data[profile.SleepByteIndex.Value] == (byte)profile.SleepByteValue)
        {
            return new ParsedProfileFrame(0, false, false);
        }

        foreach (var (idx, expected) in profile.ParseResponseMatchBytes())
        {
            if (idx < 0 || idx >= data.Length || data[idx] != expected)
                return null;
        }

        if (profile.RejectEcho && !sentQuery.IsEmpty && IsEchoFrame(data, sentQuery))
            return null;

        if (profile.BatteryByteIndex < 0 || profile.BatteryByteIndex >= data.Length)
            return null;

        bool isOnline = true;
        if (profile.LinkStatusByteIndex.HasValue)
        {
            int linkIdx = profile.LinkStatusByteIndex.Value;
            if (linkIdx < 0 || linkIdx >= data.Length)
                return null;
            isOnline = data[linkIdx] == profile.LinkStatusOnlineValue;
        }

        int mask = profile.BatteryMask <= 0 ? 0xFF : profile.BatteryMask;
        int raw = data[profile.BatteryByteIndex] & mask;
        int max = Math.Max(1, profile.MaxBatteryValue);
        int percent = Math.Clamp((int)Math.Round(raw * 100.0 / max), 0, 100);

        if (raw == 0 &&
            profile.VoltageHighByteIndex.HasValue &&
            profile.VoltageLowByteIndex.HasValue &&
            profile.VoltageHighByteIndex.Value >= 0 &&
            profile.VoltageLowByteIndex.Value >= 0 &&
            profile.VoltageHighByteIndex.Value < data.Length &&
            profile.VoltageLowByteIndex.Value < data.Length)
        {
            int mv = (data[profile.VoltageHighByteIndex.Value] << 8) | data[profile.VoltageLowByteIndex.Value];
            if (mv is >= 3200 and <= 4350)
                percent = Math.Clamp((int)Math.Round((mv - 3300) * 100.0 / 900.0), 1, 100);
        }

        bool isCharging = false;
        if (profile.ChargingByteIndex.HasValue &&
            profile.ChargingByteIndex.Value >= 0 &&
            profile.ChargingByteIndex.Value < data.Length)
        {
            byte chgVal = data[profile.ChargingByteIndex.Value];
            if (profile.ChargingTrueValues is { Count: > 0 })
                isCharging = profile.ChargingTrueValues.Contains(chgVal);
            else
                isCharging = profile.ChargingEqualsValue.HasValue
                    ? chgVal == profile.ChargingEqualsValue.Value
                    : (chgVal & profile.ChargingMask) != 0;
        }

        if (percent == 0 && !isCharging && !profile.LinkStatusByteIndex.HasValue && !profile.ReadPassiveInput)
            return null;

        return new ParsedProfileFrame(percent, isCharging, isOnline);
    }

    public static bool? ParseChargingReplyWithProfile(HidDeviceProfile profile, ReadOnlySpan<byte> data)
    {
        int expectedRid = profile.ChargingResponseReportId ?? profile.ExpectedReportId;
        if (expectedRid >= 0 && (data.Length == 0 || data[0] != expectedRid))
            return null;

        foreach (var (idx, expected) in profile.ParseChargingResponseMatchBytes())
        {
            if (idx < 0 || idx >= data.Length || data[idx] != expected)
                return null;
        }

        int? chgIdx = profile.ChargingResponseByteIndex ?? profile.ChargingByteIndex;
        if (!chgIdx.HasValue || chgIdx.Value < 0 || chgIdx.Value >= data.Length)
            return null;

        byte val = data[chgIdx.Value];
        if (profile.ChargingTrueValues is { Count: > 0 })
            return profile.ChargingTrueValues.Contains(val);

        if (profile.ChargingEqualsValue.HasValue)
            return val == profile.ChargingEqualsValue.Value;

        return (val & profile.ChargingMask) != 0;
    }

    public static (int Percent, bool IsCharging)? ParseWithProfile(HidDeviceProfile profile, ReadOnlySpan<byte> data)
    {
        var frame = ParseFrameWithProfile(profile, data);
        return frame is { IsOnline: true } f ? (f.Percent, f.IsCharging) : null;
    }

    private static string? TryGetProductName(HidDevice device)
    {
        try { return device.GetProductName(); }
        catch { return null; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var key in _passiveListeners.Keys.ToList())
        {
            if (_passiveListeners.TryRemove(key, out var session))
                session.Dispose();
        }
    }
}
