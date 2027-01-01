using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading.Tasks;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    /// <summary>Data, Plate Solve and Run tabs (one shared state, like 2.x's science mode).</summary>
    public ProcessingViewModel Processing { get; } = new();
    /// <summary>Master Frames tab (2.x's Create Master Cal Files mode).</summary>
    public MasterFramesViewModel Masters { get; } = new();
    /// <summary>QC (Quality Check) tab, issue #23.</summary>
    public QcViewModel Qc { get; } = new();

    /// <summary>The selected main tab (Data=0, Plate Solve=1, Run=2, Master Frames=3, QC=4).</summary>
    [ObservableProperty] private int _selectedTabIndex;

    public string Version => AppVersion.Version;

    /// <summary>Window title (data-bound) — ecosystem convention vs setting it in code-behind.</summary>
    public string Title => $"FITS Calibrator v{AppVersion.Version}";

    private readonly AppConfig _cfg = ConfigService.Current;

    public MainWindowViewModel()
    {
        _selectedTabIndex = Math.Clamp(_cfg.SelectedTab, 0, 4);
    }

    partial void OnSelectedTabIndexChanged(int value) => _cfg.SelectedTab = value;

    /// <summary>True while anything is processing (Monitor, a batch, a scheduled start, or a
    /// master build) — the window asks before closing.</summary>
    public bool IsBusy => Processing.IsBusy || Processing.HasOpenSessions || Masters.IsBuilding;

    public void Shutdown()
    {
        Processing.Shutdown();
        Masters.Shutdown();
    }

    // ── Update checker (issue #17; self-update via Inno installer added in v1.5.1) ──────────

    public Func<Task<string?>>? BrowseUpdateFolderFunc { get; set; }
    public Func<string, string, Task>? ShowInfoFunc { get; set; }
    /// <summary>Closes the main window through its normal Closing path — used as a fallback if the
    /// installer's own close-and-reinstall doesn't complete promptly during self-update.</summary>
    public Action? RequestAppExitAction { get; set; }

    [ObservableProperty] private bool   _isUpdateAvailable   = false;
    [ObservableProperty] private bool   _isUpdateDownloading = false;
    [ObservableProperty] private bool   _isUpdateDone        = false;
    [ObservableProperty] private bool   _canSelfUpdate       = false;
    [ObservableProperty] private string _updateVersionText   = "";
    [ObservableProperty] private string _updateStatusText    = "";
    [ObservableProperty] private double _updateProgress      = 0;

    private UpdateInfo? _pendingUpdate;
    private UpdateInfo? _pendingInstallerUpdate;
    private System.Threading.Timer? _dailyUpdateCheckTimer;
    private DateTime _lastAutoUpdateCheckUtcDate;

    public async Task RunStartupUpdateCheckAsync()
    {
        _lastAutoUpdateCheckUtcDate = DateTime.UtcNow.Date;
        if (!_cfg.CheckForUpdatesAtStartup) return;
        await RunAutomaticUpdateCheckAsync();
        StartDailyUpdateCheckTimer();
    }

    // Issue #31 — re-check for updates once per UTC day for an always-open instance. Polls every
    // 30 minutes and fires only when the UTC calendar date has advanced since the last automatic
    // check, rather than trying to fire a single timer exactly at 00:00 UTC: a long-lived periodic
    // timer drifts and doesn't reliably survive sleep/resume, whereas "has the date changed?"
    // polling is robust to both and still lands within 30 minutes of midnight. Matches TransitLab.
    private void StartDailyUpdateCheckTimer()
    {
        var interval = TimeSpan.FromMinutes(30);
        _dailyUpdateCheckTimer = new System.Threading.Timer(_ =>
        {
            if (DateTime.UtcNow.Date <= _lastAutoUpdateCheckUtcDate) return;
            if (!_cfg.CheckForUpdatesAtStartup) return;
            _lastAutoUpdateCheckUtcDate = DateTime.UtcNow.Date;
            Avalonia.Threading.Dispatcher.UIThread.Post(async () => await RunAutomaticUpdateCheckAsync());
        }, null, interval, interval);
    }

    // Silent when there's nothing new or the user already clicked Skip for this exact version
    // (persisted). The manual "Check for Updates" button deliberately does NOT consult the skipped
    // version and always reports its result — an explicit ask should tell the truth.
    private async Task RunAutomaticUpdateCheckAsync()
    {
        var info = await UpdateService.CheckAsync(Version);
        if (info is null || info.Version == _cfg.SkippedUpdateVersion) return;

        _pendingUpdate    = info;
        UpdateVersionText = $"FITS Calibrator v{info.Version} is available";
        IsUpdateDone      = false;
        IsUpdateAvailable = true;

        await CheckSelfUpdateAsync();
    }

    // Only offered when this instance is an Inno-managed install (installer\FITSCalibrator.iss) AND the
    // latest release actually has a Setup .exe asset — both independently checked, since a
    // portable/manual copy (the zip) can't be safely reinstalled over silently.
    private async Task CheckSelfUpdateAsync()
    {
        _pendingInstallerUpdate = null;
        CanSelfUpdate = false;
        if (!UpdateService.IsSelfUpdateCapable()) return;

        var installerInfo = await UpdateService.CheckInstallerAsync(Version);
        if (installerInfo is null) return;

        _pendingInstallerUpdate = installerInfo;
        CanSelfUpdate = true;
    }

    [RelayCommand]
    private async Task SelfUpdateNow()
    {
        if (_pendingInstallerUpdate is null) return;

        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FITSCalibrator");
        System.IO.Directory.CreateDirectory(tempDir);
        var destPath = System.IO.Path.Combine(tempDir, _pendingInstallerUpdate.AssetName);

        IsUpdateAvailable   = false;
        IsUpdateDownloading = true;
        UpdateStatusText    = "Downloading update…";

        try
        {
            var progress = new Progress<(long done, long total)>(t =>
            {
                if (t.total > 0)
                {
                    UpdateProgress   = (double)t.done / t.total * 100;
                    UpdateStatusText = $"Downloading update… {t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
                }
            });
            await UpdateService.DownloadFileAsync(_pendingInstallerUpdate.DownloadUrl, destPath, progress, default);

            // Verify the downloaded installer against its detached ECDSA signature before running
            // anything. A release that ships no .sig, or one that fails to verify, is refused —
            // the downloaded file is deleted and the user is told to update manually. This is the
            // gate that stops a tampered/MITM'd installer from being launched silently.
            UpdateStatusText = "Verifying update signature…";
            if (string.IsNullOrEmpty(_pendingInstallerUpdate.SignatureUrl) ||
                !await UpdateService.VerifyInstallerAsync(destPath, _pendingInstallerUpdate.SignatureUrl, default))
            {
                try { System.IO.File.Delete(destPath); } catch { }
                UpdateStatusText    = "Update blocked: signature could not be verified. Please download and install manually.";
                IsUpdateDownloading = false;
                IsUpdateDone        = true;
                return;
            }

            UpdateStatusText = "Installing update — FITS Calibrator will close and reopen automatically…";
            UpdateService.LaunchSilentInstall(destPath);

            // The installer's Restart Manager-based CloseApplications should close this window on
            // its own once it detects the file lock on FITSCalibrator.exe. This is a fallback in case
            // that doesn't happen promptly, so the update never gets stuck with two processes.
            await Task.Delay(TimeSpan.FromSeconds(5));
            RequestAppExitAction?.Invoke();
        }
        catch (Exception ex)
        {
            UpdateStatusText    = $"Update failed: {ex.Message}";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
        }
    }

    [RelayCommand]
    private void SkipUpdate()
    {
        if (_pendingUpdate is not null)
        {
            _cfg.SkippedUpdateVersion = _pendingUpdate.Version;
            ConfigService.Save(_cfg);
        }
        IsUpdateAvailable = false;
    }

    [RelayCommand]
    private async Task DownloadUpdate()
    {
        if (_pendingUpdate is null || BrowseUpdateFolderFunc is null) return;

        var folder = await BrowseUpdateFolderFunc();
        if (folder is null) return;

        var destPath = System.IO.Path.Combine(folder, _pendingUpdate.AssetName);
        IsUpdateAvailable   = false;
        IsUpdateDownloading = true;
        UpdateStatusText    = "Downloading…";

        try
        {
            var progress = new Progress<(long done, long total)>(t =>
            {
                if (t.total > 0)
                {
                    UpdateProgress   = (double)t.done / t.total * 100;
                    UpdateStatusText = $"Downloading… {t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
                }
            });
            await UpdateService.DownloadFileAsync(_pendingUpdate.DownloadUrl, destPath, progress, default);
            UpdateStatusText    = $"Downloaded to {destPath} — extract to update.";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
        }
        catch (Exception ex)
        {
            UpdateStatusText    = $"Download failed: {ex.Message}";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
        }
    }

    [RelayCommand]
    private void DismissUpdateDone() => IsUpdateDone = false;

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        var info = await UpdateService.CheckAsync(Version);
        if (info is null)
        {
            if (ShowInfoFunc is not null)
                await ShowInfoFunc("Check for Updates", "FITS Calibrator is up to date.");
            return;
        }

        _pendingUpdate    = info;
        UpdateVersionText = $"FITS Calibrator v{info.Version} is available";
        IsUpdateDone      = false;
        IsUpdateAvailable = true;

        await CheckSelfUpdateAsync();
    }
}
