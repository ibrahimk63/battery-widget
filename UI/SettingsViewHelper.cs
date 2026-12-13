using BatteryWidget.Models;

namespace BatteryWidget.UI;

public sealed record UnifiedDeviceRow(
    string Id,
    string Name,
    string IconGlyph,
    string StatusSummary,
    string PercentText,
    bool IsVisible,
    bool IsConnected);

public sealed record SettingsContextualVisibility(
    bool ShowDesktopOnlyOptions,
    bool ShowTaskbarOnlyOptions,
    bool ShowLowBatteryThreshold);

public sealed record PollIntervalOption(int Seconds, string Label)
{
    public override string ToString() => Label;
}

public static class SettingsViewHelper
{
    public static readonly PollIntervalOption[] PollIntervalOptions =
    [
        new(10, "10 sn"),
        new(20, "20 sn"),
        new(30, "30 sn"),
        new(60, "1 dk (Önerilen)"),
        new(120, "2 dk"),
        new(180, "3 dk"),
        new(300, "5 dk")
    ];

    public static int FindNearestIntervalIndex(int seconds)
    {
        int bestIndex = 0;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < PollIntervalOptions.Length; i++)
        {
            int diff = Math.Abs(PollIntervalOptions[i].Seconds - seconds);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    public static int SecondsForIntervalIndex(int index)
    {
        int clamped = Math.Clamp(index, 0, PollIntervalOptions.Length - 1);
        return PollIntervalOptions[clamped].Seconds;
    }

    public static SettingsContextualVisibility ComputeContextualVisibility(
        bool isDockedToTaskbar,
        bool lowBatteryNotificationsEnabled) =>
        new(
            ShowDesktopOnlyOptions: !isDockedToTaskbar,
            ShowTaskbarOnlyOptions: isDockedToTaskbar,
            ShowLowBatteryThreshold: lowBatteryNotificationsEnabled);

    public static IReadOnlyList<UnifiedDeviceRow> BuildUnifiedDeviceRows(
        IReadOnlyList<DeviceBatteryInfo> allDetected,
        IReadOnlyList<HiddenDeviceEntry> hiddenDevices)
    {
        var hiddenSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in hiddenDevices)
        {
            if (!string.IsNullOrWhiteSpace(h.Id))
                hiddenSet.Add(h.Id);
        }

        var rows = new List<UnifiedDeviceRow>(allDetected.Count + hiddenDevices.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in allDetected)
        {
            if (!seenIds.Add(d.Id))
                continue;

            bool isVisible = !hiddenSet.Contains(d.Id);
            string status = d.IsConnected
                ? (d.IsCharging ? $"{d.ConnectionLabel} • Şarj oluyor" : d.ConnectionLabel)
                : "Uyku / Bağlı değil";
            if (!isVisible)
                status += " • Gizli";

            rows.Add(new UnifiedDeviceRow(
                Id: d.Id,
                Name: d.Name,
                IconGlyph: d.IconGlyph,
                StatusSummary: status,
                PercentText: d.PercentText,
                IsVisible: isVisible,
                IsConnected: d.IsConnected));
        }

        foreach (var h in hiddenDevices)
        {
            if (string.IsNullOrWhiteSpace(h.Id) || !seenIds.Add(h.Id))
                continue;

            string displayName = string.IsNullOrWhiteSpace(h.Name) ? h.Id : h.Name;
            rows.Add(new UnifiedDeviceRow(
                Id: h.Id,
                Name: displayName,
                IconGlyph: "🔋",
                StatusSummary: "Gizli • Şu an bağlı değil",
                PercentText: "--",
                IsVisible: false,
                IsConnected: false));
        }

        return rows
            .OrderByDescending(r => r.IsVisible)
            .ThenByDescending(r => r.IsConnected)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
