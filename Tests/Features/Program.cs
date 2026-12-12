// Feature tests for #9 (dark-flats) and #15 (header checks, dark library, dark scaling, scaling test).
// Uses the user's real masters READ-ONLY; every file written goes under <scratch>.
// Usage: Features <scratchDir>
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;

string root = args[0];
var log = new ConsoleLog();
if (args.Length > 1 && args[1] == "bias")
{
    // Mean vs median combine on the real 100 raw bias frames (read-only); outputs in scratch.
    const string rawBias = @"C:\Users\Art\Documents\Astro Processing\Calibration Frames\BIAS 1x1 -10.0 Gain0";
    var med = MasterBuilder.BuildAndSave(rawBias, Path.Combine(root, "bias_median"), "bias", 3.0, log, null, CancellationToken.None);
    var mean = MasterBuilder.BuildAndSave(rawBias, Path.Combine(root, "bias_mean"), "bias", 3.0, log, null, CancellationToken.None, null, true);
    foreach (var (label, path) in new[] { ("median", med!), ("mean", mean!) })
    {
        var m = MasterFrame.Load(path);
        var distinct = m.Data.Take(2_000_000).Distinct().Count();
        Console.WriteLine($"{label,-7} clipped mean {DarkScalingTest.ClippedMean(m.Data.ToList()):0.000}  distinct values (first 2M px) {distinct}  COMBINE={FitsCard.FindValue(m.Cards, "COMBINE")?.AsString() ?? "-"} NCOMBINE={FitsCard.FindValue(m.Cards, "NCOMBINE")?.AsDouble()}  IMAGETYP={FitsCard.FindValue(m.Cards, "IMAGETYP")?.AsString()}");
    }
    return;
}
const string Cal = @"C:\Users\Art\Documents\Astro Processing\Calibration Frames";
string lib = Path.Combine(Cal, "Master Darks 1x1 Gain 0");
string dark180 = Path.Combine(lib, "master_dark_2026-11-17_Dark_-10.0_180.00_0_1x1.fits");
string dark240 = Path.Combine(lib, "master_dark_2026-11-17_Dark_-10.0_240.00_0_1x1.fits");
string dark30 = Path.Combine(lib, "master_dark_2026-11-21_Dark_-10.0_30.00_0_1x1.fits");
string dark1 = Path.Combine(lib, "master_dark_2026-11-21_Dark_-10.0_1.00_0_1x1.fits");
// The 11/30 flats (uncorrected) are now zipped by the user: FC_OLD_FLATS names an unzipped copy.
string OldFlat(string n) => Path.Combine(Environment.GetEnvironmentVariable("FC_OLD_FLATS") ?? Path.Combine(Cal, @"Master Flats_1x1\11_30_2026"), n);
string flatV = OldFlat("master_flat_2026-11-30_V_-10.0_1.50_0_1x1.fits");
string flatR = OldFlat("master_flat_2026-11-30_R_-10.0_2.96_0_1x1.fits");
string rawV = Directory.GetDirectories(Path.Combine(root, "vflats"), "V", SearchOption.AllDirectories)[0];
var light0 = Directory.GetFiles(Environment.GetEnvironmentVariable("FC_LIGHTS_DIR") ?? @"W:\NINA Acquisitions\M 15\2026-12-08\LIGHT\V", "*.fits").OrderBy(f => f).First();
int fails = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; }
string Fresh(string name) { var d = Path.Combine(root, name); if (Directory.Exists(d)) Directory.Delete(d, true); Directory.CreateDirectory(d); return d; }
string CopyWith(string src, string dir, string name, Action<List<string>>? edit = null)
{
    var f = Path.Combine(dir, name); File.Copy(src, f, true);
    if (edit is not null) FitsFile.UpdatePrimaryHeader(f, edit);
    return f;
}
void SetStr(List<string> c, string key, string val)
{
    int i = c.FindIndex(x => FitsCard.Keyword(x) == key);
    var card = FitsCard.String(key, val).First();
    if (i >= 0) c[i] = card; else c.Insert(c.FindIndex(x => FitsCard.Keyword(x) == "END") is int e && e >= 0 ? e : c.Count, card);
}
var work = Fresh("work");

// Show the header values the rules use
foreach (var f in new[] { light0, dark180, flatV, dark1 }) { var i = FrameInfo.Read(f); Console.WriteLine($"   {i.Name}: exp {i.Exposure} gain {i.Gain} off {i.Offset} bin {i.XBin}x{i.YBin} set {i.SetTemp} filt {i.Filter} type {i.ImageType} {i.Width}x{i.Height}"); }

// Test-only stand-ins (scratch copies): a "dark-flat" = the 1 s dark relabelled 1.5 s; a "bias" = the 1 s dark relabelled BIAS 0 s.
string fakeDf = CopyWith(dark1, work, "fake_darkflat_1.5s.fits", c => { FitsFile.SetReal(c, "EXPTIME", 1.5); FitsFile.SetReal(c, "EXPOSURE", 1.5); });
string fakeBias = CopyWith(dark1, work, "fake_bias.fits", c => { FitsFile.SetReal(c, "EXPTIME", 0.0); FitsFile.SetReal(c, "EXPOSURE", 0.0); SetStr(c, "IMAGETYP", "BIAS"); });

// ── #9 ────────────────────────────────────────────────────────────────────────
{
    var flat = MasterFrame.Load(flatV);
    var plan = new FlatDarkPlan { DarkFlat = MasterFrame.Load(fakeDf) };
    Check(plan.Validate(new[] { FrameInfo.FromMaster(flat) }).Count == 0, "#9 dark-flat (1.5 s) matches the V master flat (1.5 s)");
    var fixedFlat = plan.ApplyToMaster(flat);
    var df = plan.DarkFlat!;
    int i = 1836 * 5496 + 2748;
    Check(fixedFlat.Data[i] == flat.Data[i] - df.Data[i], $"#9 master flat − dark-flat at centre ({flat.Data[i]} − {df.Data[i]} = {fixedFlat.Data[i]})");
    var bad = new FlatDarkPlan { DarkFlat = MasterFrame.Load(dark1) };
    var errs = bad.Validate(new[] { FrameInfo.FromMaster(flat) });
    Check(errs.Any(e => e.Contains("exposure 1 s") && e.Contains("1.5 s")), "#9 1 s dark vs 1.5 s flat -> exposure mismatch: " + string.Join(" | ", errs));
}
{
    // Master Frames tab: raw V flats with the dark-flat subtracted before combining
    var outDir = Fresh("mf_out");
    var plan = new FlatDarkPlan { DarkFlat = MasterFrame.Load(fakeDf) };
    var path = MasterBuilder.BuildAndSave(rawV, outDir, "flat", 3.0, log, null, CancellationToken.None, plan);
    var plain = MasterBuilder.BuildAndSave(rawV, Fresh("mf_plain"), "flat", 3.0, log, null, CancellationToken.None, null);
    var m = MasterFrame.Load(path!); var p0 = MasterFrame.Load(plain!);
    var info = FrameInfo.FromMaster(m);
    int i = 1836 * 5496 + 2748;
    double expect = p0.Data[i] - plan.DarkFlat!.Data[i];
    Check(info.DarkFlatSubtracted && FitsCard.FindValue(m.Cards, "DFLATEXP")?.AsDouble() == 1.5,
          $"#9 Master Frames: DFLATSUB + DFLATEXP written ({FitsCard.FindValue(m.Cards, "DFLATSUB")?.AsString()})");
    Check(Math.Abs(m.Data[i] - expect) < 1e-2, $"#9 combined(flat − df) == combined(flat) − df at centre ({m.Data[i]} vs {expect})");
    var dfm = MasterBuilder.BuildAndSave(rawV, Fresh("mf_df"), "darkflat", 3.0, log, null, CancellationToken.None);
    Check(Path.GetFileName(dfm!).StartsWith("master_darkflat_"), "#9 dark-flat frame type file name: " + Path.GetFileName(dfm!));
    // fix an existing master flat: alone in a folder, rebuilt with the dark-flat subtracted
    var single = Fresh("single"); File.Copy(flatV, Path.Combine(single, Path.GetFileName(flatV)));
    var fixedPath = MasterBuilder.BuildAndSave(single, Fresh("single_out"), "flat", 3.0, log, null, CancellationToken.None, plan);
    var fx = MasterFrame.Load(fixedPath!); var orig = MasterFrame.Load(flatV);
    Check(FrameInfo.FromMaster(fx).DarkFlatSubtracted && Math.Abs(fx.Data[i] - (orig.Data[i] - plan.DarkFlat!.Data[i])) < 1e-2,
          $"#9 single old master flat re-processed: {orig.Data[i]} − {plan.DarkFlat!.Data[i]} → {fx.Data[i]}, DFLATSUB written");

    // pipeline: master flat already DFLATSUB + dark-flat ticked -> stop
    var o = new PipelineOptions { InputDir = Fresh("in9"), OutputDir = Path.Combine(root, "in9"), CalEnabled = true, UseMasterFiles = true,
                                  DarkPath = dark180, FlatPath = path, DarkFlatPath = fakeDf };
    using (var pl = new CalibrationPipeline(o, log)) Check(!pl.BuildMasters(), "#9 already-dark-calibrated master flat + dark-flat -> stops");
    using (var pl = new CalibrationPipeline(o with { DarkFlatPath = dark1, FlatPath = flatV }, log)) Check(!pl.BuildMasters(), "#9 mismatched dark-flat in a run -> stops with an error");
    using (var pl = new CalibrationPipeline(o with { DarkFlatPath = null, FlatPath = flatV }, log)) Check(pl.BuildMasters(), "#9 old master flat without dark-flat -> warning only, run continues");
    using (var pl = new CalibrationPipeline(o with { DarkFlatPath = fakeDf, FlatPath = flatV }, log)) Check(pl.BuildMasters(), "#9 old master flat + matching dark-flat -> subtracted, run continues");
    // raw mode, dark-flat folder subtracted before combining
    var dfDir = Fresh("df_raw"); File.Copy(fakeDf, Path.Combine(dfDir, "a.fits")); File.Copy(fakeDf, Path.Combine(dfDir, "b.fits")); File.Copy(fakeDf, Path.Combine(dfDir, "c.fits"));
    using (var pl = new CalibrationPipeline(o with { UseMasterFiles = false, DarkPath = null, FlatPath = rawV, DarkFlatPath = dfDir }, log))
        Check(pl.BuildMasters(), "#9 raw-folders mode: raw dark-flats combined and subtracted from each raw flat");
}

// ── #15 ───────────────────────────────────────────────────────────────────────
{
    var inDir = Fresh("in15"); var l1 = CopyWith(light0, inDir, "l180.fits");
    var o = new PipelineOptions { InputDir = inDir, OutputDir = inDir, CalEnabled = true, UseMasterFiles = true, DarkPath = dark180, FlatPath = flatV };
    using (var pl = new CalibrationPipeline(o, log))
    {
        pl.BuildMasters();
        var r = pl.CheckLights(new[] { FrameInfo.Read(l1) });
        Check(r.Problems.Count == 0, "#15 matched dark + flat -> no problems" + (r.Problems.Count > 0 ? ": " + string.Join(" | ", r.Problems) : ""));
    }
    using (var pl = new CalibrationPipeline(o with { DarkPath = dark30, FlatPath = flatR }, log))
    {
        pl.BuildMasters();
        var r = pl.CheckLights(new[] { FrameInfo.Read(l1) });
        Check(r.Problems.Any(p => p.Contains("exposure 30 s")) && r.Problems.Any(p => p.Contains("filter R")), "#15 30 s dark + R flat on 180 s V lights -> 2 problems: " + string.Join(" | ", r.Problems));
    }
    // batch: Cancel processes nothing; Proceed processes
    using (var pl = new CalibrationPipeline(o with { DarkPath = dark30 }, log))
    {
        pl.ConfirmMismatches = _ => Task.FromResult(false);
        pl.BuildMasters(); await pl.ScanExistingAsync();
        Check(!Directory.Exists(Path.Combine(inDir, "Calibrated")), "#15 batch Cancel -> nothing calibrated");
    }
    using (var pl = new CalibrationPipeline(o with { DarkPath = dark30 }, log))
    {
        pl.ConfirmMismatches = _ => Task.FromResult(true);
        pl.BuildMasters(); await pl.ScanExistingAsync();
        Check(File.Exists(Path.Combine(inDir, "Calibrated", "l180_CAL.fits")), "#15 batch Proceed anyway -> calibrated");
    }
    // monitor (no confirm): mismatch stops
    Directory.Delete(Path.Combine(inDir, "Calibrated"), true);
    string? stopped = null;
    using (var pl = new CalibrationPipeline(o with { DarkPath = dark30 }, log))
    {
        pl.StopRequested += s => stopped = s;
        pl.BuildMasters(); await pl.ScanExistingAsync();
        Check(stopped is not null && pl.IsCancelled && !Directory.Exists(Path.Combine(inDir, "Calibrated")), "#15 monitor mismatch -> stops, nothing calibrated");
    }

    // Library: 180 s light -> 180 s dark; output pixels identical to the fixed-dark calibration
    var fixedOut = CalibrationEngine.CalibrateLight(l1, null, MasterFrame.Load(dark180), MasterFrame.Load(flatV));
    using (var pl = new CalibrationPipeline(o with { DarkPath = lib, DarkLibrary = true }, log))
    {
        Check(pl.BuildMasters(), "#15 dark library indexed");
        var r = pl.CheckLights(new[] { FrameInfo.Read(l1) });
        Check(r.Problems.Count == 0 && r.Notes.Any(n => n.Contains("180.00")), "#15 library picks the 180 s dark: " + string.Join(" | ", r.Notes));
        await pl.ScanExistingAsync();
        var px = FitsFile.ReadImageDouble(Path.Combine(inDir, "Calibrated", "l180_CAL.fits"), out var hh);
        bool same = true; for (int i = 0; i < px.Length; i++) if ((float)px[i] != fixedOut.Pixels[i]) { same = false; break; }
        Check(same && FitsCard.FindValue(hh.Cards, "DARKFILE") is not null, "#15 library result == fixed 180 s dark result (pixel-identical), DARKFILE recorded");
    }
    var l42 = CopyWith(light0, Fresh("in42"), "l42.fits", c => { FitsFile.SetReal(c, "EXPTIME", 42.0); FitsFile.SetReal(c, "EXPOSURE", 42.0); });
    using (var pl = new CalibrationPipeline(o with { DarkPath = lib, DarkLibrary = true }, log))
    {
        pl.BuildMasters();
        var r = pl.CheckLights(new[] { FrameInfo.Read(l42) });
        Check(r.Problems.Any(p => p.Contains("No master dark") && p.Contains("42 s")), "#15 42 s light, no 42 s dark, scaling off -> problem: " + string.Join(" | ", r.Problems));
    }
    // Scaling
    using (var pl = new CalibrationPipeline(o with { DarkPath = lib, DarkLibrary = true, ScaleDarks = true, BiasPath = fakeBias }, log))
    {
        Check(pl.BuildMasters(), "#15 scaling with a bias-type master bias -> ok");
        var r = pl.CheckLights(new[] { FrameInfo.Read(l42) });
        Check(r.Problems.Count == 0 && r.Notes.Any(n => n.Contains("45.00") && n.Contains("×0.93333")), "#15 42 s light scaled down from the 45 s dark ×0.93333: " + string.Join(" | ", r.Notes.Concat(r.Problems)));
    }
    using (var pl = new CalibrationPipeline(o with { DarkPath = dark30, ScaleDarks = true, BiasPath = fakeBias }, log))
    {
        pl.BuildMasters();
        var r = pl.CheckLights(new[] { FrameInfo.Read(l1) });
        Check(r.Problems.Any(p => p.Contains("only scaled down")), "#15 30 s dark for 180 s lights -> refused (no scaling up)");
    }
    using (var pl = new CalibrationPipeline(o with { DarkPath = dark240, ScaleDarks = true, BiasPath = dark1 }, log))
        Check(!pl.BuildMasters(), "#15 a 1 s master dark as the bias -> refused");
    using (var pl = new CalibrationPipeline(o with { DarkPath = dark240, ScaleDarks = true, BiasPath = null }, log))
        Check(!pl.BuildMasters(), "#15 scaling without a bias -> refused");
    // scaled calibration of a real 180 s light from the 240 s dark vs the real 180 s dark
    var sd = new ScaledDark { Bias = MasterFrame.Load(fakeBias), Dark = MasterFrame.Load(dark240), BiasExposure = 0, DarkExposure = 240, TargetExposure = 180 };
    var sc = CalibrationEngine.CalibrateLight(l1, null, null, MasterFrame.Load(flatV), sd);
    var diff = new List<double>(); for (int y = 1736; y < 1936; y++) for (int x = 2648; x < 2848; x++) diff.Add(sc.Pixels[y * 5496 + x] - fixedOut.Pixels[y * 5496 + x]);
    double dm = DarkScalingTest.ClippedMean(diff);
    Check(Math.Abs(dm) < 1.0 && FitsCard.FindValue(sc.Cards, "DARKSCAL")?.AsDouble() == 0.75, $"#15 240 s dark scaled to 180 s: centre differs from the real 180 s dark by {dm:0.00} ADU; DARKSCAL=0.75 recorded");

    // Test Dark Scaling tool (issue table: 240 -> 180 with the 1 s dark as reference)
    var rep = DarkScalingTest.Run(dark1, dark240, dark180);
    foreach (var row in rep.Rows) Console.WriteLine($"   {row.Region,-20} scaled {row.ScaledError,7:0.00}  unscaled {row.UnscaledError,7:0.00}  dark signal {row.DarkSignal,7:0.00}");
    var re = rep.Rows.First(r => r.Region == "Right edge");
    Check(rep.Problems.Any(p => p.Contains("not a bias")) && Math.Abs(re.ScaledError) < 1 && re.UnscaledError > 5, "#15 scaling test: 1 s dark flagged as not a bias; right edge scaled error < 1 ADU, unscaled > 5 ADU");
}

// ── A Calibrated subfolder for each filter ────────────────────────────────────
{
    Check(CalibrationPipeline.FilterFolderName("V") == "V" && CalibrationPipeline.FilterFolderName(" SR ") == "SR"
          && CalibrationPipeline.FilterFolderName(null) == "No filter" && CalibrationPipeline.FilterFolderName("  ") == "No filter"
          && CalibrationPipeline.FilterFolderName("H/a") == "H_a" && CalibrationPipeline.FilterFolderName("..") == "No filter"
          && CalibrationPipeline.FilterFolderName("R:1") == "R_1",
          "filter folders: V, ' SR '→SR, none→No filter, H/a→H_a, ..→No filter, R:1→R_1");
    var inDir = Fresh("insub");
    var nina = Directory.CreateDirectory(Path.Combine(inDir, "night")).FullName;
    CopyWith(light0, nina, "lv.fits");
    CopyWith(light0, nina, "lr.fits", c => SetStr(c, "FILTER", "R"));
    CopyWith(light0, nina, "lsr.fits", c => SetStr(c, "FILTER", "SR"));
    CopyWith(light0, nina, "lnone.fits", c => c.RemoveAll(x => FitsCard.Keyword(x) == "FILTER"));
    var o = new PipelineOptions { InputDir = inDir, OutputDir = inDir, CalEnabled = true, UseMasterFiles = true, BiasPath = fakeBias, FilterSubfolders = true };
    using (var pl = new CalibrationPipeline(o, log))
    {
        pl.ConfirmMismatches = _ => Task.FromResult(true);
        Check(pl.BuildMasters(), "filter folders: masters loaded");
        await pl.ScanExistingAsync();
    }
    string C(params string[] p) => Path.Combine(new[] { inDir, "Calibrated" }.Concat(p).ToArray());
    Check(File.Exists(C("V", "lv_CAL.fits")) && File.Exists(C("R", "lr_CAL.fits")) && File.Exists(C("SR", "lsr_CAL.fits")) && File.Exists(C("No filter", "lnone_CAL.fits")),
          "filter folders: V, R, SR and No filter each hold their light");
    Check(Directory.GetFiles(C()).Length == 0, "filter folders: nothing left loose in Calibrated");
    // A second run over the same folder (Output = Input) must not pick up the subfolders' files.
    using (var pl = new CalibrationPipeline(o, log))
    {
        pl.ConfirmMismatches = _ => Task.FromResult(true);
        pl.BuildMasters(); await pl.ScanExistingAsync();
    }
    var all = Directory.GetFiles(C(), "*", SearchOption.AllDirectories);
    Check(all.Length == 4 && !all.Any(f => f.Contains("_CAL_CAL")), "filter folders: a second run doesn't re-process Calibrated\\<filter>\\ files (" + all.Length + " files)");
    // Pixels identical to the same light calibrated without subfolders.
    var flatOut = Fresh("insub_flat"); CopyWith(light0, flatOut, "lv.fits");
    using (var pl = new CalibrationPipeline(o with { InputDir = flatOut, OutputDir = flatOut, FilterSubfolders = false }, log))
    {
        pl.ConfirmMismatches = _ => Task.FromResult(true);
        pl.BuildMasters(); await pl.ScanExistingAsync();
    }
    Check(File.Exists(Path.Combine(flatOut, "Calibrated", "lv_CAL.fits")), "filter folders off: light goes into Calibrated itself");
    var pa = FitsFile.ReadImageDouble(C("V", "lv_CAL.fits"), out _); var pb = FitsFile.ReadImageDouble(Path.Combine(flatOut, "Calibrated", "lv_CAL.fits"), out _);
    Check(pa.SequenceEqual(pb), "filter folders: calibrated pixels identical with the option on or off");
}

// ── Night plan: several folders, one set of masters ────────────────────────────
{
    var saveInterval = CalibrationPipeline.StabilityInterval;
    CalibrationPipeline.StabilityInterval = TimeSpan.FromMilliseconds(200);
    var plan = Fresh("plan");
    string inA = Directory.CreateDirectory(Path.Combine(plan, "A_in", "LIGHT")).FullName, outA = Path.Combine(plan, "A_out");
    string inB = Directory.CreateDirectory(Path.Combine(plan, "B_in", "LIGHT")).FullName, outB = Path.Combine(plan, "B_out");
    string inC = Path.Combine(plan, "C_in", "LIGHT"), outC = Path.Combine(plan, "C_out");
    CopyWith(light0, inA, "a1.fits");
    CopyWith(light0, inB, "b1.fits", c => SetStr(c, "FILTER", "R"));      // the V flat doesn't match
    var capture = new CaptureLog(log);
    var hubO = new PipelineOptions { InputDir = inA, OutputDir = outA, CalEnabled = true, UseMasterFiles = true, DarkPath = dark180, FlatPath = flatV };
    using var hub = new CalibrationPipeline(hubO, capture);
    Check(hub.BuildMasters(), "night plan: masters loaded once by the hub");
    var a = hub.ForFolder(inA, outA, new PrefixedLog(capture, "Target A"));
    var b = hub.ForFolder(inB, outB, new PrefixedLog(capture, "Target B"));
    string? bStopped = null; b.StopRequested += s => bStopped = s;
    Directory.CreateDirectory(outA); Directory.CreateDirectory(outB);
    a.StartWatching(); b.StartWatching();
    await Task.WhenAll(a.ScanExistingAsync(), b.ScanExistingAsync());
    Check(File.Exists(Path.Combine(outA, "Calibrated", "a1_CAL.fits")), "night plan: row A calibrated into its own output folder");
    Check(bStopped is not null && b.IsCancelled && !Directory.Exists(Path.Combine(outB, "Calibrated")), "night plan: row B (R lights, V flat) stops alone, nothing written");
    Check(!a.IsCancelled && !hub.IsCancelled, "night plan: row A and the hub keep going after B stops");
    Check(capture.Lines.Any(l => l.StartsWith("[Target B] Header check") && l.Contains("other rows carry on")), "night plan: B's mismatch logged as [Target B] … the other rows carry on");
    Check(capture.Lines.Any(l => l.StartsWith("[Target A] ") && l.Contains("a1_CAL.fits")), "night plan: A's lines start with [Target A]");
    // Pixels identical to a plain single-folder run with the same masters.
    var single = CalibrationEngine.CalibrateLight(Path.Combine(inA, "a1.fits"), null, MasterFrame.Load(dark180), MasterFrame.Load(flatV));
    var pxA = FitsFile.ReadImageDouble(Path.Combine(outA, "Calibrated", "a1_CAL.fits"), out _);
    bool same = true; for (int i = 0; i < pxA.Length; i++) if ((float)pxA[i] != single.Pixels[i]) { same = false; break; }
    Check(same, "night plan: row A's pixels identical to a single-folder calibration");
    // A new frame landing in A while watching is processed.
    CopyWith(light0, inA, "a2.fits");
    for (int i = 0; i < 100 && !File.Exists(Path.Combine(outA, "Calibrated", "a2_CAL.fits")); i++) await Task.Delay(200);
    Check(File.Exists(Path.Combine(outA, "Calibrated", "a2_CAL.fits")), "night plan: a frame landing in row A while watching is calibrated");
    // Row C's folder doesn't exist yet: it waits, then watches once it appears.
    var c = hub.ForFolder(inC, outC, new PrefixedLog(capture, "Target C"));
    Directory.CreateDirectory(outC);
    var wait = c.WaitForInputFolderAsync(TimeSpan.FromMilliseconds(100));
    await Task.Delay(500);
    Check(!wait.IsCompleted, "night plan: row C waits while its folder doesn't exist");
    Directory.CreateDirectory(inC);
    Check(await wait, "night plan: row C's wait ends when the folder appears");
    c.StartWatching(); await c.ScanExistingAsync();
    CopyWith(light0, inC, "c1.fits");
    for (int i = 0; i < 100 && !File.Exists(Path.Combine(outC, "Calibrated", "c1_CAL.fits")); i++) await Task.Delay(200);
    Check(File.Exists(Path.Combine(outC, "Calibrated", "c1_CAL.fits")), "night plan: a frame in row C's new folder is calibrated");
    // Cancelling a waiting row ends its wait.
    var d = hub.ForFolder(Path.Combine(plan, "never"), Path.Combine(plan, "never_out"), capture);
    var dw = d.WaitForInputFolderAsync(TimeSpan.FromMilliseconds(100));
    d.Cancel();
    Check(!await dw, "night plan: Stop ends a row's wait for its folder");
    a.Dispose(); b.Dispose(); c.Dispose(); d.Dispose();
    CalibrationPipeline.StabilityInterval = saveInterval;
}

// ── Regression: plain path unchanged (flat had no DFLATSUB → warning only) ──────
Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");

class CaptureLog : IActivityLog
{
    private readonly IActivityLog _inner;
    public List<string> Lines { get; } = new();
    public CaptureLog(IActivityLog inner) => _inner = inner;
    public void Log(LogLevel level, string m) { lock (Lines) Lines.Add(m); _inner.Log(level, m); }
}

class ConsoleLog : IActivityLog
{
    public void Log(LogLevel level, string m) { lock (this) Console.WriteLine($"   {level.Tag(),-8} {(m.Length > 230 ? m[..230] + "…" : m)}"); }
}
