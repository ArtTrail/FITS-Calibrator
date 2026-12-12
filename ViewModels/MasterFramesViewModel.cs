using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Pipeline;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>Backs the Master Frames tab (2.x's "Create Master Cal Files" mode): combine a folder of
/// raw darks, flats or bias frames into one saved master.</summary>
public partial class MasterFramesViewModel : ViewModelBase
{
    private readonly AppConfig _cfg = ConfigService.Current;
    private CancellationTokenSource? _cts;

    public Func<string, string?, Task<string?>>? PickFolderFunc { get; set; }
    public Func<string, string?, bool, Task<string?>>? PickFileFunc { get; set; }
    public Func<string, string, Task>? ShowErrorFunc { get; set; }
    public Action<string>? OpenFolderAction { get; set; }

    [ObservableProperty] private string _sourceDir = "";
    [ObservableProperty] private string _outputDir = "";
    [ObservableProperty] private bool _isDark;
    [ObservableProperty] private bool _isFlat;
    [ObservableProperty] private bool _isBias;
    [ObservableProperty] private bool _isDarkFlat;
    // #9: what is subtracted from each flat before combining
    [ObservableProperty] private bool _subDarkFlat;
    [ObservableProperty] private bool _subScaled;
    [ObservableProperty] private bool _subNone;
    [ObservableProperty] private string _darkFlatSource = "";
    [ObservableProperty] private string _scaleBias = "";
    [ObservableProperty] private string _scaleDark = "";
    [ObservableProperty] private string _sigmaText = "3.0";
    [ObservableProperty] private bool _combineMedian = true;
    [ObservableProperty] private bool _combineMean;
    [ObservableProperty] private string _frameCountText = "";
    [ObservableProperty] private bool _perSubfolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBuild), nameof(IsIdle))]
    private bool _isBuilding;

    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "● Idle";
    [ObservableProperty] private IBrush _statusBrush = ProcessingViewModel.BrushHint;
    [ObservableProperty] private string _lastOutput = "";

    public bool CanBuild => !IsBuilding;
    public bool IsIdle => !IsBuilding;
    public ObservableCollection<LogLine> Lines { get; } = new();

    public MasterFramesViewModel()
    {
        _sourceDir = _cfg.MasterSourceDir;
        _outputDir = _cfg.MasterOutputDir;
        _sigmaText = Core.Fits.PyFloat.Repr(_cfg.MasterSigma);
        _combineMean = _cfg.MasterCombineMean;
        _combineMedian = !_cfg.MasterCombineMean;
        _perSubfolder = _cfg.MasterPerSubfolder;
        switch (_cfg.MasterFrameType)
        {
            case "flat": _isFlat = true; break;
            case "bias": _isBias = true; break;
            case "darkflat": _isDarkFlat = true; break;
            default: _isDark = true; break;
        }
        LoadSubtract();
        UpdateFrameCount();
    }

    /// <summary>Re-reads the fields from the config (after File → Import 2.x Settings).</summary>
    public void ReloadFromConfig()
    {
        SourceDir = _cfg.MasterSourceDir;
        OutputDir = _cfg.MasterOutputDir;
        SigmaText = Core.Fits.PyFloat.Repr(_cfg.MasterSigma);
        CombineMean = _cfg.MasterCombineMean;
        CombineMedian = !_cfg.MasterCombineMean;
        PerSubfolder = _cfg.MasterPerSubfolder;
        IsDark = _cfg.MasterFrameType is not ("flat" or "bias");
        IsFlat = _cfg.MasterFrameType == "flat";
        IsBias = _cfg.MasterFrameType == "bias";
        IsDarkFlat = _cfg.MasterFrameType == "darkflat";
        LoadSubtract();
    }

    private void LoadSubtract()
    {
        SubScaled = _cfg.MasterFlatSubtract == "scaled";
        SubNone = _cfg.MasterFlatSubtract == "none";
        SubDarkFlat = !SubScaled && !SubNone;
        DarkFlatSource = _cfg.MasterDarkFlatPath;
        ScaleBias = _cfg.MasterScaleBias;
        ScaleDark = _cfg.MasterScaleDark;
    }

    public string FrameType => IsFlat ? "flat" : IsBias ? "bias" : IsDarkFlat ? "darkflat" : "dark";
    private string SubtractKey => SubScaled ? "scaled" : SubNone ? "none" : "darkflat";

    partial void OnSourceDirChanged(string value) => UpdateFrameCount();
    partial void OnPerSubfolderChanged(bool value) => UpdateFrameCount();

    /// <summary>#18: the subfolders of Source Frames that hold FITS files.</summary>
    private static System.Collections.Generic.List<string> FitsSubfolders(string dir) =>
        System.Linq.Enumerable.ToList(System.Linq.Enumerable.Where(
            System.Linq.Enumerable.OrderBy(Directory.EnumerateDirectories(dir), d => d, StringComparer.OrdinalIgnoreCase),
            d => CalibrationPipeline.ListFolderFits(d).Count > 0));

    private void UpdateFrameCount()
    {
        var d = SourceDir.Trim();
        if (d.Length == 0 || !Directory.Exists(d)) { FrameCountText = ""; return; }
        try
        {
            if (PerSubfolder)
            {
                var subs = FitsSubfolders(d);
                FrameCountText = subs.Count == 0 ? "⚠  No subfolders with FITS files here"
                    : $"✓  {subs.Count} subfolder{(subs.Count == 1 ? "" : "s")} with FITS files: " + string.Join(", ", System.Linq.Enumerable.Select(subs, s => Path.GetFileName(s)));
                return;
            }
            int n = CalibrationPipeline.ListFolderFits(d).Count;
            FrameCountText = n == 0 ? "⚠  No FITS files in this folder" : $"✓  {n} FITS file{(n == 1 ? "" : "s")} in this folder";
        }
        catch { FrameCountText = ""; }
    }

    private double ParseSigma()
    {
        var s = SigmaText.Trim().Replace(',', '.');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 3.0;
    }

    public void SaveSettings()
    {
        _cfg.MasterSourceDir = SourceDir.Trim();
        _cfg.MasterOutputDir = OutputDir.Trim();
        _cfg.MasterFrameType = FrameType;
        _cfg.MasterSigma = ParseSigma();
        _cfg.MasterCombineMean = CombineMean;
        _cfg.MasterPerSubfolder = PerSubfolder;
        _cfg.MasterFlatSubtract = SubtractKey;
        _cfg.MasterDarkFlatPath = DarkFlatSource.Trim();
        _cfg.MasterScaleBias = ScaleBias.Trim();
        _cfg.MasterScaleDark = ScaleDark.Trim();
        ConfigService.Save();
    }

    [RelayCommand]
    private async Task BrowseSource()
    {
        if (PickFolderFunc is null) return;
        var d = await PickFolderFunc("Choose the folder of raw calibration frames", Directory.Exists(SourceDir) ? SourceDir : null);
        if (d is null) return;
        var old = SourceDir;
        SourceDir = d;
        if (string.IsNullOrWhiteSpace(OutputDir) || OutputDir == old) OutputDir = d;
    }

    [RelayCommand]
    private async Task BrowseOutput()
    {
        if (PickFolderFunc is null) return;
        var d = await PickFolderFunc("Choose where to save the master", Directory.Exists(OutputDir) ? OutputDir : null);
        if (d is not null) OutputDir = d;
    }

    [RelayCommand]
    private async Task BrowseDarkFlatFile()
    {
        if (PickFileFunc is null) return;
        var f = await PickFileFunc("Choose the master dark-flat", StartDir(DarkFlatSource), true);
        if (f is not null) DarkFlatSource = f;
    }

    [RelayCommand]
    private async Task BrowseDarkFlatFolder()
    {
        if (PickFolderFunc is null) return;
        var d = await PickFolderFunc("Choose the folder of raw dark-flats", StartDir(DarkFlatSource));
        if (d is not null) DarkFlatSource = d;
    }

    [RelayCommand]
    private async Task BrowseScaleBias()
    {
        if (PickFileFunc is null) return;
        var f = await PickFileFunc("Choose the master bias", StartDir(ScaleBias), true);
        if (f is not null) ScaleBias = f;
    }

    [RelayCommand]
    private async Task BrowseScaleDark()
    {
        if (PickFileFunc is null) return;
        var f = await PickFileFunc("Choose the master dark (at least as long as the flats)", StartDir(ScaleDark), true);
        if (f is not null) ScaleDark = f;
    }

    private static string? StartDir(string p)
    {
        p = p.Trim();
        if (Directory.Exists(p)) return p;
        var d = p.Length > 0 ? Path.GetDirectoryName(p) : null;
        return d is not null && Directory.Exists(d) ? d : null;
    }

    /// <summary>The plan for flats (#9), loaded/built off the UI thread. Null = nothing subtracted.</summary>
    private FlatDarkPlan? MakePlan(double sigma, IActivityLog log, CancellationToken ct)
    {
        if (SubNone) return null;
        if (SubScaled)
            return new FlatDarkPlan { Bias = MasterFrame.Load(ScaleBias.Trim()), Dark = MasterFrame.Load(ScaleDark.Trim()) };
        var src = DarkFlatSource.Trim();
        if (File.Exists(src))
        {
            log.Info($"  Dark-flat   : {src}");
            return new FlatDarkPlan { DarkFlat = MasterFrame.Load(src) };
        }
        var files = CalibrationPipeline.ListFolderFits(src);
        log.Info($"Combining {files.Count} raw dark-flats from {src} …");
        var m = CalibrationEngine.Combine(files, sigma, w => log.Warn(w), null, ct, null, CombineMean);
        return new FlatDarkPlan { DarkFlat = m };
    }

    [RelayCommand]
    private void OpenOutput()
    {
        var d = OutputDir.Trim();
        if (Directory.Exists(d)) OpenFolderAction?.Invoke(d);
    }

    [RelayCommand]
    private async Task Build()
    {
        if (IsBuilding) return;
        var errors = new System.Collections.Generic.List<string>();
        var src = SourceDir.Trim();
        var outDir = OutputDir.Trim();
        if (src.Length == 0 || !Directory.Exists(src)) errors.Add("• Source Frames Directory does not exist or is not set.");
        if (outDir.Length == 0) errors.Add("• Output Directory is not set.");
        var folders = new System.Collections.Generic.List<string> { src };
        if (PerSubfolder && errors.Count == 0)
        {
            folders = FitsSubfolders(src);
            if (folders.Count == 0) errors.Add("• Build one master from each subfolder is ticked, but Source Frames has no subfolders with FITS files.");
        }
        if (IsFlat && SubDarkFlat)
        {
            var d = DarkFlatSource.Trim();
            if (d.Length == 0 || !(File.Exists(d) || Directory.Exists(d)))
                errors.Add("• Dark flats: choose a master dark-flat file or a folder of raw dark-flats (or pick another option).");
            else if (Directory.Exists(d) && CalibrationPipeline.ListFolderFits(d).Count == 0)
                errors.Add("• Dark flats: the folder has no FITS files.");
        }
        if (IsFlat && SubScaled)
        {
            if (!File.Exists(ScaleBias.Trim())) errors.Add("• Scaled dark: choose the master bias file.");
            if (!File.Exists(ScaleDark.Trim())) errors.Add("• Scaled dark: choose the master dark file.");
        }
        if (errors.Count > 0)
        {
            if (ShowErrorFunc is not null) await ShowErrorFunc("Cannot Build", "Please fix the following:\n\n" + string.Join("\n", errors));
            return;
        }
        SaveSettings();

        var type = FrameType;
        var sigma = ParseSigma();
        var log = new TeeLog(this);
        _cts = new CancellationTokenSource();
        IsBuilding = true;
        Progress = 0;
        LastOutput = "";
        Status = "⚙  Building master …"; StatusBrush = ProcessingViewModel.BrushAccent;
        log.Info(new string('=', 60));
        log.Info("Master build STARTED");
        log.Info($"  Source dir  : {src}");
        log.Info($"  Output dir  : {outDir}");
        StartElapsedTimer();

        var progress = new Progress<double>(p => Progress = p * 100);
        var token = _cts.Token;
        var isFlat = IsFlat;
        var useMean = CombineMean;
        var built = new System.Collections.Generic.List<string>();
        var failed = new System.Collections.Generic.List<string>();
        bool multi = PerSubfolder;
        // Progress reporters are made here, on the UI thread, so their updates arrive on it.
        var parts = new System.Collections.Generic.List<IProgress<double>>();
        for (int i = 0; i < folders.Count; i++) { int k = i; parts.Add(new Progress<double>(p => Progress = (k + p) / folders.Count * 100)); }
        await Task.Run(() =>
        {
            FlatDarkPlan? plan = null;
            if (isFlat)
            {
                try { plan = MakePlan(sigma, log, token); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { log.Error($"Cannot load the frames to subtract from the flats: {ex.Message}"); return; }
            }
            for (int i = 0; i < folders.Count; i++)
            {
                if (token.IsCancellationRequested) break;
                if (multi) log.Info($"── Subfolder {i + 1} of {folders.Count}: {Path.GetFileName(folders[i])} ──");
                var r = MasterBuilder.BuildAndSave(folders[i], outDir, type, sigma, log, multi ? parts[i] : progress, token, plan, useMean);
                if (r is null) { failed.Add(Path.GetFileName(folders[i])); continue; }
                if (System.Linq.Enumerable.Contains(built, r, StringComparer.OrdinalIgnoreCase))
                    log.Warn($"{Path.GetFileName(r)} was written twice: subfolder {Path.GetFileName(folders[i])} has the same setup and date as an earlier one, so it replaced that master.");
                else built.Add(r);
            }
        });
        var result = built.Count > 0 ? built[^1] : null;
        if (multi && !token.IsCancellationRequested)
            log.Info($"Built {built.Count} of {folders.Count} masters" + (failed.Count > 0 ? $"; failed: {string.Join(", ", failed)}" : "") + ".");

        StopElapsedTimer();
        IsBuilding = false;
        _cts.Dispose(); _cts = null;
        if (result is not null)
        {
            LastOutput = result;
            Progress = 100;
            if (multi && (built.Count > 1 || failed.Count > 0))
            {
                Status = $"{(failed.Count == 0 ? "✓" : "⚠")}  Saved {built.Count} of {folders.Count} masters"; StatusBrush = failed.Count == 0 ? ProcessingViewModel.BrushOk : ProcessingViewModel.BrushWarn;
            }
            else { Status = $"✓  Saved {Path.GetFileName(result)}"; StatusBrush = ProcessingViewModel.BrushOk; }
            log.Info("Master build DONE");
        }
        else
        {
            Status = "✗  Master build failed or was cancelled"; StatusBrush = ProcessingViewModel.BrushErr;
            log.Warn("Master build FAILED or was cancelled");
        }
        log.Info(new string('=', 60));
    }

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    public void Shutdown()
    {
        _cts?.Cancel();
        SaveSettings();
    }

    /// <summary>Logs to the app's activity log and to this tab's own log panel.</summary>
    private sealed class TeeLog : IActivityLog
    {
        private readonly MasterFramesViewModel _vm;
        public TeeLog(MasterFramesViewModel vm) => _vm = vm;

        public void Log(LogLevel level, string message)
        {
            ActivityLogService.Instance.Log(level, message);
            var brush = level switch
            {
                LogLevel.Success => ProcessingViewModel.BrushOk,
                LogLevel.Warning => ProcessingViewModel.BrushWarn,
                LogLevel.Error => ProcessingViewModel.BrushErr,
                LogLevel.Detail => ProcessingViewModel.BrushHint,
                _ => ProcessingViewModel.BrushFg,
            };
            var line = new LogLine($"[{DateTime.Now:HH:mm:ss}]  {level.Tag(),-8}  {message}", brush);
            Dispatcher.UIThread.Post(() =>
            {
                _vm.Lines.Add(line);
                while (_vm.Lines.Count > 2000) _vm.Lines.RemoveAt(0);
            });
        }
    }
}
