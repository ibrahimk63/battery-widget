using System.Text;
using System.Text.RegularExpressions;
using BatteryWidget.Models;

namespace BatteryWidget.Services;

public sealed record PollDecisionEntry(
    string DeviceName,
    string HardwareKey,
    string Provider,
    string Outcome,
    string Detail);

/// <summary>
/// Central confidence arbiter, bogus-0% gate, and cross-channel device merger.
/// Ensures sleeping/unverified 0% readings never block fallback providers or appear as fake 0% cards,
/// and merges sibling representations (2.4G dongle + USB charging cable + Windows OS Battery) cleanly.
/// </summary>
public static partial class BatteryConfidenceEngine
{
    [GeneratedRegex(@"\((?:0x)?[0-9A-Fa-f]{4}[:\-](?:0x)?[0-9A-Fa-f]{4}\)", RegexOptions.Compiled)]
    private static partial Regex TrailingVidPidParenRegex();

    private static readonly HashSet<string> TransportTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "wireless", "24ghz", "24g", "receiver", "dongle", "usb", "wired",
        "gaming", "adapter", "hid", "le", "stereo", "handsfree", "hands", "free", "ag", "audio"
    };

    private static readonly HashSet<string> GenericModelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "mouse", "keyboard", "headset", "gamepad", "controller",
        "bluetoothcihazi", "bluetoothlecihazi", "hidcihazi", "kablosuzcihaz",
        "kablosuzfare", "8kkablosuzfare", "8kfare", "kablosuz"
    };

    public static int ResolveConfidence(DeviceBatteryInfo device)
    {
        if (!device.IsConnected)
            return 20;

        if (device.ConfidenceScore > 0)
            return device.ConfidenceScore;

        string id = device.Id ?? string.Empty;
        string prefix = HidBusCoordinator.ExtractProviderPrefix(id);

        return prefix switch
        {
            "hyperx" or "logi" or "razer" or "steelseries" or "atk" or "darmoshark" => 100,
            "profile" => 92,
            "corsair" or "asus" or "roccat" or "vgn" or "wlmouse" or "sony" => 90,
            "fp" => id.StartsWith("fp-rapoo8k-", StringComparison.OrdinalIgnoreCase) ? 82 : 60,
            "compx" or "pulsar" or "ajazz" or "evision" or "hechi" or "yjx" => 80,
            "bt" => 76,
            "win" => 72,
            "hid" => 60,
            "xbox" => device.BatteryPercent >= 0 ? 78 : 50,
            _ => 55
        };
    }

    public static int ComputeCompositeRank(DeviceBatteryInfo device)
    {
        int connectedScore = device.IsConnected ? 1000 : 0;
        int chargingScore = device.IsCharging ? 150 : 0;
        int readingScore = device.BatteryPercent >= 1
            ? 200
            : (device.EffectiveRingPercent >= 0 ? 100 : 0);

        return connectedScore + chargingScore + readingScore + ResolveConfidence(device);
    }

    public static string FormatHardwareKey(DeviceBatteryInfo d)
    {
        if (d.VendorId is > 0 && d.ProductId is >= 0)
            return $"0x{d.VendorId.Value:X4}:0x{d.ProductId.Value:X4}";
        if (!string.IsNullOrWhiteSpace(d.ContainerId))
            return $"cid:{d.ContainerId}";
        return d.Id;
    }

    public static DeviceBatteryInfo? ApplyZeroPercentGate(
        DeviceBatteryInfo candidate,
        IReadOnlyDictionary<string, (int Percent, string? DisplayLevel, int? VisualFill)> lastKnownStates,
        List<PollDecisionEntry>? trace = null)
    {
        string providerName = candidate.ProviderSource ?? HidBusCoordinator.ExtractProviderPrefix(candidate.Id);
        string hwKey = FormatHardwareKey(candidate);

        if (!candidate.IsConnected ||
            candidate.BatteryPercent != 0 ||
            candidate.IsCharging ||
            !string.IsNullOrEmpty(candidate.DisplayLevelText))
        {
            return candidate;
        }

        var prior = LookupPriorState(candidate, lastKnownStates);
        if (prior is { Percent: >= 1 and <= 5 })
        {
            trace?.Add(new PollDecisionEntry(
                candidate.Name, hwKey, providerName, "Kabul (%0)",
                $"Önceki seviye %{prior.Value.Percent} idi; kademeli tükenme doğrulandı."));
            return candidate;
        }

        if (prior is { Percent: > 5 } || !string.IsNullOrEmpty(prior?.DisplayLevel))
        {
            trace?.Add(new PollDecisionEntry(
                candidate.Name, hwKey, providerName, "Uyku",
                $"Şarjsız %0 okuma önceki %{prior!.Value.Percent} değerine göre uyku durumuna çevrildi."));
            return candidate with
            {
                IsConnected = false,
                BatteryPercent = prior.Value.Percent,
                DisplayLevelText = prior.Value.DisplayLevel,
                VisualFillPercent = prior.Value.VisualFill,
                StatusNote = "Uyku"
            };
        }

        trace?.Add(new PollDecisionEntry(
            candidate.Name, hwKey, providerName, "Sahte %0 Reddedildi",
            "İlk taramada şarjsız %0 okuma geldi; sahte kartı önlemek için elendi."));
        return null;
    }

    public static (int Percent, string? DisplayLevel, int? VisualFill)? LookupPriorState(
        DeviceBatteryInfo device,
        IReadOnlyDictionary<string, (int Percent, string? DisplayLevel, int? VisualFill)> lastKnownStates)
    {
        if (!string.IsNullOrWhiteSpace(device.Id) && lastKnownStates.TryGetValue(device.Id, out var byId))
            return byId;

        if (device.VendorId is > 0 && device.ProductId is >= 0 &&
            lastKnownStates.TryGetValue($"hw:{device.VendorId.Value:X4}:{device.ProductId.Value:X4}", out var byHw))
            return byHw;

        if (!string.IsNullOrWhiteSpace(device.ContainerId) &&
            lastKnownStates.TryGetValue($"cid:{device.ContainerId}", out var byCid))
            return byCid;

        return null;
    }

    public static void RecordPriorState(
        DeviceBatteryInfo device,
        IDictionary<string, (int Percent, string? DisplayLevel, int? VisualFill)> lastKnownStates)
    {
        var state = (device.BatteryPercent, device.DisplayLevelText, device.VisualFillPercent);

        if (!string.IsNullOrWhiteSpace(device.Id))
            lastKnownStates[device.Id] = state;

        if (device.VendorId is > 0 && device.ProductId is >= 0)
            lastKnownStates[$"hw:{device.VendorId.Value:X4}:{device.ProductId.Value:X4}"] = state;

        if (!string.IsNullOrWhiteSpace(device.ContainerId))
            lastKnownStates[$"cid:{device.ContainerId}"] = state;
    }

    public static string NormalizeModelIdentity(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return string.Empty;

        string stripped = TrailingVidPidParenRegex().Replace(rawName, " ");
        stripped = stripped.Replace("2.4 GHz", " ", StringComparison.OrdinalIgnoreCase)
                           .Replace("2.4GHz", " ", StringComparison.OrdinalIgnoreCase)
                           .Replace("2.4G", " ", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder(stripped.Length);
        var tokens = stripped.Split([' ', '-', '_', '/', '.', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            string cleanToken = KeepAlphanumericLower(token);
            if (cleanToken.Length == 0 || TransportTokens.Contains(cleanToken))
                continue;
            sb.Append(cleanToken);
        }

        string normalized = sb.ToString();
        if (normalized.Length < 5 || GenericModelNames.Contains(normalized))
            return string.Empty;

        return normalized;
    }

    private static string KeepAlphanumericLower(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static void MergeCrossChannelSiblings(
        List<DeviceBatteryInfo> devices,
        List<PollDecisionEntry>? trace = null)
    {
        if (devices.Count <= 1)
            return;

        var kept = new List<DeviceBatteryInfo>(devices.Count);
        var keptMeta = new List<(string Prefix, string? ContainerId, int? Vid, string ModelKey)>(devices.Count);

        foreach (var item in devices)
        {
            string prefix = HidBusCoordinator.ExtractProviderPrefix(item.Id);
            string modelKey = NormalizeModelIdentity(item.Name);

            int matchIdx = -1;
            for (int i = 0; i < kept.Count; i++)
            {
                var meta = keptMeta[i];
                if (string.Equals(meta.Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool sameContainer = !string.IsNullOrWhiteSpace(item.ContainerId) &&
                                     !string.IsNullOrWhiteSpace(meta.ContainerId) &&
                                     string.Equals(item.ContainerId, meta.ContainerId, StringComparison.OrdinalIgnoreCase);

                bool sameVendorModel = item.VendorId is > 0 &&
                                       meta.Vid is > 0 &&
                                       item.VendorId == meta.Vid &&
                                       !string.IsNullOrEmpty(modelKey) &&
                                       string.Equals(modelKey, meta.ModelKey, StringComparison.Ordinal);

                if (sameContainer || sameVendorModel)
                {
                    matchIdx = i;
                    break;
                }
            }

            if (matchIdx < 0)
            {
                kept.Add(item);
                keptMeta.Add((prefix, item.ContainerId, item.VendorId, modelKey));
                continue;
            }

            var existing = kept[matchIdx];
            bool itemWins = ComputeCompositeRank(item) > ComputeCompositeRank(existing);
            var winner = itemWins ? item : existing;
            var loser = itemWins ? existing : item;

            var mergedPairs = HidBusCoordinator.ExtractHardwarePairs(winner)
                .Concat(HidBusCoordinator.ExtractHardwarePairs(loser))
                .Distinct()
                .ToList();

            var combinedWinner = winner with
            {
                ContainerId = !string.IsNullOrWhiteSpace(winner.ContainerId) ? winner.ContainerId : loser.ContainerId,
                ClaimedHardwarePairs = mergedPairs.Count > 0 ? mergedPairs : winner.ClaimedHardwarePairs
            };

            kept[matchIdx] = combinedWinner;
            keptMeta[matchIdx] = (
                HidBusCoordinator.ExtractProviderPrefix(combinedWinner.Id),
                combinedWinner.ContainerId,
                combinedWinner.VendorId,
                NormalizeModelIdentity(combinedWinner.Name));

            trace?.Add(new PollDecisionEntry(
                loser.Name,
                FormatHardwareKey(loser),
                loser.ProviderSource ?? HidBusCoordinator.ExtractProviderPrefix(loser.Id),
                "Birleştirildi",
                $"'{winner.Name}' ({winner.ProviderSource ?? winner.Id}) ile tek kartta birleştirildi."));
        }

        if (kept.Count != devices.Count)
        {
            devices.Clear();
            devices.AddRange(kept);
        }
    }
}
