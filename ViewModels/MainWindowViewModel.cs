using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading;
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

    // ── Update checker (Update Now on macOS and Linux: issue #34) ──────────

    public Func<Task<string?>>? BrowseUpdateFolderFunc { get; set; }
    public Func<string, string, Task>? ShowInfoFunc { get; set; }
    public Action<string>? OpenUrlAction { get; set; }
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

    // Only offered when this copy can be updated in place (an Inno-managed install on Windows, a .app on macOS, any
    // folder on Linux) and the release has the file for this system. Else Download is there.
    private async Task CheckSelfUpdateAsync()
    {
        _pendingInstallerUpdate = null;
        CanSelfUpdate = false;
        if (!UpdateService.IsSelfUpdateCapable()) return;

        var installerInfo = await UpdateService.CheckInstallerAsync(Version);
        if (installerInfo is null || installerInfo.DownloadUrl.Length == 0) return;

        _pendingInstallerUpdate = installerInfo;
        CanSelfUpdate = true;
    }

    // Set while Update Now downloads and unpacks (UpdateInstaller.PrepareAsync), which runs off the UI thread, so
    // the window can be closed meanwhile. Closing then stops the update first (StopUpdateBeforeClosing).
    private CancellationTokenSource? _updateCts;
    private bool _closeAfterUpdate;
    private UpdateOutcome? _restarting;     // macOS/Linux: its script is waiting for this window to close

    /// <summary>For the window's Closing: while Update Now is downloading or unpacking, stop it and return true (the
    /// window stays open until the update has cleaned up: the download deleted, a mounted DMG detached; then it
    /// closes). Else false.</summary>
    /// <param name="shuttingDown">The computer is shutting down or the user is signing out: that isn't held up. The
    /// update is stopped, and what it downloaded may stay in the temporary folder.</param>
    public bool StopUpdateBeforeClosing(bool shuttingDown = false)
    {
        if (shuttingDown) { _updateCts?.Cancel(); return false; }
        // A second close while it stops goes ahead: unpacking (hdiutil, ditto, tar) can't be stopped part way, and
        // if it hangs the window must still close.
        if (_updateCts is null || _closeAfterUpdate) return false;
        _closeAfterUpdate = true;
        SessionLogService.Write("[Update] Window closed during Update Now: stopping the update first");
        UpdateStatusText = "Stopping the update — FITS Calibrator closes when it has cleaned up…";
        _updateCts.Cancel();
        return true;
    }

    [RelayCommand]
    private async Task SelfUpdateNowAsync()
    {
        SessionLogService.Write("[Update] User clicked Update Now (self-update)");
        if (_pendingInstallerUpdate is null || await SelfUpdateMustWaitAsync()) return;
        var update = _pendingInstallerUpdate;

        IsUpdateAvailable   = false;
        IsUpdateDownloading = true;
        UpdateStatusText    = "Downloading update…";

        var progress = new Progress<(long done, long total)>(t =>
        {
            if (t.total > 0)
            {
                UpdateProgress   = (double)t.done / t.total * 100;
                UpdateStatusText = $"Downloading update… {t.done / 1_048_576.0:F1} MB / {t.total / 1_048_576.0:F1} MB";
            }
        });
        // Downloads it, checks that the offline FITS Calibrator release key signed it and that it is the FITS Calibrator version
        // announced, and on macOS/Linux unpacks it (UpdateInstaller). Nothing is installed if a check fails, so a
        // tampered or replaced release file can't be installed.
        UpdateOutcome outcome;
        // Off the UI thread: checking the folder, hashing the download and unpacking it (hdiutil, ditto, tar) block.
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;
        try { outcome = await Task.Run(() => UpdateInstaller.PrepareAsync(update, progress, ct: ct)); }
        catch (Exception ex) { outcome = new UpdateOutcome(false, ex.Message); }
        finally { _updateCts.Dispose(); _updateCts = null; }
        if (_closeAfterUpdate)
        {
            UpdateInstaller.Discard(outcome);   // a refused one has already been removed
            SessionLogService.Write("[Update] Update stopped; closing");
            // The update banner is back as it was, in case the close is cancelled after all (a question about a
            // run in progress, answered Cancel).
            _closeAfterUpdate   = false;
            IsUpdateDownloading = false;
            IsUpdateAvailable   = true;
            UpdateStatusText    = "";
            RequestAppExitAction?.Invoke();
            return;
        }
        if (!outcome.Ok)
        {
            SessionLogService.Write($"[Update] {update.AssetName} not installed: {outcome.Reason}");
            UpdateStatusText    = $"Update not installed: {outcome.Reason}. Download it from FITS Calibrator's releases page on GitHub instead.";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
            return;
        }
        SessionLogService.Write($"[Update] {update.AssetName}: signature and version checked.");

        if (!await CanInstallUpdateAsync()) { UpdateInstaller.Discard(outcome); return; }

        UpdateStatusText = "Installing update — FITS Calibrator will close and reopen automatically…";
        if (outcome.InstallerPath is not null)
        {
            SessionLogService.Write($"[Update] Launching silent installer: {outcome.InstallerPath}");
            try { UpdateService.LaunchSilentInstall(outcome.InstallerPath); }
            catch (Exception ex)
            {
                UpdateInstaller.Discard(outcome);
                SessionLogService.Write($"[Update] Self-update failed: {ex.Message}");
                UpdateStatusText    = $"Update failed: {ex.Message}";
                IsUpdateDownloading = false;
                IsUpdateDone        = true;
                return;
            }

            // The installer's Restart Manager-based CloseApplications should close this window
            // on its own once it detects the file lock on FITS Calibrator.exe. This is a fallback in
            // case that doesn't happen promptly, so the update never gets stuck with two
            // processes running.
            await Task.Delay(TimeSpan.FromSeconds(5));
            RequestAppExitAction?.Invoke();
            return;
        }

        // macOS/Linux: the script waits for FITS Calibrator to quit, swaps in the new copy and opens it again.
        try { await Task.Run(() => UpdateInstaller.StartRestartScript(outcome.RestartScript!)); }
        catch (Exception ex)
        {
            // After a timeout the script may still start: mark the update cancelled so it installs nothing and
            // cleans up, instead of deleting files it may be using.
            if (ex is TimeoutException) UpdateInstaller.Cancel(outcome);
            else UpdateInstaller.Discard(outcome);
            SessionLogService.Write($"[Update] Could not start the install step: {ex}");
            UpdateStatusText    = $"Update not installed: {ex.Message}. Download it from FITS Calibrator's releases page on GitHub instead.";
            IsUpdateDownloading = false;
            IsUpdateDone        = true;
            return;
        }
        SessionLogService.Write($"[Update] Restarting to install (log: {UpdateInstaller.LogPath}).");
        _restarting = outcome;
        RequestAppExitAction?.Invoke();
    }

    /// <summary>The user chose not to close after all (something started at the last moment): the waiting install
    /// step must not go ahead when the window is closed later, without the user expecting it.</summary>
    public void KeepRunning()
    {
        if (_restarting is null) return;
        UpdateInstaller.Cancel(_restarting);
        _restarting = null;
        SessionLogService.Write("[Update] The window stays open: update cancelled");
        IsUpdateDownloading = false;
        IsUpdateAvailable   = true;
    }

    // A run may have started during the download. Leave Update Now available for another try.
    private async Task<bool> CanInstallUpdateAsync()
    {
        if (!await SelfUpdateMustWaitAsync()) return true;
        IsUpdateDownloading = false;
        IsUpdateAvailable   = true;
        return false;
    }

    /// <summary>True, and the user is told why, when FITS Calibrator can't be updated now: the update closes it,
    /// which would stop what is running.</summary>
    private async Task<bool> SelfUpdateMustWaitAsync()
    {
        if (!IsBusy) return false;
        if (ShowInfoFunc is not null)
            await ShowInfoFunc("Still Working", "FITS Calibrator is still running (Monitor, Process Existing Files, a scheduled start, an Orbit session or a master build). " +
                "The update closes FITS Calibrator, which would stop it. Let it finish or stop it, then click Update Now again.");
        return true;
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
        if (_pendingUpdate is null) return;
        if (_pendingUpdate.DownloadUrl.Length == 0)
        {
            // The release has no file for this system: its page has what there is.
            SessionLogService.Write($"[Update] No {_pendingUpdate.AssetName} in the release; opening the release page");
            IsUpdateAvailable = false;
            if (_pendingUpdate.ReleasePageUrl is { } page) OpenUrlAction?.Invoke(page);
            return;
        }
        if (BrowseUpdateFolderFunc is null) return;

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
            UpdateStatusText    = $"Downloaded to {destPath}. {(destPath.EndsWith(".dmg") ? "Open it and drag FITS Calibrator to Applications" : "Unpack it over the old copy")} to update.";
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
