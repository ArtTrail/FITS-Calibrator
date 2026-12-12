using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Core.Pipeline;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>Tools → Settings → Plate Solvers: where ASTAP and StarFix are installed. Which solver is
/// used, and the search radius, are chosen on the Plate Solve tab.</summary>
public partial class PlateSolverSettingsViewModel : ViewModelBase
{
    private readonly AppConfig _cfg = ConfigService.Current;

    public Func<string, string?, Task<string?>>? PickFolderFunc { get; set; }
    public Func<string, string?, bool, Task<string?>>? PickFileFunc { get; set; }
    public Action<string>? OpenUrlAction { get; set; }
    public Action? CloseCallback { get; set; }
    /// <summary>Called after Save, so the Plate Solve tab can refresh its status lines.</summary>
    public Action? SavedCallback { get; set; }

    [ObservableProperty] private string _astapExe = "";
    [ObservableProperty] private string _astapStatus = "";
    [ObservableProperty] private string _astapCatalogStatus = "";
    [ObservableProperty] private string _starFixDir = "";
    [ObservableProperty] private string _starFixStatus = "";
    [ObservableProperty] private string _starFixCatalogStatus = "";

    public string AstapWatermark => OperatingSystem.IsWindows() ? @"path to astap.exe" : "path to astap";
    public string StarFixLabel => OperatingSystem.IsMacOS() ? "StarFix app (StarFix.app)" : "StarFix install folder";
    public string StarFixWatermark => OperatingSystem.IsMacOS() ? "path to StarFix.app" : "path to the StarFix install folder";

    public PlateSolverSettingsViewModel()
    {
        _astapExe = _cfg.AstapExe;
        _starFixDir = _cfg.StarFixDir;
        UpdateAstapStatus();
        UpdateStarFixStatus();
    }

    partial void OnAstapExeChanged(string value) => UpdateAstapStatus();
    partial void OnStarFixDirChanged(string value) => UpdateStarFixStatus();

    private void UpdateAstapStatus()
    {
        var path = (AstapExe ?? "").Trim();
        if (path.Length == 0) { AstapStatus = ""; AstapCatalogStatus = ""; return; }
        if (!File.Exists(path)) { AstapStatus = "⚠  Not found at this path — use Browse, Auto-detect or Download ASTAP"; AstapCatalogStatus = ""; return; }
        AstapStatus = "✓  ASTAP found";
        AstapCatalogStatus = AstapSolver.CheckCatalog(path).Message;
    }

    private void UpdateStarFixStatus()
    {
        var dir = (StarFixDir ?? "").Trim();
        if (dir.Length == 0) { StarFixStatus = ""; StarFixCatalogStatus = ""; return; }
        if (!StarFixSolver.IsValidInstall(dir))
        {
            StarFixStatus = "⚠  StarFix's solver (PySolver) was not found here — choose the folder StarFix is installed in";
            StarFixCatalogStatus = "";
            return;
        }
        StarFixStatus = "✓  StarFix found";
        StarFixCatalogStatus = StarFixSolver.CheckCatalog().Message;
    }

    [RelayCommand]
    private async Task BrowseAstap()
    {
        if (PickFileFunc is null) return;
        string? start = null;
        try { var p = Path.GetDirectoryName(AstapExe); if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) start = p; } catch { }
        var f = await PickFileFunc("Select the ASTAP executable", start, false);
        if (f is not null) AstapExe = f;
    }

    [RelayCommand]
    private void AutoDetectAstap()
    {
        var p = AstapSolver.AutoDetect();
        if (p is not null) AstapExe = p;
        else AstapStatus = "⚠  ASTAP not found in its usual install folders — use Browse or Download ASTAP";
    }

    [RelayCommand] private void DownloadAstap() => OpenUrlAction?.Invoke(AstapSolver.DownloadUrl);

    [RelayCommand]
    private async Task BrowseStarFix()
    {
        if (PickFolderFunc is null) return;
        var start = Directory.Exists(StarFixDir) ? StarFixDir : null;
        var d = await PickFolderFunc(OperatingSystem.IsMacOS() ? "Select StarFix.app" : "Select the folder StarFix is installed in", start);
        if (d is not null) StarFixDir = d;
    }

    [RelayCommand]
    private void AutoDetectStarFix()
    {
        var p = StarFixSolver.AutoDetect();
        if (p is not null) StarFixDir = p;
        else StarFixStatus = "⚠  StarFix not found in its usual install folders — use Browse or Download StarFix";
    }

    [RelayCommand] private void DownloadStarFix() => OpenUrlAction?.Invoke(StarFixSolver.DownloadUrl);

    [RelayCommand]
    private void Save()
    {
        _cfg.AstapExe = AstapExe.Trim();
        _cfg.StarFixDir = StarFixDir.Trim();
        ConfigService.Save();
        SessionLogService.Write($"[Settings] ASTAP: {(_cfg.AstapExe.Length > 0 ? _cfg.AstapExe : "(not set)")}  ·  StarFix: {(_cfg.StarFixDir.Length > 0 ? _cfg.StarFixDir : "(not set)")}");
        SavedCallback?.Invoke();
        CloseCallback?.Invoke();
    }

    [RelayCommand] private void Cancel() => CloseCallback?.Invoke();
}
