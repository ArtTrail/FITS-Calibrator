using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;

namespace FitsCalibrator.Core.Pipeline;

/// <summary>What one Monitor or Process Existing Files run does. A null master path means that
/// frame type is switched off.</summary>
public sealed record PipelineOptions
{
    public required string InputDir { get; init; }
    public required string OutputDir { get; init; }
    public bool CalEnabled { get; init; }
    /// <summary>True: the paths are master files. False: they are folders of raw frames, combined
    /// at start (5σ clipped median, or mean with <see cref="RawCombineMean"/>).</summary>
    public bool UseMasterFiles { get; init; }
    /// <summary>Issue #22: raw frame folders are combined with a 5σ clipped mean instead of the median.</summary>
    public bool RawCombineMean { get; init; }
    public string? DarkPath { get; init; }
    public string? FlatPath { get; init; }
    public string? BiasPath { get; init; }
    /// <summary>Issue #9: a dark-flat (master file, or folder of raw dark-flats) subtracted from the
    /// flats — from each raw flat before combining, or from a finished master flat. Null = none.</summary>
    public string? DarkFlatPath { get; init; }
    /// <summary>Issue #15: <see cref="DarkPath"/> is a folder of master darks; each light gets the one
    /// that matches it (master-files mode only).</summary>
    public bool DarkLibrary { get; init; }
    /// <summary>Issue #15: scale the dark to each light's exposure (needs a real master bias).</summary>
    public bool ScaleDarks { get; init; }
    /// <summary>Issue #17: <see cref="FlatPath"/> is a folder of master flats; each light gets the one
    /// for its filter (master-files mode only). <see cref="DarkFlatPath"/> may then be one master
    /// dark-flat or a folder of master dark-flats (picked by each flat's exposure).</summary>
    public bool FlatLibrary { get; init; }
    /// <summary>Calibrated lights go into Calibrated\&lt;FILTER&gt;\ (or Calibrated\No filter\ when
    /// the light has no FILTER keyword) instead of all into Calibrated\.</summary>
    public bool FilterSubfolders { get; init; }
    /// <summary>False: only the input folder itself is watched (an Orbit session may ask for that).</summary>
    public bool IncludeSubfolders { get; init; } = true;
    public bool PlateSolveEnabled { get; init; }
    /// <summary>Issues #30/#31: calibrated lights are written compressed (&lt;name&gt;_CAL.fits.fz) when
    /// this is not None — after plate solving, verified pixel by pixel before the uncompressed copy
    /// is deleted.</summary>
    public FzOptions? OutputCompression { get; init; }
    public SolverSetup Solvers { get; init; } = new(SolverNames.Astap, SolverNames.None, "", "", 0.5, true);
}

public readonly record struct Counters(int Done, int Failed, int Total);

/// <summary>The C# counterpart of 2.x's FITSWatcher: builds or loads the masters, then calibrates
/// and/or plate-solves frames one at a time — every file already in the input folder (Process
/// Existing Files, and the start of Monitor), and each new file as it lands (Monitor).</summary>
public sealed class CalibrationPipeline : IDisposable
{
    public static readonly string[] FitsExtensions = { ".fits", ".fit", ".fts" };
    public const double RawMasterSigma = 5.0;

    // Stability check for files that are still being written (same as 2.x).
    public static TimeSpan StabilityInterval { get; set; } = TimeSpan.FromSeconds(3);
    public const int StabilityChecks = 3;
    public static TimeSpan StabilityTimeout { get; set; } = TimeSpan.FromSeconds(120);

    private readonly PipelineOptions _o;
    private readonly IActivityLog _log;
    private readonly CancellationTokenSource _cts = new();
    /// <summary>One frame at a time in the whole app: Batch rows, Orbit sessions and the Run tab's own
    /// run never calibrate or solve at once.</summary>
    private static readonly SemaphoreSlim _processing = new(1, 1);
    private bool _isPlanRow;
    private readonly object _countGate = new();
    private FileSystemWatcher? _watcher;
    private readonly HashSet<string> _seen = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    /// <summary>One run: a Process Existing Files or Monitor run with all its Batch rows, or one Orbit session.</summary>
    private sealed class Run { public volatile bool Ended; }
    private Run _run = new();
    private bool _ownsRun = true;
    /// <summary>Calibrated output path → the input written to it, and by which run (see CalibrateFile).
    /// Shared by everything in the app that is running, since two folders may write to one output folder.
    /// A run's entries go when it ends. Locked on itself.</summary>
    // Case-insensitive except on Linux: Windows and macOS (APFS by default) treat Light_CAL.fits and
    // light_CAL.fits as one file. Chosen by OS, not by volume: on a case-sensitive Mac volume two frames
    // differing only in case are refused (safe, nothing overwritten); on a case-insensitive drive under
    // Linux such a pair is not caught.
    private static readonly Dictionary<string, (string Path, Run Run)> _outputs = new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    /// <summary>Every calibrated file written since the app was started: none is a new light for a session, also
    /// when it is written by another session or run into a folder this one watches. Locked with _outputs.</summary>
    private static readonly HashSet<string> _written = new(_outputs.Comparer);
    private static bool IsWritten(string path)
    {
        if (path.EndsWith(".fz", StringComparison.OrdinalIgnoreCase)) path = path[..^3];
        lock (_outputs) return _written.Contains(Path.GetFullPath(path));
    }

    private MasterFrame? _dark, _flat, _bias;
    private DarkChooser? _darks;
    private FlatChooser? _flats;
    private readonly List<string> _rawProblems = new();
    private readonly HashSet<string> _checkedGroups = new();

    /// <summary>Attended runs (Process Existing Files) set this: shown the list of header mismatches,
    /// it returns true to proceed anyway. Null (Monitor, scheduled start): a mismatch stops the run.</summary>
    public Func<IReadOnlyList<string>, Task<bool>>? ConfirmMismatches { get; set; }
    /// <summary>Raised when the run stops itself (header mismatch while monitoring).</summary>
    public event Action<string>? StopRequested;
    private int _calDone, _calFailed, _calTotal, _psDone, _psFailed, _psTotal, _skipped;

    /// <summary>Issue #36: calibration frames found under the input folder and left alone.</summary>
    public int Skipped { get { lock (_countGate) return _skipped; } }

    /// <summary>The run in one line: "12 calibrated, 1 failed · 12 solved · 4 calibration frames skipped".</summary>
    public string Summary()
    {
        lock (_countGate)
        {
            var bits = new List<string>();
            if (_o.CalEnabled) bits.Add($"{_calDone} calibrated" + (_calFailed > 0 ? $", {_calFailed} failed" : ""));
            if (_o.PlateSolveEnabled) bits.Add($"{_psDone} solved" + (_psFailed > 0 ? $", {_psFailed} failed" : ""));
            if (_skipped > 0) bits.Add($"{_skipped} calibration frame{(_skipped == 1 ? "" : "s")} skipped");
            return string.Join(" · ", bits);
        }
    }

    /// <summary>Raised with a status line ("⚙  Processing ...", "● Watching").</summary>
    public event Action<string>? StatusChanged;
    /// <summary>Raised whenever the calibration or plate-solve counters change.</summary>
    public event Action<Counters, Counters>? CountersChanged;

    public CalibrationPipeline(PipelineOptions options, IActivityLog log)
    {
        _o = options;
        _log = log;
    }

    /// <summary>Batch: a pipeline for another input/output folder that uses the masters this one
    /// has already loaded (<see cref="BuildMasters"/> first) and takes turns with it and every other
    /// row, one frame at a time. Its header check, counters and cancellation are its own: a row
    /// whose lights don't match the masters stops alone.</summary>
    /// <param name="ownRun">An Orbit session: a run of its own, not part of this pipeline's.</param>
    public CalibrationPipeline ForFolder(string inputDir, string outputDir, IActivityLog log, bool includeSubfolders = true, bool ownRun = false)
    {
        var c = new CalibrationPipeline(_o with { InputDir = inputDir, OutputDir = outputDir, IncludeSubfolders = includeSubfolders }, log)
        {
            _dark = _dark, _flat = _flat, _bias = _bias, _darks = _darks, _flats = _flats, _isPlanRow = true,
        };
        if (!ownRun) { c._run = _run; c._ownsRun = false; }
        c._rawProblems.AddRange(_rawProblems);
        return c;
    }

    public string InputDir => _o.InputDir;

    /// <summary>Batch: waits (checking every <paramref name="poll"/>) until the input folder
    /// exists. Returns false if the run was cancelled first.</summary>
    public async Task<bool> WaitForInputFolderAsync(TimeSpan poll)
    {
        while (!Directory.Exists(_o.InputDir))
        {
            if (_cts.IsCancellationRequested) return false;
            try { await Task.Delay(poll, _cts.Token); } catch (OperationCanceledException) { return false; }
        }
        return !_cts.IsCancellationRequested;
    }

    public bool IsCancelled => _cts.IsCancellationRequested;
    public string CalibratedDir => Path.Combine(_o.OutputDir, "Calibrated");

    public void Cancel()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        StopWatching();
        if (!_ownsRun || _run.Ended) return;
        _run.Ended = true;
        lock (_outputs)
            foreach (var k in _outputs.Where(x => x.Value.Run == _run).Select(x => x.Key).ToList()) _outputs.Remove(k);
    }

    /// <summary>A FITS file by name: .fits/.fit/.fts, or a tile-compressed one ending in .fz
    /// (x.fits.fz, x.fz — issues #30/#31).</summary>
    public static bool IsFits(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".fz", StringComparison.OrdinalIgnoreCase)) return true;
        return FitsExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The first .fz frame the pipeline would pick up in an input folder (recursive, its own
    /// Calibrated output folder excluded, as the pipeline does), or null when there is none. Stops at
    /// the first one, so a big folder isn't listed in full when Start is pressed. A folder that can't
    /// be read (a network share that dropped) also gives null: the check is a convenience, and every
    /// .fz frame is still refused when it comes to be solved (<see cref="ProcessAsync"/>).</summary>
    public static string? FirstCompressedInput(string inDir, string outDir)
    {
        try
        {
            if (inDir.Length == 0 || !Directory.Exists(inDir)) return null;
            var calDir = outDir.Length > 0
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(outDir, "Calibrated"))) + Path.DirectorySeparatorChar
                : null;
            return Directory.EnumerateFiles(inDir, "*.fz", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .FirstOrDefault(f => IsFits(f) &&
                                     (calDir is null || !Path.GetFullPath(f).StartsWith(calDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>True for a .fz (tile-compressed) file name.</summary>
    public static bool IsFz(string path) => Path.GetExtension(path).Equals(".fz", StringComparison.OrdinalIgnoreCase);

    /// <summary>The file name without its FITS extension(s): "a.fits" → "a", "a.fits.fz" → "a", "a.fz" → "a".</summary>
    public static string BaseName(string path)
    {
        var name = Path.GetFileName(path);
        if (IsFz(name)) name = Path.GetFileNameWithoutExtension(name);
        return FitsExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(name) : name;
    }

    public const string NoFilterFolder = "No filter";

    /// <summary>The Calibrated subfolder for a light's FILTER value: the name as the camera wrote it,
    /// with characters a folder name can't hold replaced by _ ; "No filter" when there is none.</summary>
    public static string FilterFolderName(string? filter)
    {
        var f = (filter ?? "").Trim();
        if (f.Length == 0) return NoFilterFolder;
        var bad = Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var s = new string(f.Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return s.Length == 0 ? NoFilterFolder : s;   // "." or ".." would otherwise escape Calibrated
    }

    private bool IsOutputFile(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var cal = Path.GetFullPath(CalibratedDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(cal, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>Loads (master files) or builds (raw folders) every enabled master. Returns false if
    /// ANY enabled master could not be loaded or built — the caller must then stop before processing
    /// a single frame (issue #14: a moved master flat used to be skipped silently, leaving a whole
    /// night un-flat-fielded while every frame was reported Calibrated).</summary>
    public bool BuildMasters()
    {
        if (!_o.CalEnabled) return true;
        bool ok = true;

        MasterFrame? LoadOrBuild(string kind, string label, string path, Func<FrameInfo, double[]?>? subtractFor = null)
        {
            if (_o.UseMasterFiles || (kind == "dark-flat" && File.Exists(path)))
            {
                if (!File.Exists(path)) { _log.Error($"Master {kind} not found: {path}"); return null; }
                try
                {
                    var m = MasterFrame.Load(path);
                    _log.Success($"Loaded master {kind}: {Path.GetFileName(path)}");
                    return m;
                }
                catch (Exception ex) { _log.Error($"Cannot load master {kind} ({path}): {ex.Message}"); return null; }
            }
            if (!Directory.Exists(path)) { _log.Error($"{label} frames folder not found: {path}"); return null; }
            ReadRawConsistency(path, label, checkExposure: kind is "dark" or "dark-flat", checkFilter: kind == "flat");
            var built = BuildRawMaster(path, label, subtractFor);
            if (built is null) _log.Error($"Could not build the {kind} master from {path}");
            return built;
        }

        // Bias
        if (!string.IsNullOrEmpty(_o.BiasPath))
        {
            _bias = LoadOrBuild("bias", "Bias", _o.BiasPath);
            ok &= _bias is not null;
        }
        // Dark: one master / raw folder, or a library of master darks
        List<FrameInfo>? library = null;
        if (!string.IsNullOrEmpty(_o.DarkPath))
        {
            if (_o.DarkLibrary && _o.UseMasterFiles)
            {
                if (!Directory.Exists(_o.DarkPath)) { _log.Error($"Dark library folder not found: {_o.DarkPath}"); ok = false; }
                else
                {
                    library = DarkChooser.IndexLibrary(_o.DarkPath, w => _log.Warn(w));
                    if (library.Count == 0) { _log.Error($"No master darks found in the dark library: {_o.DarkPath}"); ok = false; }
                    else _log.Success($"Dark library: {library.Count} master darks in {_o.DarkPath}");
                }
            }
            else
            {
                _dark = LoadOrBuild("dark", "Dark", _o.DarkPath);
                ok &= _dark is not null;
            }
        }
        if (_o.ScaleDarks && ok)
        {
            if (_bias is null) { _log.Error("Dark scaling needs a master bias: tick Bias and choose one."); ok = false; }
            else
                foreach (var pr in FlatDarkPlan.BiasCheck(FrameInfo.FromMaster(_bias))) { _log.Error(pr); ok = false; }
        }
        if (ok && !string.IsNullOrEmpty(_o.DarkPath))
            _darks = new DarkChooser(_dark, library, _o.ScaleDarks ? _bias : null, _o.ScaleDarks);

        if (_o.FlatLibrary && _o.UseMasterFiles && !string.IsNullOrEmpty(_o.FlatPath))
        {
            if (ok) ok &= BuildFlatLibrary();
        }
        else
        {
            // Dark-flat (#9), then the flat with it subtracted
            FlatDarkPlan? plan = null;
            if (!string.IsNullOrEmpty(_o.DarkFlatPath))
            {
                if (string.IsNullOrEmpty(_o.FlatPath))
                    _log.Warn("Dark flats are set but Flats is off — the dark-flat is not used.");
                else
                {
                    var df = LoadOrBuild("dark-flat", "Dark-flat", _o.DarkFlatPath);
                    if (df is null) ok = false;
                    else plan = new FlatDarkPlan { DarkFlat = df };
                }
            }
            if (!string.IsNullOrEmpty(_o.FlatPath) && ok)
            {
                if (_o.UseMasterFiles)
                {
                    _flat = LoadOrBuild("flat", "Flat", _o.FlatPath);
                    ok &= _flat is not null;
                    if (_flat is not null)
                    {
                        var fi = FrameInfo.FromMaster(_flat);
                        if (plan is not null)
                        {
                            if (fi.DarkFlatSubtracted)
                            {
                                _log.Error($"Master flat {fi.Name} is already dark-calibrated (DFLATSUB in its header). Untick Dark flats, or it would be subtracted twice.");
                                ok = false;
                            }
                            else
                            {
                                var errs = plan.Validate(new[] { fi });
                                foreach (var e in errs) _log.Error(e);
                                if (errs.Count > 0) { _log.Error("The dark-flat does not match the flat (above) — nothing was processed."); ok = false; }
                                else
                                {
                                    _flat = plan.ApplyToMaster(_flat);
                                    _log.Success($"Subtracted {plan.Describe()} from the master flat.");
                                }
                            }
                        }
                        else if (!fi.DarkFlatSubtracted)
                            WarnUncalibratedFlat(fi.Name);
                    }
                }
                else
                {
                    Func<FrameInfo, double[]?>? sub = null;
                    if (plan is not null)
                    {
                        List<FrameInfo> flats;
                        try { flats = ListFolderFits(_o.FlatPath).Select(FrameInfo.Read).ToList(); }
                        catch (Exception ex) { _log.Error($"Cannot read the flat headers in {_o.FlatPath}: {ex.Message}"); flats = new(); ok = false; }
                        var errs = plan.Validate(flats);
                        foreach (var e in errs) _log.Error(e);
                        if (errs.Count > 0) { _log.Error("The dark-flat does not match the flats (above) — nothing was processed."); ok = false; }
                        else sub = plan.SubtractionFor;
                    }
                    if (ok)
                    {
                        _flat = LoadOrBuild("flat", "Flat", _o.FlatPath, sub);
                        ok &= _flat is not null;
                        if (_flat is not null && plan is not null) _log.Success($"Flats calibrated with {plan.Describe()} before combining.");
                        if (_flat is not null && plan is null) WarnUncalibratedFlat("built from " + _o.FlatPath);
                    }
                }
            }
        }
        if (_flat is not null && _flats is null) _flats = new FlatChooser(_flat);

        if (!ok)
            _log.Error("Calibration stopped — no frames were processed. Fix or untick the missing master above, then start again.");
        return ok;
    }

    /// <summary>Issue #17: indexes the flat library (and the dark-flat or dark-flats folder).</summary>
    private bool BuildFlatLibrary()
    {
        if (!Directory.Exists(_o.FlatPath)) { _log.Error($"Flat library folder not found: {_o.FlatPath}"); return false; }
        var lib = FlatChooser.IndexFolder(_o.FlatPath!, "flat library", w => _log.Warn(w));
        if (lib.Count == 0) { _log.Error($"No master flats found in the flat library: {_o.FlatPath}"); return false; }
        MasterFrame? df = null;
        List<FrameInfo>? dfLib = null;
        bool dfOn = !string.IsNullOrEmpty(_o.DarkFlatPath);
        if (dfOn)
        {
            if (File.Exists(_o.DarkFlatPath))
            {
                try { df = MasterFrame.Load(_o.DarkFlatPath!); _log.Success($"Loaded master dark-flat: {Path.GetFileName(_o.DarkFlatPath)}"); }
                catch (Exception ex) { _log.Error($"Cannot load master dark-flat ({_o.DarkFlatPath}): {ex.Message}"); return false; }
            }
            else if (Directory.Exists(_o.DarkFlatPath))
            {
                dfLib = FlatChooser.IndexFolder(_o.DarkFlatPath!, "dark-flats folder", w => _log.Warn(w));
                if (dfLib.Count == 0) { _log.Error($"No master dark-flats found in: {_o.DarkFlatPath}"); return false; }
                _log.Success($"Dark-flats: {dfLib.Count} master dark-flats in {_o.DarkFlatPath}");
            }
            else { _log.Error($"Master dark-flat not found: {_o.DarkFlatPath}"); return false; }
        }
        var filters = lib.Select(f => f.Filter ?? "?").Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
        _log.Success($"Flat library: {lib.Count} master flat{(lib.Count == 1 ? "" : "s")} ({string.Join(", ", filters)}) in {_o.FlatPath}");
        _flats = new FlatChooser(lib, dfOn, df, dfLib) { Warn = w => _log.Warn(w), Loaded = s => _log.Detail("  " + s) };
        return true;
    }

    private void WarnUncalibratedFlat(string what) =>
        _log.Warn($"Master flat {what} has no dark-flat subtracted (no DFLATSUB record). The AAVSO method subtracts a dark-flat from the flats: tick Dark flats, or rebuild the flat on the Master Frames tab. (If other software already dark-calibrated it, ignore this.)");

    private void ReadRawConsistency(string folder, string label, bool checkExposure, bool checkFilter)
    {
        try
        {
            var infos = ListFolderFits(folder).Select(FrameInfo.Read).ToList();
            _rawProblems.AddRange(MatchRules.Consistency(infos, $"Raw {label.ToLowerInvariant()}", checkExposure, checkFilter));
        }
        catch { /* unreadable frames are reported by the combine itself */ }
    }

    /// <summary>Issue #15: compares the masters with these lights. Problems are mismatches (and
    /// "can't verify" lines); notes are information (which dark, scale factors).</summary>
    public HeaderCheck.Result CheckLights(IReadOnlyList<FrameInfo> lights)
    {
        var r = HeaderCheck.Check(lights, _darks, _flats, _o.ScaleDarks ? null : _bias);
        if (_rawProblems.Count > 0)
        {
            r.Problems.InsertRange(0, _rawProblems);
            _rawProblems.Clear();          // reported once per run
        }
        lock (_checkedGroups) foreach (var l in lights) _checkedGroups.Add(l.GroupKey);
        return r;
    }

    /// <summary>Issue #20: the header check alone (Run tab → Check Masters): the masters (already
    /// loaded or built by <see cref="BuildMasters"/>) against every light in the input folder. Nothing is
    /// calibrated or written. Returns the number of problems (-1 if there were no lights to check).</summary>
    public int CheckOnly()
    {
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(_o.InputDir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => IsFits(f) && !IsOutputFile(f)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) { _log.Error($"Cannot read the input folder {_o.InputDir}: {ex.Message}"); return -1; }
        var (lights, infos) = LeaveOutCalibrationFrames(files);
        if (_cts.IsCancellationRequested) return -1;
        int unreadable = lights.Count - infos.Count;
        if (unreadable > 0) _log.Warn($"{unreadable} file{(unreadable == 1 ? "" : "s")} in the input folder could not be read as FITS images.");
        if (infos.Count == 0) { _log.Warn("No FITS lights in the input folder to check the masters against."); return -1; }
        var r = CheckLights(infos);
        foreach (var n in r.Notes) _log.Info("  " + n);
        if (r.Problems.Count == 0)
            _log.Success($"Check Masters: the masters match all {infos.Count} light{(infos.Count == 1 ? "" : "s")}. Nothing was calibrated.");
        else
        {
            foreach (var pr in r.Problems) _log.Warn("  " + pr);
            _log.Warn($"Check Masters: {r.Problems.Count} problem{(r.Problems.Count == 1 ? "" : "s")} with {infos.Count} light{(infos.Count == 1 ? "" : "s")} (listed above). Nothing was calibrated.");
        }
        return r.Problems.Count;
    }

    /// <summary>Issue #36: reads the headers of the files found in the input folder and leaves out the
    /// calibration frames among them (<see cref="FrameTypeCheck"/>), with a warning for each folder and
    /// cause. Returns the files to process and the headers that could be read; a file that can't be read
    /// stays in the list, and is reported when it is calibrated.</summary>
    private (List<string> Lights, List<FrameInfo> Infos) LeaveOutCalibrationFrames(IReadOnlyList<string> files)
    {
        var lights = new List<string>();
        var infos = new List<FrameInfo>();
        var skipped = new List<(string Path, FrameTypeCheck.Skip Why)>();
        foreach (var f in files)
        {
            if (_cts.IsCancellationRequested) break;
            FrameInfo info;
            try { info = FrameInfo.Read(f); } catch { lights.Add(f); continue; }
            if (FrameTypeCheck.Check(info, _o.InputDir) is { } why) skipped.Add((f, why));
            else { lights.Add(f); infos.Add(info); }
        }
        const int named = 5;
        foreach (var g in skipped.GroupBy(x => (Path.GetDirectoryName(x.Path), x.Why.Reason)))
        {
            var names = g.Select(x => Path.GetFileName(x.Path)).ToList();
            _log.Warn($"Skipped {names.Count} calibration frame{(names.Count == 1 ? "" : "s")} in {g.Key.Item1} ({g.Key.Reason}): " +
                      string.Join(", ", names.Take(named)) + (names.Count > named ? $" and {names.Count - named} more" : "") + ". Not lights, so not processed.");
            foreach (var n in names.Skip(named)) _log.Detail("  skipped: " + n);
        }
        lock (_countGate) _skipped += skipped.Count;
        return (lights, infos);
    }

    /// <summary>Runs the header check on these lights and decides whether to go on. Returns false if
    /// the run must not process them (it has then been cancelled).</summary>
    private async Task<bool> CheckBeforeProcessingAsync(IReadOnlyList<FrameInfo> infos)
    {
        if (!_o.CalEnabled || infos.Count == 0) return true;
        var r = CheckLights(infos);
        foreach (var n in r.Notes) _log.Detail("  " + n);
        if (r.Problems.Count == 0)
        {
            _log.Info($"Header check: the masters match the lights ({infos.Count} frame{(infos.Count == 1 ? "" : "s")}).");
            return true;
        }
        if (ConfirmMismatches is not null)
        {
            bool go = await ConfirmMismatches(r.Problems);
            _log.Warn($"Header check: {r.Problems.Count} problem{(r.Problems.Count == 1 ? "" : "s")} — user chose {(go ? "Proceed anyway" : "Cancel")}");
            foreach (var pr in r.Problems) _log.Warn("  • " + pr);
            if (!go) Cancel();
            return go;
        }
        _log.Error(_isPlanRow
            ? $"Header check: the calibration masters don't match the light frames ({r.Problems.Count} problem{(r.Problems.Count == 1 ? "" : "s")}). This folder is no longer watched; the other folders carry on."
            : $"Header check: the calibration masters don't match the light frames ({r.Problems.Count} problem{(r.Problems.Count == 1 ? "" : "s")}). Monitoring stopped; nothing more was calibrated.");
        foreach (var pr in r.Problems) _log.Error("  • " + pr);
        StopRequested?.Invoke("✗ Masters don't match the lights");
        Cancel();
        return false;
    }

    private MasterFrame? BuildRawMaster(string folder, string label, Func<FrameInfo, double[]?>? subtractFor = null)
    {
        var files = ListFolderFits(folder);
        if (files.Count == 0)
        {
            _log.Warn($"No FITS files found in {label} folder: {folder}");
            return null;
        }
        bool mean = _o.RawCombineMean;
        _log.Info($"Building {label} master from {files.Count} frames (5σ clipped {(mean ? "mean" : "median")}) …");
        try
        {
            var m = CalibrationEngine.Combine(files, RawMasterSigma, w => _log.Warn(w), null, _cts.Token, subtractFor, mean);
            _log.Success($"{label} master built ({files.Count} frames).");
            var ft = label.ToLowerInvariant() switch { "dark-flat" or "darkflat" => "darkflat", "bias" => "bias", "flat" => "flat", _ => "dark" };
            MasterAnalysis.LogSummary(m, ft, files.Count, mean, null, _log);
            return m;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            _log.Error($"{label} master: {ex.Message}");
            return null;
        }
    }

    /// <summary>FITS files directly inside a folder (not its subfolders), in name order.</summary>
    public static List<string> ListFolderFits(string folder) =>
        Directory.EnumerateFiles(folder).Where(IsFits).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Processes every FITS file already under the input folder (subfolders included),
    /// skipping the Calibrated output folder.</summary>
    public async Task ScanExistingAsync()
    {
        List<string> existing;
        try
        {
            existing = Directory.EnumerateFiles(_o.InputDir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => IsFits(f) && !IsOutputFile(f))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _log.Error($"Cannot read the input folder {_o.InputDir}: {ex.Message}");
            return;
        }
        lock (_countGate)
        {
            // Skip anything the folder watcher has already picked up.
            existing = existing.Where(f => _seen.Add(f)).ToList();
        }
        var (lights, infos) = LeaveOutCalibrationFrames(existing);
        if (_cts.IsCancellationRequested) return;
        lock (_countGate)
        {
            _calTotal += lights.Count;
            _psTotal += lights.Count;
        }
        RaiseCounters();
        if (existing.Count == 0) _log.Info("No FITS files are in the input folder yet.");
        else if (lights.Count == 0) _log.Warn("The input folder holds no lights: every FITS file in it is a calibration frame (above).");
        else if (!await CheckBeforeProcessingAsync(infos)) return;
        foreach (var f in lights)
        {
            if (_cts.IsCancellationRequested) break;
            await ProcessAsync(f, typeChecked: true);
        }
    }

    /// <summary>Tests replace it with one that fails, as on a share that can't report changes.</summary>
    public static Func<string, FileSystemWatcher> NewWatcher { get; set; } = dir => new FileSystemWatcher(dir);

    /// <summary>Starts watching the input folder (and its subfolders) for new FITS files.</summary>
    public void StartWatching()
    {
        _watcher = NewWatcher(_o.InputDir);
        _watcher.IncludeSubdirectories = _o.IncludeSubfolders;
        _watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName;
        _watcher.InternalBufferSize = 64 * 1024;
        _watcher.Created += (_, e) => OnNewFile(e.FullPath);
        // A capture program that writes a temporary name and renames it to .fits on completion is
        // seen as a rename, not a create.
        _watcher.Renamed += (_, e) => OnNewFile(e.FullPath);
        _watcher.Error += (_, e) => _log.Warn($"Folder watcher error: {e.GetException().Message}");
        _watcher.EnableRaisingEvents = true;
    }

    public void StopWatching()
    {
        var w = _watcher;
        _watcher = null;
        if (w is null) return;
        try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
    }

    // ── Orbit sessions (#35) ──────────────────────────────────────────────────────────────
    private int _pending, _failedFrames;
    private DateTime? _lastArrivalUtc;

    /// <summary>When the last new frame was noticed; null if none has been.</summary>
    public DateTime? LastArrivalUtc { get { lock (_countGate) return _lastArrivalUtc; } }

    /// <summary>Frames calibrated, solved, failed (once each, whichever step failed) and noticed while
    /// watching but not finished yet.</summary>
    public (int Calibrated, int Solved, int Failed, int Pending) Progress()
    {
        lock (_countGate) return (_calDone, _psDone, _failedFrames, _pending);
    }

    /// <summary>Files that are not this session's, by name, size and time as well as by path: a folder of
    /// them that is renamed or moved within the watched folder is still not new. Null outside sessions.</summary>
    private HashSet<(string Name, long Size, DateTime Time)>? _known;
    /// <summary>Folders a newer session has taken over: this one takes no more frames from them.</summary>
    private readonly List<(string Folder, CalibrationPipeline Newer)> _leftTo = new();
    /// <summary>Frames put back because their file was gone (see PutBack) and not found again yet.</summary>
    private readonly Dictionary<string, (string Name, long Size, DateTime Time)?> _missing = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, int> _unstable = new();
    private const int UnstableTries = 3;
    public int Missing { get { lock (_countGate) return _missing.Count; } }
    /// <summary>True when part of its folder has gone to a newer session.</summary>
    public bool HasLeft { get { lock (_countGate) return _leftTo.Count > 0; } }

    private static (string, long, DateTime) Mark(FileInfo f) => (f.Name, f.Length, f.LastWriteTimeUtc);

    /// <summary>Files that are not to be processed when they are found (Orbit sessions).</summary>
    public void Ignore(IEnumerable<FileInfo> files)
    {
        lock (_countGate)
        {
            _known ??= new();
            foreach (var f in files) { _seen.Add(f.FullName); _known.Add(Mark(f)); }
        }
    }

    /// <summary>From now on the frames in <paramref name="folder"/> are the newer session's; those this
    /// one has taken stay its own.</summary>
    public void LeaveTo(string folder, CalibrationPipeline newer)
    {
        List<string> seen; List<(string, long, DateTime)> known;
        List<KeyValuePair<string, (string, long, DateTime)?>> missing;
        lock (_countGate)
        {
            _leftTo.Add((folder, newer)); seen = _seen.ToList(); known = _known?.ToList() ?? new();
            missing = _missing.Where(m => IsWithin(m.Key, folder)).ToList();
            foreach (var m in missing) _missing.Remove(m.Key);
        }
        lock (newer._countGate) { newer._known ??= new(); newer._seen.UnionWith(seen); newer._known.UnionWith(known); }
        foreach (var m in missing) newer.Expect(m.Key, m.Value);
    }

    /// <summary>A frame that is to be processed when it is found, though it was on the list of those to leave
    /// alone. False if this session is over.</summary>
    private bool Expect(string path, (string, long, DateTime)? mark)
    {
        CalibrationPipeline? newer;
        lock (_countGate)
        {
            if (_cts.IsCancellationRequested) return false;
            newer = _leftTo.LastOrDefault(l => IsWithin(path, l.Folder)).Newer;
            _seen.Remove(path);
            if (mark is { } m) _known?.Remove(m);
            if (newer is null) { _missing[path] = mark; _lastArrivalUtc = DateTime.UtcNow; return true; }
        }
        return newer.Expect(path, mark);
    }

    /// <summary>Undoes <see cref="LeaveTo"/>: the newer session could not be opened.</summary>
    public void TakeBack(CalibrationPipeline newer)
    {
        List<KeyValuePair<string, (string, long, DateTime)?>> missing;
        lock (newer._countGate) { missing = newer._missing.ToList(); newer._missing.Clear(); }
        lock (_countGate) _leftTo.RemoveAll(l => l.Newer == newer);
        foreach (var m in missing) Expect(m.Key, m.Value);
    }

    private bool IsLeft(string path) => _leftTo.Any(l => IsWithin(path, l.Folder));

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or inside it. A drive root ("W:\")
    /// keeps its separator when others are trimmed, so one is added only where it is missing.</summary>
    internal static bool IsWithin(string path, string folder)
    {
        static string End(string p) => Path.EndsInDirectorySeparator(p) ? p : p + Path.DirectorySeparatorChar;
        return End(path).StartsWith(End(folder), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private static (string, long, DateTime)? MarkOf(string path)
    {
        try { return Mark(new FileInfo(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Remember(string path)
    {
        if (MarkOf(path) is { } m) lock (_countGate) _known?.Add(m);
    }

    /// <summary>In a session, a frame whose file is no longer there (its folder was renamed, or the share is away) is
    /// not used up: found again, under this path or another, it is processed then. True if it is such a frame.</summary>
    private bool PutBackIfGone(string path, (string, long, DateTime)? mark)
    {
        if (_known is null || File.Exists(path)) return false;
        _log.Detail($"  no longer there: {path} (processed when it is found again)");
        PutBack(path, mark);
        return true;
    }

    private void PutBack(string path, (string, long, DateTime)? mark)
    {
        // A session that has taken over this folder is the one that will find it.
        if (!Expect(path, mark)) lock (_countGate) _missing[path] = mark;     // over: reported when this one closes
        lock (_countGate) { _calTotal--; _psTotal--; }
        RaiseCounters();
    }

    /// <summary>The session is closing: frames that never came back count as failed.</summary>
    public void GiveUpMissing()
    {
        List<string> names;
        lock (_countGate)
        {
            names = _missing.Keys.Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase).ToList();
            _missing.Clear();
            if (names.Count == 0) return;
            _calTotal += names.Count; _psTotal += names.Count; _failedFrames += names.Count;
            if (_o.CalEnabled) _calFailed += names.Count; else _psFailed += names.Count;
        }
        _log.Error($"{names.Count} frame{(names.Count == 1 ? "" : "s")} not processed, because the file{(names.Count == 1 ? " was" : "s were")} no longer there and didn't come back: " +
                   string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : ""));
        RaiseCounters();
    }

    /// <summary>Lists the input folder and takes in what the folder watcher missed.</summary>
    public void PickUpNew()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_o.InputDir, "*", new EnumerationOptions { RecurseSubdirectories = _o.IncludeSubfolders, IgnoreInaccessible = true }))
                OnNewFile(f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the share is away: tried again at the next listing */ }
    }

    private void OnNewFile(string path)
    {
        if (!IsFits(path) || IsOutputFile(path) || _cts.IsCancellationRequested) return;
        if (Directory.Exists(path) || (_known is not null && IsWritten(path))) return;
        lock (_countGate)
        {
            if (IsLeft(path) || !_seen.Add(path)) return;     // already counted (scan + event, or create + rename)
            _missing.Remove(path);
            _calTotal++;
            _psTotal++;
            _pending++;
            _lastArrivalUtc = DateTime.UtcNow;
        }
        RaiseCounters();
        StatusChanged?.Invoke("● Watching");
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await WaitForStableAsync(path))
                {
                    if (!_cts.IsCancellationRequested) DidNotStabilise(path);
                    return;
                }
                await ProcessAsync(path, mark: MarkOf(path));
            }
            finally
            {
                lock (_countGate) _pending--;
                RaiseCounters();
            }
        });
    }

    private void DidNotStabilise(string path)
    {
        // In a session it is tried again when it is next listed: the share may have been away, or a slow copy
        // is still going on. Not for ever, or a file that never settles would keep the session open.
        if (_known is null) { _log.Warn($"File did not stabilise: {Path.GetFileName(path)}"); return; }
        if (PutBackIfGone(path, null)) return;
        int tries;
        lock (_countGate) tries = _unstable[path] = _unstable.GetValueOrDefault(path) + 1;
        if (tries < UnstableTries)
        {
            _log.Warn($"File did not stabilise: {Path.GetFileName(path)}. It will be tried again.");
            PutBack(path, null);
            return;
        }
        _log.Error($"Not processed: {Path.GetFileName(path)} was still changing, or could not be read, after {tries} tries.");
        lock (_countGate) { _failedFrames++; if (_o.CalEnabled) _calFailed++; else _psFailed++; }
        RaiseCounters();
    }

    private async Task<bool> WaitForStableAsync(string path)
    {
        long last = -1;
        int stable = 0;
        var elapsed = TimeSpan.Zero;
        while (elapsed < StabilityTimeout)
        {
            if (_cts.IsCancellationRequested) return false;
            long size;
            try { size = new FileInfo(path).Length; } catch { size = -1; }
            if (size == last && size >= 0)
            {
                if (++stable >= StabilityChecks) return true;
            }
            else stable = 0;
            last = size;
            try { await Task.Delay(StabilityInterval, _cts.Token); } catch (OperationCanceledException) { return false; }
            elapsed += StabilityInterval;
        }
        return false;
    }

    /// <param name="typeChecked">The scan has already left out the calibration frames; a frame that
    /// arrives while watching is checked here, once it is complete.</param>
    /// <param name="mark">A frame that arrived: the file as it was then.</param>
    private async Task ProcessAsync(string path, bool typeChecked = false, (string Name, long Size, DateTime Time)? mark = null)
    {
        try { await _processing.WaitAsync(_cts.Token); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (_cts.IsCancellationRequested) return;
            if (!typeChecked && _known is not null)
            {
                // Only now, at its turn: a frame still waiting whose folder is renamed is found again under its
                // new path, and that one must count as new.
                if (PutBackIfGone(path, mark)) return;
                bool known;
                lock (_countGate)
                {
                    // Found again: under its old path, or another one (then the file is the same).
                    foreach (var k in _missing.Where(x => mark is { } m && (x.Value is { } was ? was == m : Path.GetFileName(x.Key) == m.Name)).Select(x => x.Key).ToList()) _missing.Remove(k);
                    known = mark is { } mk && !_known.Add(mk);
                }
                if (known)
                {
                    lock (_countGate) { _calTotal--; _psTotal--; }
                    RaiseCounters();
                    _log.Detail($"  left alone: {path} was already there under another path");
                    return;
                }
            }
            if (!typeChecked && LeaveOutCalibrationFrames(new[] { path }).Lights.Count == 0)
            {
                lock (_countGate) { _calTotal--; _psTotal--; }     // counted when it appeared
                RaiseCounters();
                return;
            }
            StatusChanged?.Invoke("⚙  Processing ...");

            if (_o.CalEnabled && ConfirmMismatches is null)
            {
                // A frame of a setup not checked yet (the first frame to arrive, or a new filter or
                // exposure): check it before calibrating.
                FrameInfo? info = null;
                bool isNew = false;
                try { info = FrameInfo.Read(path); lock (_checkedGroups) isNew = !_checkedGroups.Contains(info.GroupKey); }
                catch { /* reported when it is calibrated */ }
                if (isNew && !await CheckBeforeProcessingAsync(new[] { info! })) return;
            }

            string? calPath = null;
            bool nameClash = false, frameFailed = false;
            if (_o.CalEnabled)
            {
                calPath = await Task.Run(() => CalibrateFile(path, out nameClash));
                if (calPath is null && !typeChecked && PutBackIfGone(path, mark)) return;
                lock (_countGate) { if (calPath is not null) _calDone++; else { _calFailed++; _failedFrames++; frameFailed = true; } }
                RaiseCounters();
            }

            if (_cts.IsCancellationRequested) { StatusChanged?.Invoke("● Watching"); return; }

            if (_o.PlateSolveEnabled)
            {
                var src = calPath ?? path;
                bool ok;
                if (nameClash)
                {
                    // Refused for its output name: leave the raw frame exactly as it is.
                    _log.Error($"Not plate-solved: {Path.GetFileName(path)} was not calibrated (see above), and its raw file is left unchanged.");
                    ok = false;
                }
                else if (calPath is null && IsFz(path))
                {
                    // Solving in place edits the header, which a compressed raw frame can't take.
                    _log.Error($"Not plate-solved: {Path.GetFileName(path)} is compressed (.fz). Turn Calibration on (the calibrated copy is solved), or solve an uncompressed copy.");
                    ok = false;
                }
                else ok = await PlateSolver.SolveAsync(src, _o.Solvers, _log);
                if (!ok && !frameFailed && calPath is null && !typeChecked && PutBackIfGone(path, mark)) return;
                lock (_countGate) { if (ok) _psDone++; else { _psFailed++; if (!frameFailed) _failedFrames++; } }
                RaiseCounters();
            }

            if (calPath is not null && _o.OutputCompression is { Type: not FzType.None } fz)
                await Task.Run(() => CompressCalibrated(calPath, fz));
            if (!typeChecked) Remember(path);     // plate solving alone changes the file itself
            StatusChanged?.Invoke("● Watching");
        }
        finally
        {
            _processing.Release();
        }
    }

    /// <summary>Issues #30/#31: replaces Output\Calibrated\…\&lt;name&gt;_CAL.fits with &lt;name&gt;_CAL.fits.fz.
    /// The compressed file is read back and checked pixel by pixel first; the uncompressed file is
    /// deleted only after that check passes. On any failure the uncompressed file stays.</summary>
    private void CompressCalibrated(string calPath, FzOptions fz)
    {
        var fzPath = calPath + ".fz";
        try
        {
            var data = FitsFile.ReadImageDouble(calPath, out var hdu);
            var px = new float[data.Length];
            for (int i = 0; i < px.Length; i++) px[i] = (float)data[i];
            long before = new FileInfo(calPath).Length;
            var r = FzWriter.Write(fzPath, hdu.Cards, px, hdu.Width, hdu.Height, fz);
            File.Delete(calPath);
            double ratio = r.Bytes > 0 ? (double)before / r.Bytes : 0;
            _log.Success($"Compressed → {Path.GetFileName(fzPath)} ({fz.Describe()}): {before / 1048576.0:0.0} → {r.Bytes / 1048576.0:0.0} MB, {ratio:0.0}× smaller; verified" +
                         (fz.Lossless ? " (lossless)." : $" (largest change {r.MaxStepRatio:0.00} of a rounding step)."));
            if (r.InfinitePixels > 0)
                _log.Warn($"{Path.GetFileName(fzPath)}: {r.InfinitePixels} infinite pixel{(r.InfinitePixels == 1 ? "" : "s")} (usually where the master flat is 0) stored as blank (NaN): a quantized file can't hold infinity.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(fzPath)) File.Delete(fzPath); } catch { }
            _log.Error($"Compression failed for {Path.GetFileName(calPath)}: {ex.Message}. The uncompressed calibrated file was kept.");
        }
    }

    /// <summary>Calibrates one light frame into Output\Calibrated\[&lt;filter&gt;\]&lt;name&gt;_CAL.fits. Returns the
    /// output path, or null on failure (already logged).</summary>
    private string? CalibrateFile(string path, out bool nameClash)
    {
        nameClash = false;
        float[] px; List<string> cards;
        try
        {
            var flat = _flat;
            string? flatNote = null;
            if (_flats is not null && _flats.UsesLibrary)
            {
                var fc = _flats.Choose(FrameInfo.Read(path));
                if (!fc.Ok) { _log.Error($"Not calibrated: {Path.GetFileName(path)} — {fc.Problem}"); return null; }
                flat = _flats.Load(fc);
                flatNote = fc.Flat!.Name;
                _log.Detail($"  flat: {flatNote}");
            }
            if (_darks is not null && (_darks.UsesLibrary || _darks.Scaling))
            {
                var info = FrameInfo.Read(path);
                var c = _darks.Choose(info);
                if (!c.Ok) { _log.Error($"Not calibrated: {Path.GetFileName(path)} — {c.Problem}"); return null; }
                var dark = _darks.Load(c.Dark!);
                if (_darks.Scaling)
                {
                    var scaled = new ScaledDark
                    {
                        Bias = _bias!, Dark = dark,
                        BiasExposure = FrameInfo.FromMaster(_bias!).Exposure ?? 0,
                        DarkExposure = c.Dark!.Exposure!.Value,
                        TargetExposure = info.Exposure!.Value,
                    };
                    (px, cards, _, _) = CalibrationEngine.CalibrateLight(path, null, null, flat, scaled, null, flatNote);
                    _log.Detail($"  dark: {c.Dark.Name} scaled ×{scaled.Scale:0.#####}");
                }
                else
                {
                    (px, cards, _, _) = CalibrationEngine.CalibrateLight(path, _bias, dark, flat, null, c.Dark!.Name, flatNote);
                    _log.Detail($"  dark: {c.Dark.Name}");
                }
            }
            else
                (px, cards, _, _) = CalibrationEngine.CalibrateLight(path, _bias, _dark, flat, null, null, flatNote);
        }
        catch (CalibrationException ex)
        {
            _log.Error(ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            _log.Error($"Calibration failed for {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
        var outName = BaseName(path) + "_CAL.fits";
        try
        {
            var outDir = CalibratedDir;
            string shown = outName;
            if (_o.FilterSubfolders)
            {
                string? filter = null;
                try { filter = FrameInfo.Read(path).Filter; } catch { }
                var sub = FilterFolderName(filter);
                outDir = Path.Combine(CalibratedDir, sub);
                shown = sub + Path.DirectorySeparatorChar + outName;
            }
            Directory.CreateDirectory(outDir);
            var outPath = Path.Combine(outDir, outName);
            // x.fits and x.fits.fz (or x.fz, or the same name in two subfolders) give the same output
            // name: the second would overwrite the first. While the first one's run lasts, the second is
            // refused. The same file again (taken again under its old name) replaces its own output.
            string? owner = null;
            // Keyed on the full path, so two Batch rows that spell one folder differently
            // (D:/out, D:\out, D:\.\out) still meet. (A mapped drive and its UNC path still don't.)
            var key = Path.GetFullPath(outPath);
            lock (_outputs)
            {
                if (_outputs.TryGetValue(key, out var o) && !o.Run.Ended && !_seen.Comparer.Equals(o.Path, path)) owner = o.Path;
                else _outputs[key] = (path, _run);
            }
            if (owner is not null)
            {
                _log.Error($"Not calibrated: {Path.GetFileName(path)} would be written as {shown}, which {Path.GetFileName(owner)} was already calibrated to. Rename or move one of the two.");
                nameClash = true;
                return null;
            }
            lock (_outputs) _written.Add(key);     // before the file is there to be found
            try { FitsFile.WriteFloat32(outPath, cards, px); }
            catch
            {
                lock (_outputs) _outputs.Remove(key);     // nothing was written: the name is free again
                throw;
            }
            _log.Success($"Calibrated → {shown}");
            return outPath;
        }
        catch (Exception ex)
        {
            _log.Error($"Cannot write calibrated file {outName}: {ex.Message}");
            return null;
        }
    }

    private void RaiseCounters()
    {
        Counters cal, ps;
        lock (_countGate)
        {
            cal = new Counters(_calDone, _calFailed, _calTotal);
            ps = new Counters(_psDone, _psFailed, _psTotal);
        }
        CountersChanged?.Invoke(cal, ps);
    }

    public void Dispose()
    {
        Cancel();
        _cts.Dispose();
    }
}

/// <summary>Create Master Cal Files: combine a folder of raw frames and save the master.</summary>
public static class MasterBuilder
{
    /// <param name="frameType">"dark", "flat", "darkflat" or "bias" (used in the file name).</param>
    /// <param name="flatPlan">For flats (#9): what to subtract from each raw flat before combining;
    /// null = nothing (a warning is logged).</param>
    public static string? BuildAndSave(string inputDir, string outputDir, string frameType, double sigma,
                                       IActivityLog log, IProgress<double>? progress, CancellationToken ct,
                                       FlatDarkPlan? flatPlan = null, bool useMean = false)
    {
        var files = CalibrationPipeline.ListFolderFits(inputDir);
        if (files.Count == 0)
        {
            log.Error($"No FITS files found in: {inputDir}");
            return null;
        }
        List<FrameInfo> infos = new();
        try { infos = files.Select(FrameInfo.Read).ToList(); } catch { }
        foreach (var w in MatchRules.Consistency(infos, "Source", checkExposure: frameType is "dark" or "darkflat", checkFilter: frameType == "flat"))
            log.Warn(w);

        Func<FrameInfo, double[]?>? sub = null;
        List<string>? extra = null;
        if (frameType == "flat")
        {
            if (flatPlan is null)
                log.Warn("These flats are combined with nothing subtracted. The AAVSO method subtracts a dark-flat (or a master bias plus a scaled master dark) from each flat first.");
            else
            {
                var errs = flatPlan.Validate(infos);
                foreach (var e in errs) log.Error(e);
                if (errs.Count > 0)
                {
                    log.Error("Nothing was built: the frames to subtract don't match the flats (above).");
                    return null;
                }
                log.Info($"Subtracting {flatPlan.Describe()} from each flat before combining.");
                sub = flatPlan.SubtractionFor;
                extra = flatPlan.HeaderCards(infos);
            }
        }
        log.Info($"Building master {frameType} from {files.Count} frames (sigma={PyFloat.Repr(sigma)}, {(useMean ? "sigma-clipped mean" : "sigma-clipped median")}) …");
        if (useMean)
        {
            extra ??= new List<string>();
            extra.AddRange(FitsCard.String("COMBINE", "mean", "Sigma-clipped mean of the frames"));
            extra.Add(FitsCard.Real("COMBSIG", sigma, "Clipping threshold [sigma]"));
            extra.Add(FitsCard.Real("NCOMBINE", files.Count, "Number of frames combined"));
        }
        MasterFrame master;
        try
        {
            master = CalibrationEngine.Combine(files, sigma, w => log.Warn(w), progress, ct, sub, useMean);
        }
        catch (OperationCanceledException)
        {
            log.Warn("Master build cancelled.");
            return null;
        }
        catch (Exception ex)
        {
            log.Error($"Combine failed: {ex.Message}");
            return null;
        }
        var outName = CalibrationEngine.MasterFileName(frameType, master.Cards);
        var outPath = Path.Combine(outputDir, outName);
        try
        {
            Directory.CreateDirectory(outputDir);
            CalibrationEngine.SaveMaster(master, outPath, extra);
        }
        catch (Exception ex)
        {
            log.Error($"Cannot write {outName}: {ex.Message}");
            return null;
        }
        log.Success($"Master {frameType} saved → {outPath}");
        // #21: quality summary and warnings (the NaN count is part of it).
        MasterAnalysis.LogSummary(master, frameType, files.Count, useMean, outPath, log);
        return outPath;
    }
}
