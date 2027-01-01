using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>One line in the Run tab's Activity Log or Errors &amp; Warnings panel.</summary>
public sealed record LogLine(string Text, IBrush Brush);

public enum ScheduleChoice { Cancel, Now, Tomorrow }

/// <summary>Backs the Data, Plate Solve and Run tabs — everything a Monitor or Process Existing
/// Files run needs, ported from the 2.x App class.</summary>
public partial class ProcessingViewModel : ViewModelBase
{
    public static readonly IBrush BrushFg = new SolidColorBrush(Color.Parse("#eceff4"));
    public static readonly IBrush BrushAccent = new SolidColorBrush(Color.Parse("#88c0d0"));
    public static readonly IBrush BrushHint = new SolidColorBrush(Color.Parse("#8892a0"));
    public static readonly IBrush BrushOk = new SolidColorBrush(Color.Parse("#a3be8c"));
    public static readonly IBrush BrushWarn = new SolidColorBrush(Color.Parse("#ebcb8b"));
    public static readonly IBrush BrushErr = new SolidColorBrush(Color.Parse("#bf616a"));

    private const int MaxLogLines = 5000;
    private readonly AppConfig _cfg = ConfigService.Current;
    private readonly IActivityLog _log = ActivityLogService.Instance;

    // ── Dialog / picker hooks (set by MainWindow) ─────────────────────────────────────────
    public Func<string, string?, Task<string?>>? PickFolderFunc { get; set; }
    public Func<string, string?, bool, Task<string?>>? PickFileFunc { get; set; }   // title, start, fitsFilter
    public Func<string, string, Task>? ShowErrorFunc { get; set; }
    public Func<string, Task<ScheduleChoice>>? AskStartPassedFunc { get; set; }
    /// <summary>#15: shows the header mismatches before a batch; true = Proceed anyway.</summary>
    public Func<IReadOnlyList<string>, Task<bool>>? ConfirmMismatchesFunc { get; set; }
    public Action<string>? OpenUrlAction { get; set; }

    public ProcessingViewModel()
    {
        _inputDir = _cfg.InputDir;
        _outputDir = _cfg.OutputDir;
        _filterSubfolders = _cfg.FilterSubfolders;
        LoadCompressionFromConfig();
        _useNightPlan = _cfg.UseNightPlan;
        foreach (var r in _cfg.NightPlan ?? new()) PlanRows.Add(new NightPlanRowViewModel(this, r));
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsEditable))
                foreach (var r in PlanRows) r.Editable = SettingsEditable;
        };
        _calEnabled = _cfg.CalEnabled;
        _useMasterFiles = _cfg.UseMasterFiles;
        _darksEnabled = _cfg.DarksEnabled;
        _flatsEnabled = _cfg.FlatsEnabled;
        _biasEnabled = _cfg.BiasEnabled;
        _darkFlatsEnabled = _cfg.DarkFlatsEnabled;
        _darkLibrary = _cfg.DarkLibrary;
        _flatLibrary = _cfg.FlatLibrary;
        _scaleDarks = _cfg.ScaleDarks;
        _rawCombineMean = _cfg.RawCombineMean;
        _plateSolveEnabled = _cfg.PlateSolveEnabled;
        _primarySolver = NormalizeSolver(_cfg.PrimarySolver);
        _fallbackSolver = _cfg.FallbackSolver == SolverNames.Other(_primarySolver) ? _cfg.FallbackSolver : SolverNames.None;
        _searchRadiusText = PyFloatText(_cfg.SearchRadius);
        _blindRetry = _cfg.BlindRetry;
        _scheduleStartEnabled = _cfg.ScheduleStartEnabled;
        _scheduleStartTime = _cfg.ScheduleStartTime;
        _scheduleStopEnabled = _cfg.ScheduleStopEnabled;
        _scheduleStopTime = _cfg.ScheduleStopTime;
        RefreshSolverStatus();

        // #19: keep the status line under each master current.
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DarksPath) or nameof(FlatsPath) or nameof(DarkFlatsPath) or nameof(BiasPath)
                or nameof(DarksEnabled) or nameof(FlatsEnabled) or nameof(DarkFlatsEnabled) or nameof(BiasEnabled)
                or nameof(UseMasterFiles) or nameof(DarkLibrary) or nameof(FlatLibrary) or nameof(ScaleDarks) or nameof(CalEnabled))
                RefreshMasterStatus();
        };
        RefreshMasterStatus();

        ActivityLogService.Instance.LineAdded += OnLogLine;

        InitOrbit();

        _ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _ticker.Tick += (_, _) => OnTick();
        _ticker.Start();
    }

    private static string PyFloatText(double v) => Core.Fits.PyFloat.Repr(v);

    // ── Master status lines (#19) ─────────────────────────────────────────────────────────

    [ObservableProperty] private string _darksStatus = "";
    [ObservableProperty] private string _flatsStatus = "";
    [ObservableProperty] private string _darkFlatsStatus = "";
    [ObservableProperty] private string _biasStatus = "";
    private int _statusGen;

    /// <summary>Re-reads the masters' headers (in the background, after a short pause so typing a
    /// path doesn't read on every key) and updates the line under each box. Also called when the
    /// window is activated, so files moved outside the app show up.</summary>
    public void RefreshMasterStatus()
    {
        int gen = System.Threading.Interlocked.Increment(ref _statusGen);
        bool cal = CalEnabled, master = UseMasterFiles, scale = ScaleDarks, dfOn = FlatsEnabled && DarkFlatsEnabled;
        var d = (on: cal && DarksEnabled, path: DarksPath, lib: UsingDarkLibrary);
        var f = (on: cal && FlatsEnabled, path: FlatsPath, lib: UsingFlatLibrary);
        var df = (on: cal && dfOn, path: DarkFlatsPath, lib: UsingFlatLibrary);
        var b = (on: cal && BiasEnabled, path: BiasPath);
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);
            if (gen != _statusGen) return;
            string K(bool on, Func<string> make) => on ? make() : "";
            var ds = K(d.on, () => Core.Calibration.MasterStatus.Describe(d.path, Core.Calibration.MasterStatus.Kind.Dark, master, d.lib));
            var fs = K(f.on, () => Core.Calibration.MasterStatus.Describe(f.path, Core.Calibration.MasterStatus.Kind.Flat, master, f.lib, darkFlatsTicked: dfOn));
            var dfs = K(df.on, () => Core.Calibration.MasterStatus.Describe(df.path, Core.Calibration.MasterStatus.Kind.DarkFlat, master, df.lib));
            var bs = K(b.on, () => Core.Calibration.MasterStatus.Describe(b.path, Core.Calibration.MasterStatus.Kind.Bias, master, false, scalingBias: scale));
            // A flat library's flats are checked one by one at run time.
            if (f.lib && fs.StartsWith("⚠") && fs.Contains("dark-flat")) fs = "✓" + fs[1..];
            Dispatcher.UIThread.Post(() =>
            {
                if (gen != _statusGen) return;
                DarksStatus = ds; FlatsStatus = fs; DarkFlatsStatus = dfs; BiasStatus = bs;
            });
        });
    }

    // ── Directories ───────────────────────────────────────────────────────────────────────
    [ObservableProperty] private string _inputDir = "";
    [ObservableProperty] private string _outputDir = "";
    /// <summary>Calibrated lights go into Calibrated\&lt;filter&gt;\.</summary>
    [ObservableProperty] private bool _filterSubfolders;

    // ── Issues #30/#31: compressed output ──
    private static readonly string[] CompressionTexts =
    {
        "None: plain .fits (uncompressed)",
        "RICE_1: NASA-preferred, HEASARC's recommended standard (fpack default)",
        "GZIP_2: a little smaller, slower to open",
        "GZIP_1: slow to write, larger; not recommended",
    };
    private static readonly string[] CompressionCodes = { "None", "RICE_1", "GZIP_2", "GZIP_1" };
    private static readonly string[] DitherTexts =
    {
        "SUBTRACTIVE_DITHER_2: dithered, exact zeros kept (recommended)",
        "SUBTRACTIVE_DITHER_1: dithered",
        "NO_DITHER: plain rounding (not recommended)",
    };
    private static readonly string[] DitherCodes = { "SUBTRACTIVE_DITHER_2", "SUBTRACTIVE_DITHER_1", "NO_DITHER" };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompressionOn), nameof(LosslessAllowed), nameof(RoundingOn), nameof(CompressionSummary))]
    private int _compressionIndex;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RoundingOn), nameof(CompressionSummary))] private bool _compressLossless;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CompressionSummary))] private string _quantizeText = "16";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CompressionSummary))] private int _ditherIndex;

    public IReadOnlyList<string> CompressionChoices => CompressionTexts;
    public IReadOnlyList<string> DitherChoices => DitherTexts;
    public bool CompressionOn => CompressionIndex > 0;
    /// <summary>RICE_1 can't store floats without rounding; GZIP can.</summary>
    public bool LosslessAllowed => CompressionIndex >= 2;
    public bool RoundingOn => CompressionOn && !(LosslessAllowed && CompressLossless);

    partial void OnCompressionIndexChanged(int value)
    {
        if (!LosslessAllowed && CompressLossless) CompressLossless = false;
    }

    public string CompressionSummary
    {
        get
        {
            if (!CompressionOn) return "Calibrated lights are saved as <frame>_CAL.fits.";
            var o = BuildCompression();
            return o is null
                ? "⚠  The rounding level must be a number from 1 to 1000."
                : $"Calibrated lights are saved as <frame>_CAL.fits.fz ({o.Describe()}). Each file is read back and checked before the uncompressed copy is deleted.";
        }
    }

    private void LoadCompressionFromConfig()
    {
        CompressionIndex = Math.Max(0, Array.IndexOf(CompressionCodes, _cfg.OutputCompression ?? "None"));
        CompressLossless = _cfg.CompressLossless && LosslessAllowed;
        QuantizeText = (_cfg.QuantizeLevel > 0 ? _cfg.QuantizeLevel : 16).ToString("0.###", CultureInfo.InvariantCulture);
        DitherIndex = Math.Max(0, Array.IndexOf(DitherCodes, _cfg.QuantizeDither ?? ""));
    }

    private double? ParseQuantize() =>
        double.TryParse(QuantizeText.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var q)
        && q >= 1 && q <= 1000 ? q : null;

    /// <summary>The output compression, null when off (or the level is invalid).</summary>
    private FzOptions? BuildCompression()
    {
        if (!CompressionOn) return null;
        var type = CompressionIndex switch { 1 => FzType.Rice1, 2 => FzType.Gzip2, _ => FzType.Gzip1 };
        if (LosslessAllowed && CompressLossless) return new FzOptions { Type = type, QuantizeLevel = 0 };
        if (ParseQuantize() is not double q) return null;
        var dither = DitherIndex switch { 1 => FzDither.SubtractiveDither1, 2 => FzDither.NoDither, _ => FzDither.SubtractiveDither2 };
        return new FzOptions { Type = type, QuantizeLevel = q, Dither = dither };
    }

    // ── Batch (Run tab): several folders in one run ─────────────────────────────────
    /// <summary>Monitor, Process Existing Files and Check Masters use the Batch's folders
    /// instead of the Data tab's Input/Output Directory.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UseSingleFolder))] private bool _useNightPlan;
    public bool UseSingleFolder { get => !UseNightPlan; set => UseNightPlan = !value; }
    public ObservableCollection<NightPlanRowViewModel> PlanRows { get; } = new();

    [RelayCommand]
    private void AddPlanRow() => PlanRows.Add(new NightPlanRowViewModel(this) { Editable = SettingsEditable });

    internal void RemovePlanRow(NightPlanRowViewModel r) { if (SettingsEditable) PlanRows.Remove(r); }

    internal void MovePlanRow(NightPlanRowViewModel r, int by)
    {
        int i = PlanRows.IndexOf(r), j = i + by;
        if (SettingsEditable && i >= 0 && j >= 0 && j < PlanRows.Count) PlanRows.Move(i, j);
    }

    private List<NightPlanRowViewModel> EnabledPlanRows() => PlanRows.Where(r => r.Enabled).ToList();

    [RelayCommand]
    private async Task BrowseInput()
    {
        if (PickFolderFunc is null) return;
        var d = await PickFolderFunc("Choose the Input Directory", Directory.Exists(InputDir) ? InputDir : null);
        if (d is null) return;
        var old = InputDir;
        InputDir = d;
        // Same as 2.x: the Output Directory follows the Input Directory until set separately.
        if (string.IsNullOrWhiteSpace(OutputDir) || OutputDir == old) OutputDir = d;
    }

    [RelayCommand]
    private async Task BrowseOutput()
    {
        if (PickFolderFunc is null) return;
        var d = await PickFolderFunc("Choose the Output Directory", Directory.Exists(OutputDir) ? OutputDir : null);
        if (d is not null) OutputDir = d;
    }

    // ── Calibration ───────────────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _calEnabled;
    [ObservableProperty] private bool _useMasterFiles;
    [ObservableProperty] private bool _darksEnabled;
    [ObservableProperty] private bool _flatsEnabled;
    [ObservableProperty] private bool _biasEnabled;
    [ObservableProperty] private bool _darkFlatsEnabled;
    [ObservableProperty] private bool _darkLibrary;
    [ObservableProperty] private bool _flatLibrary;
    [ObservableProperty] private bool _scaleDarks;
    /// <summary>Issue #22: Raw frame folders combine with a clipped mean (false = median).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RawCombineMedian))] private bool _rawCombineMean;
    public bool RawCombineMedian { get => !RawCombineMean; set => RawCombineMean = !value; }

    partial void OnUseMasterFilesChanged(bool value)
    {
        // Each field remembers its folder (raw frames) and its file (master) separately; the box
        // shows whichever the current choice uses.
        OnPropertyChanged(nameof(DarksPath));
        OnPropertyChanged(nameof(FlatsPath));
        OnPropertyChanged(nameof(BiasPath));
        OnPropertyChanged(nameof(DarkFlatsPath));
        OnPropertyChanged(nameof(PathKindLabel));
        OnPropertyChanged(nameof(PathWatermark));
        OnPropertyChanged(nameof(DarksWatermark));
        OnPropertyChanged(nameof(UsingDarkLibrary));
        OnFlatLibraryChanged(FlatLibrary);
    }

    partial void OnFlatLibraryChanged(bool value)
    {
        OnPropertyChanged(nameof(FlatsPath));
        OnPropertyChanged(nameof(DarkFlatsPath));
        OnPropertyChanged(nameof(FlatsWatermark));
        OnPropertyChanged(nameof(DarkFlatsWatermark));
        OnPropertyChanged(nameof(UsingFlatLibrary));
    }

    /// <summary>The Flats box holds a library folder (Master files mode with the flat library ticked, #17).</summary>
    public bool UsingFlatLibrary => UseMasterFiles && FlatLibrary;
    public string FlatsWatermark => UsingFlatLibrary ? "a folder of master flats (one per filter)" : PathWatermark;
    public string DarkFlatsWatermark => UsingFlatLibrary ? "a master dark-flat file, or a folder of master dark-flats" : PathWatermark;

    partial void OnDarkLibraryChanged(bool value)
    {
        OnPropertyChanged(nameof(DarksPath));
        OnPropertyChanged(nameof(DarksWatermark));
        OnPropertyChanged(nameof(UsingDarkLibrary));
    }

    /// <summary>The Darks box holds a library folder (Master files mode with the library ticked).</summary>
    public bool UsingDarkLibrary => UseMasterFiles && DarkLibrary;
    public string DarksWatermark => UsingDarkLibrary ? "a folder of master darks (the library)" : PathWatermark;

    public string PathKindLabel => UseMasterFiles ? "master file" : "raw frames folder";
    public string PathWatermark => UseMasterFiles ? "a master FITS file" : "a folder of raw calibration frames";

    public string DarksPath
    {
        get => UsingDarkLibrary ? _cfg.DarksLibraryDir : UseMasterFiles ? _cfg.DarksMasterFile : _cfg.DarksDir;
        set
        {
            if (UsingDarkLibrary) _cfg.DarksLibraryDir = value;
            else if (UseMasterFiles) _cfg.DarksMasterFile = value;
            else _cfg.DarksDir = value;
            OnPropertyChanged();
        }
    }
    public string DarkFlatsPath
    {
        get => UsingFlatLibrary ? _cfg.DarkFlatsLibraryPath : UseMasterFiles ? _cfg.DarkFlatsMasterFile : _cfg.DarkFlatsDir;
        set
        {
            if (UsingFlatLibrary) _cfg.DarkFlatsLibraryPath = value;
            else if (UseMasterFiles) _cfg.DarkFlatsMasterFile = value;
            else _cfg.DarkFlatsDir = value;
            OnPropertyChanged();
        }
    }
    public string FlatsPath
    {
        get => UsingFlatLibrary ? _cfg.FlatsLibraryDir : UseMasterFiles ? _cfg.FlatsMasterFile : _cfg.FlatsDir;
        set
        {
            if (UsingFlatLibrary) _cfg.FlatsLibraryDir = value;
            else if (UseMasterFiles) _cfg.FlatsMasterFile = value;
            else _cfg.FlatsDir = value;
            OnPropertyChanged();
        }
    }
    public string BiasPath
    {
        get => UseMasterFiles ? _cfg.BiasMasterFile : _cfg.BiasDir;
        set { if (UseMasterFiles) _cfg.BiasMasterFile = value; else _cfg.BiasDir = value; OnPropertyChanged(); }
    }

    /// <summary>Opens the "Set Up Scaled Darks" wizard (set by MainWindow).</summary>
    public Action? OpenScaledDarksWizard { get; set; }
    [RelayCommand] private void SetUpScaledDarks() => OpenScaledDarksWizard?.Invoke();

    [RelayCommand]
    private async Task BrowseDarks()
    {
        if (UsingDarkLibrary)
        {
            if (PickFolderFunc is null) return;
            var d = await PickFolderFunc("Select the dark library (a folder of master darks)", Directory.Exists(DarksPath) ? DarksPath : null);
            if (d is not null) DarksPath = d;
        }
        else await BrowseCal("dark", () => DarksPath, v => DarksPath = v);
    }
    [RelayCommand]
    private async Task BrowseDarkFlats()
    {
        if (UsingFlatLibrary)
        {
            // With the flat library: a folder of master dark-flats (one per flat exposure). A single
            // master dark-flat file can be typed or pasted into the box.
            if (PickFolderFunc is null) return;
            var cur = DarkFlatsPath.Trim();
            var start = Directory.Exists(cur) ? cur : File.Exists(cur) ? Path.GetDirectoryName(cur) : null;
            var d = await PickFolderFunc("Select the folder of master dark-flats (one per flat exposure)", start);
            if (d is not null) DarkFlatsPath = d;
        }
        else await BrowseCal("dark-flat", () => DarkFlatsPath, v => DarkFlatsPath = v);
    }
    [RelayCommand]
    private async Task BrowseFlats()
    {
        if (UsingFlatLibrary)
        {
            if (PickFolderFunc is null) return;
            var d = await PickFolderFunc("Select the flat library (a folder of master flats, one per filter)", Directory.Exists(FlatsPath) ? FlatsPath : null);
            if (d is not null) FlatsPath = d;
        }
        else await BrowseCal("flat", () => FlatsPath, v => FlatsPath = v);
    }
    [RelayCommand] private Task BrowseBias() => BrowseCal("bias", () => BiasPath, v => BiasPath = v);

    private async Task BrowseCal(string kind, Func<string> get, Action<string> set)
    {
        var current = get().Trim();
        if (UseMasterFiles)
        {
            if (PickFileFunc is null) return;
            string? start = null;
            try { var p = Path.GetDirectoryName(current); if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) start = p; } catch { }
            var f = await PickFileFunc($"Select the master {kind} FITS file", start, true);
            if (f is not null) set(f);
        }
        else
        {
            if (PickFolderFunc is null) return;
            var d = await PickFolderFunc($"Select the folder of raw {kind} frames", Directory.Exists(current) ? current : null);
            if (d is not null) set(d);
        }
    }

    // ── Plate solve ───────────────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _plateSolveEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAstap), nameof(UsesStarFix))]
    private string _primarySolver = SolverNames.Astap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAstap), nameof(UsesStarFix))]
    private string _fallbackSolver = SolverNames.None;

    public static string[] PrimaryChoices { get; } = { SolverNames.Astap, SolverNames.StarFix };
    public static string[] FallbackChoices { get; } = { SolverNames.None, SolverNames.Astap, SolverNames.StarFix };

    public bool UsesAstap => PrimarySolver == SolverNames.Astap || FallbackSolver == SolverNames.Astap;
    public bool UsesStarFix => PrimarySolver == SolverNames.StarFix || FallbackSolver == SolverNames.StarFix;

    [ObservableProperty] private string _searchRadiusText = "0.5";
    [ObservableProperty] private bool _blindRetry;
    [ObservableProperty] private string _astapStatus = "";
    [ObservableProperty] private string _catalogStatus = "";
    [ObservableProperty] private string _starFixStatus = "";
    [ObservableProperty] private string _starFixCatalogStatus = "";

    private static string NormalizeSolver(string? s) => s == SolverNames.StarFix ? SolverNames.StarFix : SolverNames.Astap;

    private bool _swapping;

    // Choosing the fallback's solver as primary swaps them; choosing the primary's solver as
    // fallback swaps them too, so the two can never be the same.
    partial void OnPrimarySolverChanged(string? oldValue, string newValue)
    {
        if (_swapping) return;
        _swapping = true;
        if (FallbackSolver == newValue) FallbackSolver = NormalizeSolver(oldValue);
        _swapping = false;
    }

    partial void OnFallbackSolverChanged(string? oldValue, string newValue)
    {
        if (_swapping) return;
        _swapping = true;
        if (newValue == PrimarySolver) PrimarySolver = SolverNames.Other(newValue);
        _swapping = false;
    }

    /// <summary>Re-reads the solver locations (after Tools → Settings → Plate Solvers is saved).</summary>
    public void RefreshSolverStatus()
    {
        var exe = _cfg.AstapExe.Trim();
        if (exe.Length == 0) { AstapStatus = "⚠  ASTAP is not set up — Tools → Settings → Plate Solvers"; CatalogStatus = ""; }
        else if (!File.Exists(exe)) { AstapStatus = $"⚠  ASTAP not found at {exe} — Tools → Settings → Plate Solvers"; CatalogStatus = ""; }
        else { AstapStatus = $"✓  ASTAP: {exe}"; CatalogStatus = AstapSolver.CheckCatalog(exe).Message; }

        var sf = _cfg.StarFixDir.Trim();
        if (sf.Length == 0) { StarFixStatus = "⚠  StarFix is not set up — Tools → Settings → Plate Solvers"; StarFixCatalogStatus = ""; }
        else if (!StarFixSolver.IsValidInstall(sf)) { StarFixStatus = $"⚠  StarFix's solver not found in {sf} — Tools → Settings → Plate Solvers"; StarFixCatalogStatus = ""; }
        else { StarFixStatus = $"✓  StarFix: {sf}"; StarFixCatalogStatus = StarFixSolver.CheckCatalog().Message; }
    }

    private double ParseRadius()
    {
        var s = (SearchRadiusText ?? "").Trim().Replace(',', '.');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : 0.5;
    }

    // ── Run: schedule, status, counters ───────────────────────────────────────────────────
    [ObservableProperty] private bool _scheduleStartEnabled;
    [ObservableProperty] private string _scheduleStartTime = "20:00";
    [ObservableProperty] private bool _scheduleStopEnabled;
    [ObservableProperty] private string _scheduleStopTime = "06:00";
    [ObservableProperty] private string _stopStatus = "";

    [ObservableProperty] private string _status = "● Idle";
    [ObservableProperty] private IBrush _statusBrush = BrushHint;
    [ObservableProperty] private string _calCounter = "0 of 0";
    [ObservableProperty] private string _calFailed = "0";
    [ObservableProperty] private string _psCounter = "0 of 0";
    [ObservableProperty] private string _psFailed = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartMonitor), nameof(CanStopMonitor), nameof(CanStartBatch), nameof(IsBusy), nameof(SettingsEditable))]
    private bool _isMonitoring;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartMonitor), nameof(CanStopMonitor), nameof(CanStartBatch), nameof(IsBusy), nameof(SettingsEditable))]
    private bool _isArmed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartMonitor), nameof(CanStartBatch), nameof(CanCancelBatch), nameof(IsBusy), nameof(SettingsEditable))]
    private bool _isBatchRunning;

    public bool CanStartMonitor => !IsMonitoring && !IsArmed && !IsBatchRunning;
    public bool CanStopMonitor => IsMonitoring || IsArmed;
    public bool CanStartBatch => !IsMonitoring && !IsArmed && !IsBatchRunning;
    public bool CanCancelBatch => IsBatchRunning;
    public bool IsBusy => IsMonitoring || IsArmed || IsBatchRunning;
    /// <summary>An Orbit session is open. It doesn't lock the settings: it keeps the ones it was opened with.</summary>
    public bool HasOpenSessions => _sessions.AnyOpen;
    /// <summary>Folders and masters can't change under a running Monitor or batch.</summary>
    public bool SettingsEditable => !IsBusy;

    public ObservableCollection<LogLine> ActivityLines { get; } = new();
    public ObservableCollection<LogLine> ErrorLines { get; } = new();

    private void SetStatus(string text, IBrush brush) { Status = text; StatusBrush = brush; }

    private void OnLogLine(LogLevel level, string line)
    {
        void Add()
        {
            var brush = level switch
            {
                LogLevel.Success => BrushOk,
                LogLevel.Warning => BrushWarn,
                LogLevel.Error => BrushErr,
                LogLevel.Detail => BrushHint,
                _ => BrushFg,
            };
            var l = new LogLine(line, brush);
            ActivityLines.Add(l);
            while (ActivityLines.Count > MaxLogLines) ActivityLines.RemoveAt(0);
            if (level is LogLevel.Warning or LogLevel.Error)
            {
                ErrorLines.Add(l);
                while (ErrorLines.Count > MaxLogLines) ErrorLines.RemoveAt(0);
            }
        }
        if (Dispatcher.UIThread.CheckAccess()) Add(); else Dispatcher.UIThread.Post(Add);
    }

    [RelayCommand] private void ClearErrors() => ErrorLines.Clear();
    [RelayCommand] private void ClearActivity() => ActivityLines.Clear();

    // ── Settings persistence ──────────────────────────────────────────────────────────────
    public void SaveSettings()
    {
        _cfg.InputDir = InputDir.Trim();
        _cfg.OutputDir = OutputDir.Trim();
        _cfg.FilterSubfolders = FilterSubfolders;
        _cfg.OutputCompression = CompressionCodes[Math.Clamp(CompressionIndex, 0, CompressionCodes.Length - 1)];
        _cfg.CompressLossless = CompressLossless;
        if (ParseQuantize() is double q) _cfg.QuantizeLevel = q;
        _cfg.QuantizeDither = DitherCodes[Math.Clamp(DitherIndex, 0, DitherCodes.Length - 1)];
        _cfg.UseNightPlan = UseNightPlan;
        _cfg.NightPlan = PlanRows.Select(r => r.ToConfig()).ToList();
        _cfg.CalEnabled = CalEnabled;
        _cfg.UseMasterFiles = UseMasterFiles;
        _cfg.DarksEnabled = DarksEnabled;
        _cfg.FlatsEnabled = FlatsEnabled;
        _cfg.BiasEnabled = BiasEnabled;
        _cfg.DarkFlatsEnabled = DarkFlatsEnabled;
        _cfg.DarkLibrary = DarkLibrary;
        _cfg.FlatLibrary = FlatLibrary;
        _cfg.ScaleDarks = ScaleDarks;
        _cfg.RawCombineMean = RawCombineMean;
        _cfg.PlateSolveEnabled = PlateSolveEnabled;
        _cfg.PrimarySolver = PrimarySolver;
        _cfg.FallbackSolver = FallbackSolver;
        _cfg.SearchRadius = ParseRadius();
        _cfg.BlindRetry = BlindRetry;
        _cfg.ScheduleStartEnabled = ScheduleStartEnabled;
        _cfg.ScheduleStartTime = ScheduleStartTime.Trim();
        _cfg.ScheduleStopEnabled = ScheduleStopEnabled;
        _cfg.ScheduleStopTime = ScheduleStopTime.Trim();
        ConfigService.Save();
    }

    /// <summary>Re-reads every field from the config (after File → Import 2.x Settings).</summary>
    public void ReloadFromConfig()
    {
        InputDir = _cfg.InputDir; OutputDir = _cfg.OutputDir; FilterSubfolders = _cfg.FilterSubfolders;
        LoadCompressionFromConfig();
        UseNightPlan = _cfg.UseNightPlan;
        PlanRows.Clear();
        foreach (var r in _cfg.NightPlan ?? new()) PlanRows.Add(new NightPlanRowViewModel(this, r) { Editable = SettingsEditable });
        CalEnabled = _cfg.CalEnabled; UseMasterFiles = _cfg.UseMasterFiles;
        DarksEnabled = _cfg.DarksEnabled; FlatsEnabled = _cfg.FlatsEnabled; BiasEnabled = _cfg.BiasEnabled;
        DarkFlatsEnabled = _cfg.DarkFlatsEnabled; DarkLibrary = _cfg.DarkLibrary; FlatLibrary = _cfg.FlatLibrary; ScaleDarks = _cfg.ScaleDarks; RawCombineMean = _cfg.RawCombineMean;
        OnPropertyChanged(nameof(DarksPath)); OnPropertyChanged(nameof(FlatsPath)); OnPropertyChanged(nameof(BiasPath)); OnPropertyChanged(nameof(DarkFlatsPath));
        PlateSolveEnabled = _cfg.PlateSolveEnabled;
        _swapping = true;
        PrimarySolver = NormalizeSolver(_cfg.PrimarySolver);
        FallbackSolver = _cfg.FallbackSolver == SolverNames.Other(PrimarySolver) ? _cfg.FallbackSolver : SolverNames.None;
        _swapping = false;
        RefreshSolverStatus();
        SearchRadiusText = PyFloatText(_cfg.SearchRadius); BlindRetry = _cfg.BlindRetry;
        ScheduleStartEnabled = _cfg.ScheduleStartEnabled; ScheduleStartTime = _cfg.ScheduleStartTime;
        ScheduleStopEnabled = _cfg.ScheduleStopEnabled; ScheduleStopTime = _cfg.ScheduleStopTime;
    }

    // ── Validation (same checks and wording as 2.x) ───────────────────────────────────────
    private List<string> Validate(bool batch)
    {
        var errors = new List<string>();
        if (UseNightPlan)
        {
            var rows = EnabledPlanRows();
            if (rows.Count == 0)
                errors.Add("• The Batch has no ticked rows: add a row (Add Row) or tick one, or choose 'Data tab folders'.");
            foreach (var r in rows)
            {
                if (r.InputDir.Trim().Length == 0) errors.Add($"• Batch row '{r.DisplayName}': choose its input folder.");
                if (r.OutputDir.Trim().Length == 0) errors.Add($"• Batch row '{r.DisplayName}': choose its output folder.");
            }
            // A folder that doesn't exist yet is fine: Monitor waits for it, Process Existing Files skips it.
        }
        else
        {
            var watch = InputDir.Trim();
            if (watch.Length == 0 || !Directory.Exists(watch))
                errors.Add("• Input Directory does not exist or is not set.");
            if (OutputDir.Trim().Length == 0)
                errors.Add("• Output Directory is not set.");
        }
        errors.AddRange(SetupErrors(nothingToDo: batch));
        if (!CalEnabled && PlateSolveEnabled)
        {
            var folders = UseNightPlan
                ? EnabledPlanRows().Select(r => (r.DisplayName + ": ", r.InputDir.Trim(), r.OutputDir.Trim()))
                : [("", InputDir.Trim(), OutputDir.Trim())];
            foreach (var (label, inDir, outDir) in folders)
                if (CompressedInputError(label, inDir, outDir) is { } fz) errors.Add(fz);
        }
        if (!batch)
        {
            var watched = UseNightPlan ? EnabledPlanRows().Select(r => r.InputDir.Trim()) : [InputDir.Trim()];
            foreach (var s in _sessions.Watched().Where(s => watched.Any(w => w.Length > 0 && WatchSessions.Overlap(w, s.Folder))))
                errors.Add($"• The Orbit session '{s.Name}' is already watching {s.Folder}, so its frames would be calibrated twice.");
        }
        if (!batch && ScheduleStopEnabled && ParseClock(ScheduleStopTime) is null)
            errors.Add($"• Schedule Stop time '{ScheduleStopTime}' is not valid.  Please use HH:MM in 24-hour format.");
        return errors;
    }

    /// <summary>Solving in place edits the header, which a compressed frame can't take.</summary>
    private static string? CompressedInputError(string label, string inDir, string outDir) =>
        CalibrationPipeline.FirstCompressedInput(inDir, outDir) is { } fz
            ? $"• {label}Plate solving with Calibration off can't solve compressed (.fz) frames, and {inDir} has some (e.g. {Path.GetFileName(fz)}). " +
              "Turn Calibration on (the calibrated copy is solved), or solve uncompressed copies."
            : null;

    /// <summary>What is wrong with the solvers and masters chosen, whatever the folders.</summary>
    private List<string> SetupErrors(bool nothingToDo)
    {
        var errors = new List<string>();
        if (CalEnabled && RoundingOn && ParseQuantize() is null)
            errors.Add("• Data tab → Compress calibrated lights: the rounding level must be a number from 1 to 1000 (16 is recommended).");
        if (PlateSolveEnabled && UsesAstap && !File.Exists(_cfg.AstapExe.Trim()))
            errors.Add("• ASTAP is not set up (or not found). Set its executable in Tools → Settings → Plate Solvers, or choose another solver.");
        if (PlateSolveEnabled && UsesStarFix && !StarFixSolver.IsValidInstall(_cfg.StarFixDir))
            errors.Add("• StarFix is not set up (or not found). Set its install folder in Tools → Settings → Plate Solvers, or choose another solver.");
        if (CalEnabled)
        {
            bool anyCal = (DarksEnabled && DarksPath.Trim().Length > 0) ||
                          (FlatsEnabled && FlatsPath.Trim().Length > 0) ||
                          (BiasEnabled && BiasPath.Trim().Length > 0);
            if (!anyCal)
                errors.Add($"• Calibration is enabled but no Dark/Flat/Bias {(UseMasterFiles ? "files" : "folders")} are set.");
            if (ScaleDarks && !(DarksEnabled && DarksPath.Trim().Length > 0))
                errors.Add("• Dark scaling is on but no dark is set: tick Darks and choose one.");
            if (ScaleDarks && !(BiasEnabled && BiasPath.Trim().Length > 0))
                errors.Add("• Dark scaling needs a master bias: tick Bias and choose one (zero-second or shortest-exposure bias frames).");
            if (FlatsEnabled && DarkFlatsEnabled && DarkFlatsPath.Trim().Length == 0)
                errors.Add($"• Dark flats is ticked but no dark-flat {(UseMasterFiles ? "file" : "folder")} is set.");
        }
        if (nothingToDo && !CalEnabled && !PlateSolveEnabled)
            errors.Add("• Both Calibration and Platesolve are disabled — nothing to do.");
        return errors;
    }

    private PipelineOptions BuildOptions()
    {
        string? P(bool enabled, string path) => CalEnabled && enabled && path.Trim().Length > 0 ? path.Trim() : null;
        return new PipelineOptions
        {
            InputDir = InputDir.Trim(),
            OutputDir = OutputDir.Trim(),
            CalEnabled = CalEnabled,
            UseMasterFiles = UseMasterFiles,
            DarkPath = P(DarksEnabled, DarksPath),
            FlatPath = P(FlatsEnabled, FlatsPath),
            BiasPath = P(BiasEnabled, BiasPath),
            DarkFlatPath = P(DarkFlatsEnabled && FlatsEnabled, DarkFlatsPath),
            DarkLibrary = UsingDarkLibrary,
            FlatLibrary = UsingFlatLibrary,
            ScaleDarks = ScaleDarks,
            FilterSubfolders = CalEnabled && FilterSubfolders,
            OutputCompression = CalEnabled ? BuildCompression() : null,
            RawCombineMean = !UseMasterFiles && RawCombineMean,
            PlateSolveEnabled = PlateSolveEnabled,
            Solvers = new SolverSetup(PrimarySolver, FallbackSolver, _cfg.AstapExe.Trim(), _cfg.StarFixDir.Trim(), ParseRadius(), BlindRetry),
        };
    }

    private void LogRunHeader(string title, PipelineOptions o, IReadOnlyList<NightPlanRowViewModel>? planRows = null)
    {
        _log.Info(new string('=', 60));
        _log.Info(title);
        if (planRows is not null)
        {
            _log.Info($"  Batch       : {planRows.Count} folder{(planRows.Count == 1 ? "" : "s")}");
            foreach (var r in planRows)
                _log.Info($"    [{r.DisplayName}] {r.InputDir.Trim()}  →  {r.OutputDir.Trim()}");
        }
        else
        {
            _log.Info($"  Input dir   : {o.InputDir}");
            _log.Info($"  Output dir  : {o.OutputDir}");
        }
        if (o.FilterSubfolders) _log.Info("  Output      : a Calibrated subfolder for each filter");
        if (o.OutputCompression is { } fz) _log.Info($"  Compression : {fz.Describe()} → <frame>_CAL.fits.fz (each file verified)");
        _log.Info($"  Platesolve  : {(o.PlateSolveEnabled ? "ON" : "OFF")}");
        if (o.PlateSolveEnabled)
        {
            _log.Info($"  Solvers     : {o.Solvers.Describe()}");
            if (o.Solvers.UsesAstap) _log.Info($"  ASTAP       : {o.Solvers.AstapExe}");
            if (o.Solvers.UsesStarFix) _log.Info($"  StarFix     : {o.Solvers.StarFixDir}");
            _log.Info($"  Radius      : {PyFloatText(o.Solvers.SearchRadius)}°");
        }
        _log.Info($"  Calibration : {(o.CalEnabled ? "ON" : "OFF")}");
        if (o.CalEnabled)
        {
            _log.Info($"  Masters     : {(o.UseMasterFiles ? "master files" : $"built from raw frame folders (5σ clipped {(o.RawCombineMean ? "mean" : "median")})")}");
            _log.Info($"  Darks       : {o.DarkPath ?? "(disabled)"}");
            _log.Info($"  Flats       : {o.FlatPath ?? "(disabled)"}");
            _log.Info($"  Bias        : {o.BiasPath ?? "(disabled)"}");
            _log.Info($"  Dark flats  : {o.DarkFlatPath ?? "(none)"}");
            if (o.DarkLibrary) _log.Info("  Dark choice : library — the matching master dark for each light");
            if (o.FlatLibrary) _log.Info("  Flat choice : library — the master flat for each light's filter");
            _log.Info($"  Dark scaling: {(o.ScaleDarks ? "ON (bias + dark scaled down to each light's exposure)" : "off")}");
        }
    }

    private CalibrationPipeline NewPipeline(PipelineOptions o, bool ignoreWatching)
    {
        var p = new CalibrationPipeline(o, _log);
        p.StatusChanged += s => Dispatcher.UIThread.Post(() =>
        {
            if (ignoreWatching && s.StartsWith("● Watching", StringComparison.Ordinal)) return;
            if (p.IsCancelled) return;
            SetStatus(s, BrushAccent);
        });
        p.CountersChanged += (cal, ps) => Dispatcher.UIThread.Post(() =>
        {
            CalCounter = $"{cal.Done} of {cal.Total}"; CalFailed = cal.Failed.ToString(CultureInfo.InvariantCulture);
            PsCounter = $"{ps.Done} of {ps.Total}"; PsFailed = ps.Failed.ToString(CultureInfo.InvariantCulture);
        });
        CalCounter = "0 of 0"; CalFailed = "0"; PsCounter = "0 of 0"; PsFailed = "0";
        return p;
    }

    // ── Monitor ───────────────────────────────────────────────────────────────────────────
    private CalibrationPipeline? _monitor;
    private DateTime? _startTarget;
    private DateTime? _stopTarget;
    private string? _lastStopText;
    private readonly DispatcherTimer _ticker;

    [RelayCommand]
    private async Task StartMonitor()
    {
        if (!CanStartMonitor) return;
        var errors = Validate(batch: false);
        if (errors.Count > 0)
        {
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Cannot Start", "Please fix the following before starting:\n\n" + string.Join("\n", errors));
            return;
        }
        SaveSettings();

        if (ScheduleStartEnabled)
        {
            var t = ScheduleStartTime.Trim();
            var target = NextOccurrence(t);
            if (target is null)
            {
                if (ShowErrorFunc is not null)
                    await ShowErrorFunc("Invalid Schedule Time", $"'{t}' is not a valid time.\nPlease use HH:MM in 24-hour format.");
                return;
            }
            if (target.Value.Date != DateTime.Now.Date)
            {
                // The time has already passed today (it rolled to tomorrow) — ask rather than
                // silently scheduling a day ahead.
                var choice = AskStartPassedFunc is null ? ScheduleChoice.Tomorrow : await AskStartPassedFunc(t);
                // A session may have been opened on the folder while the question was on the screen.
                if (choice is ScheduleChoice.Now or ScheduleChoice.Tomorrow && Validate(batch: false) is { Count: > 0 } late)
                {
                    if (ShowErrorFunc is not null) await ShowErrorFunc("Cannot Start", string.Join("\n", late));
                    return;
                }
                if (choice == ScheduleChoice.Now) BeginMonitoring();
                else if (choice == ScheduleChoice.Tomorrow) ArmScheduledStart(target.Value);
            }
            else ArmScheduledStart(target.Value);
        }
        else BeginMonitoring();
    }

    private void ArmScheduledStart(DateTime target)
    {
        _startTarget = target;
        IsArmed = true;
        _log.Info($"Monitoring scheduled to start at {target:HH:mm} on {target:yyyy-MM-dd}");
        OnTick();
    }

    private void BeginMonitoring()
    {
        _startTarget = null;
        IsArmed = false;
        if (UseNightPlan) { BeginPlanMonitoring(); return; }
        var o = BuildOptions();
        try { Directory.CreateDirectory(o.OutputDir); }
        catch (Exception ex)
        {
            _log.Error($"Cannot create the Output Directory {o.OutputDir}: {ex.Message}");
            SetStatus("✗ Cannot create the Output Directory", BrushErr);
            return;
        }
        var p = NewPipeline(o, ignoreWatching: false);
        p.StopRequested += reason => Dispatcher.UIThread.Post(() =>
        {
            if (_monitor != p) return;
            StopMonitorCore();
            SetStatus(reason, BrushErr);
        });
        _monitor = p;
        IsMonitoring = true;
        SetStatus("● Watching", BrushAccent);
        LogRunHeader("Monitoring STARTED", o);
        StartElapsedTimer();

        if (ScheduleStopEnabled) { _lastStopText = null; _stopTarget = null; OnTick(); }

        _ = Task.Run(async () =>
        {
            bool ok = p.BuildMasters();
            if (p.IsCancelled) return;
            if (!ok)
            {
                // A configured master is missing or unreadable: stop watching rather than
                // calibrate new frames without it.
                Dispatcher.UIThread.Post(() =>
                {
                    if (_monitor != p) return;
                    StopMonitorCore();
                    SetStatus("✗ Missing calibration master", BrushErr);
                });
                return;
            }
            p.StartWatching();
            await p.ScanExistingAsync();
            Dispatcher.UIThread.Post(() => { if (_monitor == p && !p.IsCancelled) SetStatus("● Watching", BrushAccent); });
        });
    }

    [RelayCommand]
    private void StopMonitor()
    {
        if (!CanStopMonitor) return;
        if (IsArmed && !IsMonitoring)
        {
            _startTarget = null;
            IsArmed = false;
            _log.Info("Scheduled start cancelled.");
            SetStatus("● Idle", BrushHint);
            return;
        }
        StopMonitorCore();
    }

    private void StopMonitorCore()
    {
        _startTarget = null;
        _stopTarget = null;
        IsArmed = false;
        var p = _monitor;
        _monitor = null;
        p?.Cancel();
        // A Batch's hub processes nothing itself; its rows' summaries come from CancelPlanRuns.
        int skipped = p?.Skipped ?? 0;
        if (p is not null && !UseNightPlan && p.Summary() is { Length: > 0 } sum) _log.Info("Summary: " + sum);
        CancelPlanRuns(RowState.Ended);
        IsMonitoring = false;
        StopStatus = "";
        StopElapsedTimer();
        SetStatus("● Idle" + SkippedNote(skipped), skipped > 0 ? BrushWarn : BrushHint);
        _log.Info("Monitoring STOPPED");
        _log.Info(new string('=', 60));
        SaveSettings();
        // Not disposed here: a frame already being calibrated or solved finishes on its own and
        // then sees the cancellation.
    }

    private void OnTick()
    {
        var now = DateTime.Now;
        if (IsArmed && _startTarget is DateTime st)
        {
            var remaining = st - now;
            if (remaining <= TimeSpan.Zero) { BeginMonitoring(); }
            else SetStatus($"⏰  Starts at {st:HH:mm} (in {Countdown(remaining)})", BrushAccent);
        }

        if (IsMonitoring && ScheduleStopEnabled)
        {
            // Re-derive the stop target only when the text changes — re-parsing every tick would
            // roll it to tomorrow the instant "now" reached it, silently cancelling today's stop.
            var text = ScheduleStopTime.Trim();
            if (text != _lastStopText)
            {
                var t = NextOccurrence(text);
                if (t is not null)
                {
                    _log.Info($"Scheduled stop {(_lastStopText is null ? "set" : "updated")} to {t.Value:HH:mm} on {t.Value:yyyy-MM-dd}");
                    _stopTarget = t;
                }
                _lastStopText = text;
            }
            if (_stopTarget is DateTime et)
            {
                var remaining = et - now;
                if (remaining <= TimeSpan.Zero) { StopMonitorCore(); return; }
                StopStatus = $"⏰  Stops at {et:HH:mm} (in {Countdown(remaining)})";
            }
        }
        else if (IsMonitoring && !ScheduleStopEnabled && StopStatus.Length > 0)
        {
            StopStatus = "";
            _stopTarget = null;
            _lastStopText = null;
        }
    }

    private static string SkippedNote(int n) => n == 0 ? "" : $" — {n} calibration frame{(n == 1 ? "" : "s")} skipped";

    private static string Countdown(TimeSpan r)
    {
        int total = (int)r.TotalSeconds;
        int h = total / 3600, m = total % 3600 / 60, s = total % 60;
        return h > 0 ? $"{h}h {m:00}m" : $"{m}m {s:00}s";
    }

    /// <summary>"HH:MM" (24-hour) → (hour, minute), or null.</summary>
    public static (int H, int M)? ParseClock(string text)
    {
        var m = Regex.Match(text.Trim(), @"^(\d{1,2}):(\d{1,2})$");
        if (!m.Success) return null;
        int h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), mi = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return h is >= 0 and < 24 && mi is >= 0 and < 60 ? (h, mi) : null;
    }

    /// <summary>The next time the clock reads <paramref name="text"/>: today if still ahead, else tomorrow.</summary>
    public static DateTime? NextOccurrence(string text)
    {
        var c = ParseClock(text);
        if (c is null) return null;
        var now = DateTime.Now;
        var target = new DateTime(now.Year, now.Month, now.Day, c.Value.H, c.Value.M, 0, DateTimeKind.Local);
        if (target <= now) target = target.AddDays(1);
        return target;
    }

    // ── Process Existing Files ────────────────────────────────────────────────────────────
    private CalibrationPipeline? _batch;

    [RelayCommand]
    private async Task StartBatch()
    {
        if (!CanStartBatch) return;
        var errors = Validate(batch: true);
        if (errors.Count > 0)
        {
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Cannot Start", "Please fix the following before starting:\n\n" + string.Join("\n", errors));
            return;
        }
        SaveSettings();
        if (UseNightPlan) { await RunPlanBatchAsync(); return; }
        var o = BuildOptions();
        try { Directory.CreateDirectory(o.OutputDir); }
        catch (Exception ex)
        {
            _log.Error($"Cannot create the Output Directory {o.OutputDir}: {ex.Message}");
            SetStatus("✗ Cannot create the Output Directory", BrushErr);
            return;
        }
        var p = NewPipeline(o, ignoreWatching: true);
        if (ConfirmMismatchesFunc is not null)
            p.ConfirmMismatches = problems =>
            {
                var tcs = new TaskCompletionSource<bool>();
                Dispatcher.UIThread.Post(async () => tcs.SetResult(await ConfirmMismatchesFunc(problems)));
                return tcs.Task;
            };
        _batch = p;
        IsBatchRunning = true;
        SetStatus("⚙  Processing ...", BrushAccent);
        LogRunHeader("Process Existing Files STARTED", o);
        StartElapsedTimer();

        bool failed = false;
        await Task.Run(async () =>
        {
            if (p.BuildMasters()) await p.ScanExistingAsync();
            else failed = !p.IsCancelled;
        });

        bool cancelled = p.IsCancelled;
        _batch = null;
        p.Dispose();
        IsBatchRunning = false;
        StopElapsedTimer();
        if (failed) SetStatus("✗ Missing calibration master", BrushErr);
        else SetStatus((cancelled ? "● Idle (batch cancelled)" : "● Idle") + SkippedNote(p.Skipped), p.Skipped > 0 ? BrushWarn : BrushHint);
        if (!failed) _log.Info("Summary: " + p.Summary());
        _log.Info(cancelled ? "Process Existing Files CANCELLED" : "Process Existing Files DONE");
        _log.Info(new string('=', 60));
    }

    /// <summary>Issue #20: loads (or builds) the masters and runs the header check against the lights in
    /// the input folder, without calibrating anything.</summary>
    [RelayCommand]
    private async Task CheckMasters()
    {
        if (!CanStartBatch) return;
        var errors = new List<string>();
        if (UseNightPlan)
        {
            if (EnabledPlanRows().Count == 0) errors.Add("• The Batch has no ticked rows.");
            else if (!EnabledPlanRows().Any(r => Directory.Exists(r.InputDir.Trim())))
                errors.Add("• None of the Batch's input folders exist yet.");
        }
        else if (InputDir.Trim().Length == 0 || !Directory.Exists(InputDir.Trim()))
            errors.Add("• The Input Directory is not set or doesn't exist.");
        if (!CalEnabled) errors.Add("• Calibration is off on the Data tab, so there are no masters to check.");
        else errors.AddRange(Validate(batch: true).Where(e => !e.Contains("Output Directory") && !e.Contains("Input Directory")
                                                            && !e.Contains("Batch") && !e.Contains("output folder")));
        if (errors.Count > 0)
        {
            if (ShowErrorFunc is not null)
                await ShowErrorFunc("Cannot Check Masters", "Please fix the following first:\n\n" + string.Join("\n", errors.Distinct()));
            return;
        }
        SaveSettings();
        if (UseNightPlan) { await CheckPlanMastersAsync(); return; }
        var o = BuildOptions() with { PlateSolveEnabled = false };
        var p = NewPipeline(o, ignoreWatching: true);
        _batch = p;
        IsBatchRunning = true;
        SetStatus("⚙  Checking masters ...", BrushAccent);
        LogRunHeader("Check Masters (header check only — nothing is calibrated)", o);
        int result = -2;
        await Task.Run(() => { if (p.BuildMasters()) result = p.CheckOnly(); });
        bool cancelled = p.IsCancelled;
        _batch = null;
        p.Dispose();
        IsBatchRunning = false;
        if (cancelled) SetStatus("● Idle (check cancelled)", BrushHint);
        else if (result == -2) SetStatus("✗ Missing calibration master", BrushErr);
        else if (result == -1) SetStatus("⚠ No lights to check in the Input Directory", BrushWarn);
        else if (result == 0) SetStatus("✓ Masters match the lights", BrushOk);
        else SetStatus($"⚠ {result} master problem{(result == 1 ? "" : "s")} — see Errors & Warnings", BrushWarn);
        _log.Info(new string('=', 60));
    }

    [RelayCommand]
    private void CancelBatch()
    {
        if (_batch is null) return;
        _log.Warn("Cancelling — the frame in progress finishes first.");
        _batch.Cancel();
        List<CalibrationPipeline> rows;
        lock (_planRuns) rows = _planRuns.Select(x => x.P).ToList();
        foreach (var p in rows) p.Cancel();
    }

    /// <summary>Stops everything (window closing).</summary>
    public void Shutdown()
    {
        _ticker.Stop();
        if (_batch is not null) CancelBatch();
        if (IsMonitoring || IsArmed) StopMonitorCore();
        ShutdownOrbit();
        ActivityLogService.Instance.LineAdded -= OnLogLine;
        SaveSettings();
    }
}
