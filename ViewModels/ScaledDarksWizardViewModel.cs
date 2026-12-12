using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Pipeline;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>"Set Up Scaled Darks" wizard on the Data tab: four pages (master bias, long master dark,
/// flats, summary). Each file is checked as it is chosen (headers only; nothing is changed), and
/// Finish sets the Data tab's calibration boxes for scaled darks. It builds no masters: a missing
/// one is pointed to the Master Frames tab and the matching User Guide walkthrough step.</summary>
public partial class ScaledDarksWizardViewModel : ViewModelBase
{
    public const int Pages = 4;
    private readonly ProcessingViewModel _p;

    public Func<string, string?, bool, Task<string?>>? PickFileFunc { get; set; }
    public Func<string, string?, Task<string?>>? PickFolderFunc { get; set; }
    public Action? CloseCallback { get; set; }
    /// <summary>Opens Tools → Test Dark Scaling with the bias and long dark filled in.</summary>
    public Action<string, string>? OpenDarkScalingTest { get; set; }

    public ScaledDarksWizardViewModel(ProcessingViewModel p)
    {
        _p = p;
        var cfg = ConfigService.Current;
        _biasPath = cfg.BiasMasterFile;
        _darkPath = cfg.DarksMasterFile;
        _flatMode = cfg.FlatLibrary ? 1 : 0;
        _flatPath = cfg.FlatLibrary ? cfg.FlatsLibraryDir : cfg.FlatsMasterFile;
        CheckBias(); CheckDark(); CheckFlats();
        _ = Task.Run(FindLights).ContinueWith(_ => Dispatcher.UIThread.Post(() => { CheckBias(); CheckDark(); CheckFlats(); }));
    }

    // ── Pages ─────────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPage0), nameof(IsPage1), nameof(IsPage2), nameof(IsPage3),
                              nameof(StepText), nameof(CanBack), nameof(NextText), nameof(CanNext))]
    private int _page;

    public bool IsPage0 => Page == 0;
    public bool IsPage1 => Page == 1;
    public bool IsPage2 => Page == 2;
    public bool IsPage3 => Page == 3;
    public string StepText => Page switch
    {
        0 => "Step 1 of 4 — Master bias",
        1 => "Step 2 of 4 — Long master dark",
        2 => "Step 3 of 4 — Flats",
        _ => "Step 4 of 4 — Check and finish",
    };
    public bool CanBack => Page > 0;
    public string NextText => Page == Pages - 1 ? "Finish" : "Next";
    public bool CanNext => Page switch
    {
        0 => BiasOk,
        1 => DarkOk,
        2 => FlatOk,
        _ => BiasOk && DarkOk && FlatOk && _p.SettingsEditable,
    };

    [RelayCommand]
    private void Back() { if (Page > 0) Page--; }

    [RelayCommand]
    private void Next()
    {
        if (!CanNext) return;
        if (Page < Pages - 1)
        {
            Page++;
            if (Page == Pages - 1) BuildSummary();
            return;
        }
        Apply();
        CloseCallback?.Invoke();
    }

    [RelayCommand] private void Cancel() => CloseCallback?.Invoke();

    // ── The lights (to check the dark is long enough and the camera settings match) ───────────

    private List<FrameInfo> _lights = new();
    private volatile bool _lightsSearched;
    /// <summary>True once the Input Directory has been searched for lights (tests wait on it).</summary>
    public bool LightsSearched => _lightsSearched;
    private const int MaxLights = 2000;

    private void FindLights()
    {
        var list = new List<FrameInfo>();
        try
        {
            var dir = _p.InputDir.Trim();
            if (dir.Length > 0 && Directory.Exists(dir))
            {
                var sep = Path.DirectorySeparatorChar;
                foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (!Core.Pipeline.CalibrationPipeline.IsFits(f)) continue;
                    if (f.Contains(sep + "Calibrated" + sep, StringComparison.OrdinalIgnoreCase)) continue;
                    FrameInfo fi;
                    try { fi = FrameInfo.Read(f); } catch { continue; }
                    var t = fi.ImageType ?? "";
                    if (t.Length > 0 && !t.Contains("LIGHT", StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(fi);
                    if (list.Count >= MaxLights) break;
                }
            }
        }
        catch { }
        _lights = list;
        _lightsSearched = true;
    }

    private FrameInfo? LongestLight => _lights.Where(l => l.Exposure is not null).OrderByDescending(l => l.Exposure).FirstOrDefault();

    // ── Page 1: master bias ───────────────────────────────────────────────────────────────

    [ObservableProperty] private string _biasPath = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanNext))] private bool _biasOk;
    public ObservableCollection<string> BiasLines { get; } = new();
    private FrameInfo? _bias;

    partial void OnBiasPathChanged(string value) { CheckBias(); CheckDark(); }

    [RelayCommand]
    private async Task BrowseBias()
    {
        if (PickFileFunc is null) return;
        var f = await PickFileFunc("Scaled darks setup: choose the master bias", StartDir(BiasPath), true);
        if (f is not null) BiasPath = f;
    }

    private void CheckBias()
    {
        BiasLines.Clear();
        _bias = null;
        var path = BiasPath.Trim();
        if (path.Length == 0) { BiasOk = false; return; }
        var s = MasterStatus.Describe(path, MasterStatus.Kind.Bias, true, false, scalingBias: true);
        BiasLines.Add(s);
        if (!s.StartsWith('✓')) { BiasOk = false; return; }
        try { _bias = FrameInfo.Read(path); } catch { }
        if (s.Contains(" median", StringComparison.OrdinalIgnoreCase))
            BiasLines.Add("⚠  Built with Median. A bias built with Mean keeps its true level (User Guide, Section 7, 'Why Mean is the default'). It can still be used.");
        BiasLines.Add("✓  A real master bias. It is used to scale the dark.");
        BiasOk = true;
    }

    // ── Page 2: long master dark ──────────────────────────────────────────────────────────

    [ObservableProperty] private string _darkPath = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanNext))] private bool _darkOk;
    public ObservableCollection<string> DarkLines { get; } = new();

    partial void OnDarkPathChanged(string value) => CheckDark();

    [RelayCommand]
    private async Task BrowseDark()
    {
        if (PickFileFunc is null) return;
        var f = await PickFileFunc("Scaled darks setup: choose the long master dark", StartDir(DarkPath), true);
        if (f is not null) DarkPath = f;
    }

    private void CheckDark()
    {
        DarkLines.Clear();
        var path = DarkPath.Trim();
        if (path.Length == 0) { DarkOk = false; return; }
        var s = MasterStatus.Describe(path, MasterStatus.Kind.Dark, true, false);
        DarkLines.Add(s);
        if (!s.StartsWith('✓')) { DarkOk = false; return; }
        FrameInfo d;
        try { d = FrameInfo.Read(path); } catch (Exception ex) { DarkLines.Add("✗  " + ex.Message); DarkOk = false; return; }

        bool bad = false;
        void Bad(string m) { DarkLines.Add("✗  " + m); bad = true; }
        if (d.IsBiasFrame) Bad("This is a bias frame, not a dark. Choose a long master dark.");
        if (d.Exposure is null) Bad("No EXPTIME in its header, so it cannot be scaled.");
        if (s.Contains(" median", StringComparison.OrdinalIgnoreCase))
            DarkLines.Add("⚠  Built with Median. A dark built with Mean keeps its true level. It can still be used.");

        if (_bias is not null)
        {
            foreach (var m in MatchRules.Camera(d, _bias, "Dark", "bias"))
                if (m.Contains("can't verify")) DarkLines.Add("⚠  " + m); else Bad(m);
            if (d.Exposure is double de && _bias.Exposure is double be && de <= be)
                Bad($"The dark ({FrameInfo.Secs(de)}) is not longer than the bias ({FrameInfo.Secs(be)}).");
        }
        else if (BiasPath.Trim().Length > 0) DarkLines.Add("⚠  The bias (step 1) could not be read, so the dark was not checked against it.");

        if (!_lightsSearched) DarkLines.Add("·  Looking for your light frames in the Input Directory");
        else if (LongestLight is { } l && d.Exposure is double dx)
        {
            if (dx < l.Exposure!.Value && !MatchRules.SameExposure(dx, l.Exposure.Value))
                Bad($"Shorter than your longest light ({FrameInfo.Secs(l.Exposure)}, {l.Name}). Darks are only scaled down: use a dark at least {FrameInfo.Secs(l.Exposure)} long.");
            else
                DarkLines.Add($"✓  Long enough: your longest light in the Input Directory is {FrameInfo.Secs(l.Exposure)}.");
            foreach (var m in MatchRules.Camera(d, l, "Dark", "lights"))
                DarkLines.Add("⚠  " + m);
        }
        else
            DarkLines.Add("·  No light frames found in the Input Directory to check against. The dark must be at least as long as your longest light.");

        if (!bad) DarkLines.Add("✓  This dark can be scaled down to each light's exposure.");
        DarkOk = !bad;
    }

    // ── Page 3: flats ─────────────────────────────────────────────────────────────────────

    /// <summary>0 = one master flat, 1 = a flat library folder, 2 = no flats.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FlatOne), nameof(FlatLib), nameof(FlatNone), nameof(FlatPathVisible), nameof(FlatWatermark))]
    private int _flatMode;
    public bool FlatOne { get => FlatMode == 0; set { if (value) FlatMode = 0; } }
    public bool FlatLib { get => FlatMode == 1; set { if (value) FlatMode = 1; } }
    public bool FlatNone { get => FlatMode == 2; set { if (value) FlatMode = 2; } }
    public bool FlatPathVisible => FlatMode != 2;
    public string FlatWatermark => FlatMode == 1 ? "a folder of corrected master flats, one per filter" : "the corrected master flat for the lights' filter";

    [ObservableProperty] private string _flatPath = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanNext))] private bool _flatOk;
    public ObservableCollection<string> FlatLines { get; } = new();

    partial void OnFlatModeChanged(int value)
    {
        var cfg = ConfigService.Current;
        if (value == 1 && (FlatPath.Trim().Length == 0 || File.Exists(FlatPath.Trim()))) FlatPath = cfg.FlatsLibraryDir;
        else if (value == 0 && (FlatPath.Trim().Length == 0 || Directory.Exists(FlatPath.Trim()))) FlatPath = cfg.FlatsMasterFile;
        CheckFlats();
    }
    partial void OnFlatPathChanged(string value) => CheckFlats();

    [RelayCommand]
    private async Task BrowseFlat()
    {
        if (FlatMode == 1)
        {
            if (PickFolderFunc is null) return;
            var d = await PickFolderFunc("Scaled darks setup: choose the flat library folder", Directory.Exists(FlatPath.Trim()) ? FlatPath.Trim() : null);
            if (d is not null) FlatPath = d;
        }
        else
        {
            if (PickFileFunc is null) return;
            var f = await PickFileFunc("Scaled darks setup: choose the corrected master flat", StartDir(FlatPath), true);
            if (f is not null) FlatPath = f;
        }
    }

    private void CheckFlats()
    {
        FlatLines.Clear();
        if (FlatMode == 2)
        {
            FlatLines.Add("⚠  No flats. The AAVSO guide recommends flats: without them, dust shadows and vignetting stay in your calibrated images.");
            FlatOk = true;
            return;
        }
        var path = FlatPath.Trim();
        if (path.Length == 0) { FlatOk = false; return; }
        var lightFilters = _lights.Select(l => l.Filter).Where(f => f is not null)
            .Select(f => FrameInfo.NormFilter(f)).Distinct().ToList();

        if (FlatMode == 0)
        {
            var s = MasterStatus.Describe(path, MasterStatus.Kind.Flat, true, false, darkFlatsTicked: false);
            if (s.StartsWith('✗')) { FlatLines.Add(s); FlatOk = false; return; }
            if (s.Contains("no dark-flat subtracted"))
            {
                FlatLines.Add(s.Replace(" (tick Dark flats, or correct it on Master Frames)", ""));
                FlatLines.Add("⚠  This flat hasn't been corrected with a dark-flat. Correct it first on the Master Frames tab (User Guide, Section 2, Step 6). You can continue, but the run will warn.");
            }
            else FlatLines.Add(s);
            try
            {
                var f = FrameInfo.Read(path);
                if (lightFilters.Count > 1)
                    FlatLines.Add($"⚠  Your lights use {lightFilters.Count} filters ({string.Join(", ", lightFilters)}). One flat calibrates one filter per run; a flat library does them all at once.");
                else if (lightFilters.Count == 1 && f.Filter is not null && FrameInfo.NormFilter(f.Filter) != lightFilters[0])
                    FlatLines.Add($"⚠  This is a {f.Filter} flat, but your lights are {lightFilters[0]}.");
                if (_lights.FirstOrDefault() is { } l)
                    foreach (var m in MatchRules.Camera(f, l, "Flat", "lights")) FlatLines.Add("⚠  " + m);
            }
            catch { }
            FlatOk = true;
            return;
        }

        // Flat library
        var lib = MasterStatus.Describe(path, MasterStatus.Kind.Flat, true, true);
        FlatLines.Add(lib);
        if (!lib.StartsWith('✓')) { FlatOk = false; return; }
        var flats = new List<FrameInfo>();
        foreach (var f in Core.Pipeline.CalibrationPipeline.ListFolderFits(path))
            try { flats.Add(FrameInfo.Read(f)); } catch { }
        var uncorrected = flats.Where(f => !f.DarkFlatSubtracted).ToList();
        if (uncorrected.Count > 0)
            FlatLines.Add($"⚠  Not corrected with a dark-flat: {string.Join(", ", uncorrected.Select(u => u.Name))}. Correct them on the Master Frames tab (User Guide, Section 2, Step 6). You can continue, but the run will warn.");
        else
            FlatLines.Add("✓  Every flat in the folder has been corrected with a dark-flat.");
        var have = flats.Select(f => FrameInfo.NormFilter(f.Filter)).ToHashSet();
        var missing = lightFilters.Where(f => !have.Contains(f)).ToList();
        if (missing.Count > 0)
            FlatLines.Add($"⚠  No flat for your lights' filter{(missing.Count == 1 ? "" : "s")} {string.Join(", ", missing)}. Those lights would not be calibrated.");
        else if (lightFilters.Count > 0)
            FlatLines.Add($"✓  There is a flat for each of your lights' filters ({string.Join(", ", lightFilters)}).");
        FlatOk = true;
    }

    // ── Page 4: summary and finish ────────────────────────────────────────────────────────

    public ObservableCollection<string> SummaryLines { get; } = new();
    public ObservableCollection<string> WarningLines { get; } = new();

    private void BuildSummary()
    {
        SummaryLines.Clear();
        WarningLines.Clear();
        SummaryLines.Add("Calibration: On, with Master files");
        SummaryLines.Add("Darks: ticked, " + Path.GetFileName(DarkPath.Trim()) + " (dark library unticked)");
        SummaryLines.Add("Scale the dark to each light's exposure: ticked");
        SummaryLines.Add("Bias: ticked, " + Path.GetFileName(BiasPath.Trim()));
        SummaryLines.Add(FlatMode switch
        {
            0 => "Flats: ticked, " + Path.GetFileName(FlatPath.Trim()) + " (flat library unticked)",
            1 => "Flats: ticked, flat library folder " + FlatPath.Trim(),
            _ => "Flats: unticked",
        });
        SummaryLines.Add("Dark flats: unticked (the flats are already corrected)");
        foreach (var l in BiasLines.Concat(DarkLines).Concat(FlatLines).Where(l => l.StartsWith('⚠')))
            WarningLines.Add(l);
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(CanNext));
    }

    public bool HasWarnings => WarningLines.Count > 0;

    [RelayCommand]
    private void TestScaling() => OpenDarkScalingTest?.Invoke(BiasPath.Trim(), DarkPath.Trim());

    /// <summary>Sets the Data tab for scaled darks. Order matters: the mode switches first, so each
    /// path lands in the master-file (or library) slot that the box then shows.</summary>
    public void Apply()
    {
        _p.CalEnabled = true;
        _p.UseMasterFiles = true;
        _p.DarkLibrary = false;
        _p.FlatLibrary = FlatMode == 1;
        _p.DarksEnabled = true;
        _p.DarksPath = DarkPath.Trim();
        _p.BiasEnabled = true;
        _p.BiasPath = BiasPath.Trim();
        _p.ScaleDarks = true;
        _p.FlatsEnabled = FlatMode != 2;
        if (FlatMode != 2) _p.FlatsPath = FlatPath.Trim();
        _p.DarkFlatsEnabled = false;
        _p.SaveSettings();
        _p.RefreshMasterStatus();
        SessionLogService.Write($"[ScaledDarksWizard] Finish: bias \"{BiasPath.Trim()}\", dark \"{DarkPath.Trim()}\", flats {(FlatMode == 2 ? "none" : (FlatMode == 1 ? "library " : "") + "\"" + FlatPath.Trim() + "\"")}");
        ActivityLogService.Instance.Info("Scaled darks set up by the wizard: Darks + Scale + Bias ticked, Dark flats unticked" + (FlatMode == 2 ? ", no flats." : "."));
    }

    private static string? StartDir(string p)
    {
        p = p.Trim();
        if (p.Length == 0) return null;
        if (Directory.Exists(p)) return p;
        try { var d = Path.GetDirectoryName(p); return d is not null && Directory.Exists(d) ? d : null; } catch { return null; }
    }
}
