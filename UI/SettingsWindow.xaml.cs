using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BatteryWidget.Models;
using BatteryWidget.Providers;
using BatteryWidget.Services;

namespace BatteryWidget.UI;

public partial class SettingsWindow : Window
{
    private sealed record ProfileFileDisplay(string FileName, string FullPath);

    private const string GitHubNewIssueUrl =
        "https://github.com/ibrahimk63/battery-widget/issues/new?title=Desteklenmeyen+Cihaz+Raporu&body=Cihaz+Marka%2FModeli%3A+%0A%0ATan%C4%B1lama+Raporu+%28Ctrl%2BV+ile+a%C5%9Fa%C4%9F%C4%B1ya+yap%C4%B1%C5%9Ft%C4%B1r%C4%B1n%29%3A%0A%60%60%60text%0A%0A%60%60%60";

    private readonly AppSettings _settings;
    private readonly BatteryMonitorService _monitorService;
    private readonly Action _onSaved;
    private readonly Func<UpdateCheckResult, IProgress<double>?, CancellationToken, Task<(bool Started, string Message)>>? _applyUpdateAsync;
    private readonly Action? _onResetWidgetPosition;
    private UpdateCheckResult? _updateInfo;
    private IReadOnlyList<LearnedCandidate> _currentCandidates = [];
    private bool _isInitializing = true;
    private bool _learnDevicesLoaded;

    public SettingsWindow(
        AppSettings settings,
        BatteryMonitorService monitorService,
        Action onSaved,
        UpdateCheckResult? updateInfo = null,
        Func<UpdateCheckResult, IProgress<double>?, CancellationToken, Task<(bool Started, string Message)>>? applyUpdateAsync = null,
        Action? onResetWidgetPosition = null)
    {
        InitializeComponent();

        bool isLight = FluentThemeManager.IsWindowsAppsLightTheme();
        FluentThemeManager.ApplySettingsTheme(Resources, isLight);
        SourceInitialized += (_, _) => FluentThemeManager.ApplyWindowTitleBarTheme(this, isLight);

        _settings = settings;
        _monitorService = monitorService;
        _onSaved = onSaved;
        _updateInfo = updateInfo;
        _applyUpdateAsync = applyUpdateAsync;
        _onResetWidgetPosition = onResetWidgetPosition;

        VersionText.Text = $"v{UpdateCheckService.GetCurrentVersion()}";
        IntervalCombo.ItemsSource = SettingsViewHelper.PollIntervalOptions;

        PopulateInitialValues();
        RefreshUpdateUi();
        UpdateSyncStatusText();
        LoadDeviceManagementLists();
        ApplyContextualVisibility();

        _isInitializing = false;
    }

    private void PopulateInitialValues()
    {
        if (_settings.IsDockedToTaskbar)
            ModeTaskbarRadio.IsChecked = true;
        else
            ModeDesktopRadio.IsChecked = true;

        AlwaysOnTopToggle.IsChecked = _settings.AlwaysOnTop;
        OpacitySlider.Value = Math.Clamp(_settings.Opacity, 0.4, 1.0);
        SelectTaskbarThemeOption(_settings.TaskbarThemeMode);

        StartWithWindowsToggle.IsChecked = _settings.StartWithWindows;
        LowBatteryNotifToggle.IsChecked = _settings.EnableLowBatteryNotifications;
        ThresholdSlider.Value = Math.Clamp(_settings.LowBatteryThreshold, 5, 40);
        IntervalCombo.SelectedIndex = SettingsViewHelper.FindNearestIntervalIndex(_settings.PollIntervalSeconds);

        AutoAppUpdateToggle.IsChecked = _settings.EnableAutoAppUpdate;
        RemoteSyncToggle.IsChecked = _settings.EnableRemoteProfileSync;
        AnonymousReportToggle.IsChecked = _settings.EnableAnonymousReporting;

        UpdateSliderLabels();
    }

    private void UpdateSliderLabels()
    {
        ThresholdValueText.Text = $"%{(int)ThresholdSlider.Value}";
        OpacityValueText.Text = $"%{(int)Math.Round(OpacitySlider.Value * 100)}";
    }

    private void ApplyContextualVisibility()
    {
        var vis = SettingsViewHelper.ComputeContextualVisibility(
            isDockedToTaskbar: ModeTaskbarRadio.IsChecked == true,
            lowBatteryNotificationsEnabled: LowBatteryNotifToggle.IsChecked == true);

        DesktopAlwaysOnTopRow.Visibility = vis.ShowDesktopOnlyOptions ? Visibility.Visible : Visibility.Collapsed;
        DesktopOpacityRow.Visibility = vis.ShowDesktopOnlyOptions ? Visibility.Visible : Visibility.Collapsed;
        TaskbarThemeRow.Visibility = vis.ShowTaskbarOnlyOptions ? Visibility.Visible : Visibility.Collapsed;
        LowBatteryThresholdRow.Visibility = vis.ShowLowBatteryThreshold ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PersistLiveSettings()
    {
        if (_isInitializing)
            return;

        _settings.IsDockedToTaskbar = ModeTaskbarRadio.IsChecked == true;
        _settings.AlwaysOnTop = AlwaysOnTopToggle.IsChecked == true;
        _settings.Opacity = Math.Round(OpacitySlider.Value, 2);
        _settings.TaskbarThemeMode = (TaskbarThemeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";

        _settings.StartWithWindows = StartWithWindowsToggle.IsChecked == true;
        _settings.EnableLowBatteryNotifications = LowBatteryNotifToggle.IsChecked == true;
        _settings.LowBatteryThreshold = (int)ThresholdSlider.Value;
        _settings.PollIntervalSeconds = SettingsViewHelper.SecondsForIntervalIndex(IntervalCombo.SelectedIndex);

        _settings.EnableAutoAppUpdate = AutoAppUpdateToggle.IsChecked == true;
        _settings.EnableRemoteProfileSync = RemoteSyncToggle.IsChecked == true;
        _settings.EnableAnonymousReporting = AnonymousReportToggle.IsChecked == true;

        _onSaved();
    }

    private void NavSection_Checked(object sender, RoutedEventArgs e)
    {
        if (GeneralSection is null || DevicesSection is null || AdvancedSection is null)
            return;

        GeneralSection.Visibility = NavGeneralRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DevicesSection.Visibility = NavDevicesRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AdvancedSection.Visibility = NavAdvancedRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DisplayMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
            return;

        ApplyContextualVisibility();
        PersistLiveSettings();
    }

    private void LiveGeneralSetting_Changed(object sender, RoutedEventArgs e) => PersistLiveSettings();

    private void LowBatteryNotifToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
            return;

        ApplyContextualVisibility();
        PersistLiveSettings();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing)
            return;

        UpdateSliderLabels();
        if (Math.Abs(e.NewValue - e.OldValue) >= 0.01)
            PersistLiveSettings();
    }

    private void ThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing)
            return;

        UpdateSliderLabels();
        if (Math.Abs(e.NewValue - e.OldValue) >= 1.0)
            PersistLiveSettings();
    }

    private void TaskbarThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        PersistLiveSettings();

    private void IntervalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        PersistLiveSettings();

    private void LiveAdvancedSetting_Changed(object sender, RoutedEventArgs e) =>
        PersistLiveSettings();

    private void SelectTaskbarThemeOption(string? mode)
    {
        string normalized = string.IsNullOrWhiteSpace(mode) ? "Auto" : mode.Trim();
        foreach (var item in TaskbarThemeCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
            {
                TaskbarThemeCombo.SelectedItem = item;
                return;
            }
        }
        TaskbarThemeCombo.SelectedIndex = 0;
    }

    private void LoadDeviceManagementLists()
    {
        var rows = SettingsViewHelper.BuildUnifiedDeviceRows(
            _monitorService.AllDetectedDevices,
            _settings.HiddenDevices);

        UnifiedDevicesItems.ItemsSource = rows;
        EmptyDevicesText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DevicesCountText.Text = rows.Count.ToString();
        UnhideAllBtn.Visibility = _settings.HiddenDevices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var profiles = new List<ProfileFileDisplay>();
        string dir = JsonHidProfileProvider.UserProfilesDirectory;
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
                profiles.Add(new ProfileFileDisplay(Path.GetFileName(file), file));
        }

        SavedProfilesItems.ItemsSource = profiles;
        ManualProfilesCard.Visibility = profiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DeviceVisibilityToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: UnifiedDeviceRow row })
            return;

        if (row.IsVisible)
        {
            _monitorService.HideDevice(row.Id, row.Name);
            ManageStatusText.Text = $"{row.Name} widget'tan gizlendi.";
        }
        else
        {
            _monitorService.UnhideDevice(row.Id);
            ManageStatusText.Text = $"{row.Name} widget'ta gösteriliyor.";
        }

        LoadDeviceManagementLists();
    }

    private async void RefreshActiveDevices_Click(object sender, RoutedEventArgs e)
    {
        RefreshActiveBtn.IsEnabled = false;
        ManageStatusText.Text = "Cihazlar yenileniyor...";
        try
        {
            await _monitorService.PollNowAsync();
            LoadDeviceManagementLists();
            ManageStatusText.Text = "Cihaz listesi güncellendi.";
        }
        catch (Exception ex)
        {
            ManageStatusText.Text = $"Yenileme hatası: {ex.Message}";
        }
        finally
        {
            RefreshActiveBtn.IsEnabled = true;
        }
    }

    private void UnhideAll_Click(object sender, RoutedEventArgs e)
    {
        _monitorService.UnhideAllDevices();
        LoadDeviceManagementLists();
        ManageStatusText.Text = "Gizlenen tüm cihazlar geri getirildi.";
    }

    private void DeleteProfileInline_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ProfileFileDisplay item })
            return;

        try
        {
            if (File.Exists(item.FullPath))
                File.Delete(item.FullPath);
            LoadDeviceManagementLists();
            ManageStatusText.Text = $"{item.FileName} silindi.";
            _ = _monitorService.PollNowAsync();
        }
        catch (Exception ex)
        {
            ManageStatusText.Text = $"Silme hatası: {ex.Message}";
        }
    }

    private void RefreshUpdateUi()
    {
        if (_updateInfo is { HasUpdate: true })
        {
            UpdateBadgeBtn.Content = $"v{_updateInfo.LatestVersion} Güncelle";
            UpdateBadgeBtn.Visibility = Visibility.Visible;
            UpdateNavDot.Visibility = Visibility.Visible;
            AppUpdateStatusText.Text = $"Yeni sürüm hazır: v{_updateInfo.LatestVersion} (Mevcut: v{_updateInfo.CurrentVersion})";
        }
        else
        {
            UpdateBadgeBtn.Visibility = Visibility.Collapsed;
            UpdateNavDot.Visibility = Visibility.Collapsed;
            AppUpdateStatusText.Text = $"Mevcut sürüm: v{UpdateCheckService.GetCurrentVersion()} (Güncel)";
        }
    }

    private void UpdateSyncStatusText()
    {
        int count = RemoteProfileSyncService.LoadCachedOrEmbeddedDatabase().Profiles.Count;
        SyncStatusText.Text = _settings.LastProfileSyncUtc is { } last
            ? $"Son kontrol: {last.ToLocalTime():dd.MM HH:mm} • {count} profil"
            : $"Hazır temel katalog: {count} profil";
    }

    private async void CheckAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckAppUpdateBtn.IsEnabled = false;
        AppUpdateStatusText.Text = "Yeni sürüm kontrol ediliyor...";
        try
        {
            var result = await UpdateCheckService.CheckForUpdateAsync();
            if (result is null)
            {
                AppUpdateStatusText.Text = "GitHub ile bağlantı kurulamadı.";
                return;
            }

            _updateInfo = result;
            RefreshUpdateUi();
            if (result.HasUpdate)
                AppUpdateStatusText.Text = $"Yeni sürüm bulundu: v{result.LatestVersion}. 'Şimdi Güncelle' ile yükleyebilirsiniz.";
        }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = $"Kontrol hatası: {ex.Message}";
        }
        finally
        {
            CheckAppUpdateBtn.IsEnabled = true;
        }
    }

    private async void OpenUpdateUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInfo is null)
            return;

        if (_applyUpdateAsync is not null
            && !string.IsNullOrWhiteSpace(_updateInfo.DownloadUrl)
            && SelfUpdateService.CanSelfUpdateInPlace(Environment.ProcessPath))
        {
            UpdateBadgeBtn.IsEnabled = false;
            CheckAppUpdateBtn.IsEnabled = false;
            var targetVer = _updateInfo.LatestVersion;
            var progress = new Progress<double>(p =>
            {
                int pct = (int)Math.Round(p * 100);
                UpdateBadgeBtn.Content = $"%{pct}";
                AppUpdateStatusText.Text = $"v{targetVer} indiriliyor (%{pct})...";
            });

            try
            {
                var (started, message) = await _applyUpdateAsync(_updateInfo, progress, CancellationToken.None);
                AppUpdateStatusText.Text = message;
                if (!started)
                {
                    UpdateBadgeBtn.Content = $"v{targetVer} Güncelle";
                    UpdateBadgeBtn.IsEnabled = true;
                    CheckAppUpdateBtn.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                AppUpdateStatusText.Text = $"Güncelleme hatası: {ex.Message}";
                UpdateBadgeBtn.Content = $"v{targetVer} Güncelle";
                UpdateBadgeBtn.IsEnabled = true;
                CheckAppUpdateBtn.IsEnabled = true;
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(_updateInfo.ReleaseUrl))
            return;

        AppUpdateStatusText.Text = "Klasöre yazma izni yok; indirme sayfası tarayıcıda açılıyor...";
        try
        {
            Process.Start(new ProcessStartInfo(_updateInfo.ReleaseUrl) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser open errors
        }
    }

    private async void SyncProfiles_Click(object sender, RoutedEventArgs e)
    {
        SyncProfilesBtn.IsEnabled = false;
        SyncStatusText.Text = "Güncelleniyor...";
        try
        {
            var result = await RemoteProfileSyncService.SyncIfDueAsync(_settings, force: true);
            SyncStatusText.Text = $"{result.Message} (Toplam {result.ProfileCount} profil)";
            if (result.Updated)
            {
                await _monitorService.PollNowAsync();
                LoadDeviceManagementLists();
            }
        }
        catch (Exception ex)
        {
            SyncStatusText.Text = $"Hata: {ex.Message}";
        }
        finally
        {
            SyncProfilesBtn.IsEnabled = true;
        }
    }

    private void LearnExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (_learnDevicesLoaded)
            return;

        _learnDevicesLoaded = true;
        LoadLearnableDevices();
    }

    private void LoadLearnableDevices()
    {
        var items = AutoLearnService.ListLearnableDevices();
        LearnDeviceCombo.ItemsSource = items;
        if (items.Count > 0)
            LearnDeviceCombo.SelectedIndex = 0;
    }

    private void RefreshLearnDevices_Click(object sender, RoutedEventArgs e)
    {
        _learnDevicesLoaded = true;
        LoadLearnableDevices();
        LearnStatusText.Text = "Cihaz listesi yenilendi.";
    }

    private async void FindCandidates_Click(object sender, RoutedEventArgs e) =>
        await RunAutoLearnScanAsync(refine: false);

    private async void RefineCandidates_Click(object sender, RoutedEventArgs e) =>
        await RunAutoLearnScanAsync(refine: true);

    private async Task RunAutoLearnScanAsync(bool refine)
    {
        if (LearnDeviceCombo.SelectedItem is not LearnableDeviceItem selected)
        {
            LearnStatusText.Text = "Lütfen önce 1. adımdan bir cihaz seçin.";
            return;
        }

        if (!int.TryParse(KnownPercentBox.Text.Trim(), out int knownPct) || knownPct < 1 || knownPct > 100)
        {
            LearnStatusText.Text = "Lütfen 1 ile 100 arasında geçerli bir pil yüzdesi girin.";
            return;
        }

        FindCandidatesBtn.IsEnabled = false;
        RefineCandidatesBtn.IsEnabled = false;
        SaveLearnedBtn.IsEnabled = false;
        LearnStatusText.Text = $"{selected.DisplayName} taranıyor...";

        try
        {
            var found = await AutoLearnService.ScanDeviceForBatteryAsync(
                selected.VendorId, selected.ProductId, selected.DisplayName, knownPct);

            _currentCandidates = refine && _currentCandidates.Count > 0
                ? AutoLearnService.RefineCandidates(_currentCandidates, found)
                : found;

            CandidatesListBox.ItemsSource = _currentCandidates;
            if (_currentCandidates.Count > 0)
            {
                CandidatesListBox.SelectedIndex = 0;
                SaveLearnedBtn.IsEnabled = true;
                RefineCandidatesBtn.IsEnabled = true;
                LearnStatusText.Text = _currentCandidates.Count == 1
                    ? "Tek kesin sonuç bulundu! 'Kaydet ve Ekle' ile kaydedebilirsiniz."
                    : $"{_currentCandidates.Count} sonuç bulundu. Şarj %1 değişince yeni değeri yazıp 'Sonucu Doğrula'ya basabilirsiniz.";
            }
            else
            {
                LearnStatusText.Text = "Eşleşen sonuç bulunamadı. Cihazın açık olduğundan ve yüzde değerinin doğru olduğundan emin olun.";
            }
        }
        catch (Exception ex)
        {
            LearnStatusText.Text = $"Tarama hatası: {ex.Message}";
        }
        finally
        {
            FindCandidatesBtn.IsEnabled = true;
        }
    }

    private void SaveLearned_Click(object sender, RoutedEventArgs e)
    {
        if (CandidatesListBox.SelectedItem is not LearnedCandidate candidate)
        {
            LearnStatusText.Text = "Lütfen listeden bir sonuç seçin.";
            return;
        }

        var category = BluetoothBatteryProvider.GuessCategory(candidate.DeviceName);
        string savedPath = AutoLearnService.SaveLearnedProfile(candidate, candidate.DeviceName, category);
        LearnStatusText.Text = $"Kaydedildi: {Path.GetFileName(savedPath)}";
        LoadDeviceManagementLists();
        _ = _monitorService.PollNowAsync();
    }

    private void ScanHid_Click(object sender, RoutedEventArgs e)
    {
        HidReportBox.Text = HidDiagnosticService.GenerateHidReport();
        DiagStatusText.Text = "Ham USB / HID listesi oluşturuldu.";
    }

    private async void UniversalScan_Click(object sender, RoutedEventArgs e) =>
        await RunUniversalDiagnosticsAsync(pollFirst: true);

    private async Task RunUniversalDiagnosticsAsync(bool pollFirst)
    {
        UniversalScanBtn.IsEnabled = false;
        DiagStatusText.Text = "Taranıyor...";
        HidReportBox.Text = "Bağlı Bluetooth, USB ve kablosuz aygıtlar taranıyor...";
        try
        {
            var devices = pollFirst
                ? await _monitorService.PollNowAsync()
                : _monitorService.CurrentDevices;

            HidReportBox.Text = await HidDiagnosticService.GenerateUniversalDiagnosticsAsync(
                devices,
                _monitorService.LastPollTrace);
            DiagStatusText.Text = "Tarama tamamlandı.";
        }
        catch (Exception ex)
        {
            HidReportBox.Text = $"Tanılama hatası: {ex.Message}";
            DiagStatusText.Text = $"Tanılama hatası: {ex.Message}";
        }
        finally
        {
            UniversalScanBtn.IsEnabled = true;
        }
    }

    private void CopyHid_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(HidReportBox.Text))
        {
            DiagStatusText.Text = "Kopyalanacak rapor yok. Önce 'Cihazları Tara'ya basın.";
            return;
        }

        Clipboard.SetText(HidReportBox.Text);
        DiagStatusText.Text = "✓ Rapor panoya kopyalandı.";
    }

    private void ReportIssue_Click(object sender, RoutedEventArgs e)
    {
        bool hasReport = !string.IsNullOrWhiteSpace(HidReportBox.Text);
        if (hasReport)
            Clipboard.SetText(HidReportBox.Text);

        try
        {
            Process.Start(new ProcessStartInfo(GitHubNewIssueUrl) { UseShellExecute = true });
            DiagStatusText.Text = hasReport
                ? "✓ Rapor kopyalandı ve GitHub destek sayfası açıldı."
                : "GitHub destek sayfası açıldı. Önce 'Cihazları Tara'ya basıp raporu kopyalayabilirsiniz.";
        }
        catch (Exception ex)
        {
            DiagStatusText.Text = $"Tarayıcı açılamadı: {ex.Message}";
        }
    }

    private void PreviewAnonymousReport_Click(object sender, RoutedEventArgs e)
    {
        var payload = AnonymousReportService.BuildPayload(_monitorService.AllDetectedDevices);
        HidReportBox.Text = AnonymousReportService.SerializePayloadPretty(payload);
        DiagStatusText.Text = $"Önizleme hazır: {payload.UnknownHidCandidates.Count} tanınmayan USB HID adayı bulundu.";
    }

    private async void SendAnonymousReport_Click(object sender, RoutedEventArgs e)
    {
        SendAnonBtn.IsEnabled = false;
        DiagStatusText.Text = "Anonim donanım özeti hazırlanıyor...";
        try
        {
            var payload = AnonymousReportService.BuildPayload(_monitorService.AllDetectedDevices);
            string jsonPreview = AnonymousReportService.SerializePayloadPretty(payload);
            HidReportBox.Text = jsonPreview;

            if (payload.UnknownHidCandidates.Count == 0)
            {
                DiagStatusText.Text = "Tüm uyumlu USB HID cihazlarınız zaten algılanıyor; gönderilecek eksik cihaz yok.";
                return;
            }

            string? endpoint = RemoteProfileSyncService.GetActiveReportEndpointUrl();
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                Clipboard.SetText(jsonPreview);
                DiagStatusText.Text = "Anonim sunucu yapılandırılmadı; özet panoya kopyalandı.";
                return;
            }

            var (sent, message) = await AnonymousReportService.SendReportAsync(payload, endpoint);
            if (sent)
            {
                AnonymousReportService.RecordReportedCandidates(_settings, payload.UnknownHidCandidates);
                _settings.LastReportedSignature = AnonymousReportService.ComputeSignature(payload);
                _settings.LastReportSentUtc = DateTimeOffset.UtcNow;
                _settings.Save();
            }
            DiagStatusText.Text = sent ? $"✓ {message}" : message;
        }
        catch (Exception ex)
        {
            DiagStatusText.Text = $"Gönderim hatası: {ex.Message}";
        }
        finally
        {
            SendAnonBtn.IsEnabled = true;
        }
    }

    private void ResetPosition_Click(object sender, RoutedEventArgs e)
    {
        _onResetWidgetPosition?.Invoke();
        ResetPositionStatusText.Text = "✓ Widget varsayılan konumuna döndürüldü.";
    }
}
