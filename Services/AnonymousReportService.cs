using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BatteryWidget.Models;
using HidSharp;

namespace BatteryWidget.Services;

public sealed record HidCollectionSummary(
    string? UsagePageHex,
    string? UsageHex,
    int MaxIn,
    int MaxOut,
    int MaxFeat,
    List<int> InReportIds,
    List<int> OutReportIds,
    List<int> FeatReportIds);

public sealed record HidDeviceSnapshot(
    int VendorId,
    int ProductId,
    string ProductName,
    int MaxIn,
    int MaxOut,
    int MaxFeat,
    string? UsagePageHex = null,
    string? UsageHex = null,
    IReadOnlyList<int>? InReportIds = null,
    IReadOnlyList<int>? OutReportIds = null,
    IReadOnlyList<int>? FeatReportIds = null);

public sealed record UnknownHidCandidate(
    string Vid,
    string Pid,
    string ProductName,
    int MaxIn,
    int MaxOut,
    int MaxFeat,
    List<HidCollectionSummary>? Collections = null);

public sealed record AnonymousReportPayload(
    string AppVersion,
    string OsPlatform,
    int DetectedDeviceCount,
    List<string> DetectedCategories,
    List<UnknownHidCandidate> UnknownHidCandidates);

/// <summary>
/// Builds strictly PII-free anonymous hardware summaries (unmatched vendor HID VID:PID,
/// report lengths, usage pages, and report IDs) and submits them when the user opts in.
/// </summary>
public static class AnonymousReportService
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(6) };

    public static AnonymousReportPayload BuildPayload(
        IReadOnlyList<DeviceBatteryInfo> activeDevices,
        IEnumerable<HidDeviceSnapshot>? snapshots = null,
        string? appVersion = null,
        IReadOnlyList<HidDeviceProfile>? knownProfiles = null)
    {
        string version = string.IsNullOrWhiteSpace(appVersion)
            ? (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.4.0")
            : appVersion;

        IEnumerable<HidDeviceSnapshot> source = snapshots ?? EnumerateVendorHidSnapshots();
        IReadOnlyList<HidDeviceProfile> profiles = knownProfiles ?? RemoteProfileSyncService.LoadCachedOrEmbeddedDatabase().Profiles;

        var validDetectedDevices = activeDevices
            .Where(HasValidTelemetryReading)
            .ToList();

        var detectedTokens = validDetectedDevices
            .SelectMany(d => new[] { d.Id ?? string.Empty, d.Name ?? string.Empty })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        var unknownCandidates = source
            .Where(s => s.VendorId > 0 && IsRelevantCollection(s))
            .GroupBy(s => (s.VendorId, s.ProductId))
            .Where(g =>
            {
                var firstName = g.First().ProductName;
                if (IsNonBatterySystemDevice(g.Key.VendorId, g.Key.ProductId, firstName))
                    return false;
                if (IsAlreadyDetected(g.Key.VendorId, g.Key.ProductId, firstName, validDetectedDevices, detectedTokens))
                    return false;
                if (IsCoveredBySiblingProfile(g.Key.VendorId, g.Key.ProductId, profiles, validDetectedDevices, detectedTokens))
                    return false;
                return true;
            })
            .Select(g =>
            {
                var best = g
                    .OrderByDescending(x => x.MaxOut)
                    .ThenByDescending(x => x.MaxFeat)
                    .ThenByDescending(x => x.MaxIn)
                    .First();

                var collections = g
                    .Select(s => new HidCollectionSummary(
                        s.UsagePageHex,
                        s.UsageHex,
                        s.MaxIn,
                        s.MaxOut,
                        s.MaxFeat,
                        s.InReportIds?.Take(8).ToList() ?? [],
                        s.OutReportIds?.Take(8).ToList() ?? [],
                        s.FeatReportIds?.Take(8).ToList() ?? []))
                    .GroupBy(c => (c.UsagePageHex, c.UsageHex, c.MaxIn, c.MaxOut, c.MaxFeat))
                    .Select(cg => cg.First())
                    .OrderByDescending(c => IsStatusOrVendorUsagePage(c.UsagePageHex) ? 1 : 0)
                    .ThenByDescending(c => c.MaxOut + c.MaxFeat + c.MaxIn)
                    .Take(6)
                    .ToList();

                return new UnknownHidCandidate(
                    $"0x{g.Key.VendorId:X4}",
                    $"0x{g.Key.ProductId:X4}",
                    SanitizeProductName(best.ProductName),
                    best.MaxIn,
                    best.MaxOut,
                    best.MaxFeat,
                    collections.Count > 0 ? collections : null);
            })
            .OrderBy(c => c.Vid)
            .ThenBy(c => c.Pid)
            .Take(20)
            .ToList();

        var categories = activeDevices
            .Where(d => d.IsConnected)
            .Select(d => d.Category.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c)
            .ToList();

        return new AnonymousReportPayload(
            version,
            "Windows",
            activeDevices.Count(d => d.IsConnected),
            categories,
            unknownCandidates);
    }

    public static bool IsRelevantCollection(HidDeviceSnapshot s)
    {
        if (s.MaxOut >= 8 || s.MaxFeat >= 8)
            return true;

        return s.MaxIn >= 8 && IsStatusOrVendorUsagePage(s.UsagePageHex);
    }

    private static bool IsStatusOrVendorUsagePage(string? usagePageHex)
    {
        if (string.IsNullOrWhiteSpace(usagePageHex))
            return false;

        string clean = usagePageHex.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (!int.TryParse(clean, System.Globalization.NumberStyles.HexNumber, null, out int up))
            return false;

        return up >= 0xFF00 || up is 0x000A or 0x01C0;
    }

    public static string SerializePayloadPretty(AnonymousReportPayload payload) =>
        JsonSerializer.Serialize(payload, PrettyJsonOptions);

    public static string ComputeSignature(AnonymousReportPayload payload)
    {
        var canonical = string.Join("|", payload.UnknownHidCandidates
            .OrderBy(c => c.Vid, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Pid, StringComparer.OrdinalIgnoreCase)
            .Select(c => $"{c.Vid}:{c.Pid}"));

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash);
    }

    public static async Task<(bool Sent, string Message)> SendReportAsync(
        AnonymousReportPayload payload,
        string? endpointUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl) ||
            !Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return (false, "Anonim bildirim sunucusu henüz tanımlı değil.");
        }

        try
        {
            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await SharedHttpClient.PostAsync(uri, content, ct);

            if (resp.IsSuccessStatusCode)
                return (true, "Anonim cihaz bilgisi başarıyla iletildi. Desteğiniz için teşekkürler!");

            return (false, $"Sunucu hatası: {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, $"Gönderilemedi: {ex.Message}");
        }
    }

    public static string NormalizeCandidateKey(string? vid, string? pid)
    {
        string cleanVid = (vid ?? string.Empty).Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        string cleanPid = (pid ?? string.Empty).Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase);

        if (int.TryParse(cleanVid, System.Globalization.NumberStyles.HexNumber, null, out int v) &&
            int.TryParse(cleanPid, System.Globalization.NumberStyles.HexNumber, null, out int p))
        {
            return $"0x{v:X4}:0x{p:X4}";
        }

        return $"{(vid ?? string.Empty).Trim().ToUpperInvariant()}:{(pid ?? string.Empty).Trim().ToUpperInvariant()}";
    }

    public static AnonymousReportPayload FilterUnreportedCandidates(
        AnonymousReportPayload payload,
        IReadOnlyCollection<string>? reportedDeviceIds)
    {
        if (reportedDeviceIds is null || reportedDeviceIds.Count == 0 || payload.UnknownHidCandidates.Count == 0)
            return payload;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in reportedDeviceIds)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            int colon = raw.IndexOf(':');
            if (colon > 0)
                known.Add(NormalizeCandidateKey(raw[..colon], raw[(colon + 1)..]));
            else
                known.Add(raw.Trim());
        }

        var unreported = payload.UnknownHidCandidates
            .Where(c => !known.Contains(NormalizeCandidateKey(c.Vid, c.Pid)))
            .ToList();

        return payload with { UnknownHidCandidates = unreported };
    }

    public static void RecordReportedCandidates(AppSettings settings, IEnumerable<UnknownHidCandidate> candidates)
    {
        settings.ReportedDeviceIds ??= [];
        var existing = new HashSet<string>(settings.ReportedDeviceIds, StringComparer.OrdinalIgnoreCase);

        foreach (var c in candidates)
        {
            string key = NormalizeCandidateKey(c.Vid, c.Pid);
            if (existing.Add(key))
                settings.ReportedDeviceIds.Add(key);
        }
    }

    public static async Task TryAutoReportIfConsentedAsync(
        AppSettings settings,
        IReadOnlyList<DeviceBatteryInfo> activeDevices,
        CancellationToken ct = default)
    {
        if (!settings.EnableAnonymousReporting)
            return;

        string? endpoint = RemoteProfileSyncService.GetActiveReportEndpointUrl();
        if (string.IsNullOrWhiteSpace(endpoint))
            return;

        var rawPayload = BuildPayload(activeDevices);
        var filteredPayload = FilterUnreportedCandidates(rawPayload, settings.ReportedDeviceIds);
        if (filteredPayload.UnknownHidCandidates.Count == 0)
            return;

        string signature = ComputeSignature(filteredPayload);
        bool recentlyReportedSame =
            string.Equals(signature, settings.LastReportedSignature, StringComparison.OrdinalIgnoreCase) &&
            settings.LastReportSentUtc is not null &&
            DateTimeOffset.UtcNow - settings.LastReportSentUtc.Value < TimeSpan.FromDays(7);

        if (recentlyReportedSame)
            return;

        var (sent, _) = await SendReportAsync(filteredPayload, endpoint, ct);
        if (sent)
        {
            RecordReportedCandidates(settings, filteredPayload.UnknownHidCandidates);
            settings.LastReportedSignature = signature;
            settings.LastReportSentUtc = DateTimeOffset.UtcNow;
            settings.Save();
        }
    }

    public static bool HasValidTelemetryReading(DeviceBatteryInfo dev) =>
        dev.BatteryPercent >= 1 ||
        (dev.BatteryPercent == 0 && dev.IsCharging) ||
        !string.IsNullOrEmpty(dev.DisplayLevelText);

    private static bool IsAlreadyDetected(
        int vid,
        int pid,
        string productName,
        IReadOnlyList<DeviceBatteryInfo> activeDevices,
        IReadOnlyList<string> detectedTokens)
    {
        foreach (var dev in activeDevices)
        {
            if (!HasValidTelemetryReading(dev))
                continue;

            if (HidBusCoordinator.ExtractHardwarePairs(dev).Any(p => p.Vid == vid && p.Pid == pid))
                return true;
        }

        string combined = $"{vid:X4}-{pid:X4}";
        string combinedColon = $"{vid:X4}:{pid:X4}";

        foreach (var token in detectedTokens)
        {
            if (token.Contains(combined, StringComparison.OrdinalIgnoreCase) ||
                token.Contains(combinedColon, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(productName) &&
                productName.Length >= 4 &&
                token.Contains(productName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsNonBatterySystemDevice(int vendorId, int productId, string? productName)
    {
        if (vendorId is 0x00FF or 0x048D)
            return true;

        if (vendorId == 0x1532 && productId == 0x006E)
            return true;

        string name = productName ?? string.Empty;

        if (vendorId == 0x30FA &&
            !name.Contains("wireless", StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("2.4g", StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("receiver", StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("dongle", StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(name))
            return false;

        return name.Contains("Virtual Multitouch", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Virtual HID", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("ITE Device", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("MYSTIC LIGHT", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("AURA LED", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("HIDI2C", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("I2C HID", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Precision Touchpad", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("ELAN Touchpad", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Synaptics", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("ASUS AURA", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("GIGABYTE RGB", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("NZXT Hue", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Lighting Node", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("DeathAdder Essential", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCoveredBySiblingProfile(
        int vid,
        int pid,
        IReadOnlyList<HidDeviceProfile> profiles,
        IReadOnlyList<DeviceBatteryInfo> activeDevices,
        IReadOnlyList<string> detectedTokens)
    {
        foreach (var profile in profiles)
        {
            if (profile.ParseVendorId() != vid)
                continue;

            var pids = profile.ParseProductIds();
            if (pids.Count > 0 && !pids.Contains(pid))
                continue;

            if (!string.IsNullOrWhiteSpace(profile.Name) &&
                detectedTokens.Any(t => t.Contains(profile.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            foreach (int siblingPid in pids)
            {
                if (IsAlreadyDetected(vid, siblingPid, string.Empty, activeDevices, detectedTokens))
                    return true;
            }
        }

        return false;
    }

    private static IEnumerable<HidDeviceSnapshot> EnumerateVendorHidSnapshots()
    {
        var list = new List<HidDeviceSnapshot>();
        foreach (var d in DeviceList.Local.GetHidDevices())
        {
            if (d.VendorID <= 0)
                continue;

            int maxIn = d.GetMaxInputReportLength();
            int maxOut = d.GetMaxOutputReportLength();
            int maxFeat = d.GetMaxFeatureReportLength();

            string? usagePageHex = null;
            string? usageHex = null;
            List<int>? inIds = null;
            List<int>? outIds = null;
            List<int>? featIds = null;

            try
            {
                var desc = d.GetReportDescriptor();
                var usages = desc.DeviceItems
                    .SelectMany(di => di.Usages.GetAllValues())
                    .Distinct()
                    .ToList();

                if (usages.Count > 0)
                {
                    uint preferred = usages
                        .OrderByDescending(u =>
                        {
                            int page = (int)(u >> 16);
                            return page >= 0xFF00 ? 2 : (page is 0x000A or 0x01C0 ? 1 : 0);
                        })
                        .First();

                    usagePageHex = $"0x{(preferred >> 16) & 0xFFFF:X4}";
                    usageHex = $"0x{preferred & 0xFFFF:X4}";
                }

                inIds = desc.InputReports.Select(r => (int)r.ReportID).Where(id => id >= 0).Distinct().OrderBy(id => id).Take(8).ToList();
                outIds = desc.OutputReports.Select(r => (int)r.ReportID).Where(id => id >= 0).Distinct().OrderBy(id => id).Take(8).ToList();
                featIds = desc.FeatureReports.Select(r => (int)r.ReportID).Where(id => id >= 0).Distinct().OrderBy(id => id).Take(8).ToList();
            }
            catch
            {
                // Keep descriptor fields null if unreadable
            }

            var snapshotProbe = new HidDeviceSnapshot(
                d.VendorID, d.ProductID, string.Empty, maxIn, maxOut, maxFeat,
                usagePageHex, usageHex, inIds, outIds, featIds);

            if (!IsRelevantCollection(snapshotProbe))
                continue;

            string name = "Bilinmeyen Aygıt";
            try
            {
                var p = d.GetProductName();
                if (!string.IsNullOrWhiteSpace(p))
                    name = p;
            }
            catch { /* ignore */ }

            list.Add(snapshotProbe with { ProductName = name });
        }

        return list;
    }

    private static string SanitizeProductName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Bilinmeyen Aygıt";

        string cleaned = raw.Replace("\r", " ").Replace("\n", " ").Trim();
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }
}
