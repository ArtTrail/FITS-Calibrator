// Pipeline test: batch (calibrate + ASTAP solve), #14 missing-master stop, and the folder watcher.
// All on scratch copies. Usage: Pipeline <scratchDir> <astapExe or "">
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;

string root = args[0]; string astap = args.Length > 1 ? args[1] : "";
var log = new ConsoleLog();
string darkP = @"C:\Users\Art\Documents\Astro Processing\Calibration Frames\Master Darks 1x1 Gain 0\master_dark_2026-11-17_Dark_-10.0_180.00_0_1x1.fits";
// The 11/30 flats (uncorrected) are now zipped by the user: FC_OLD_FLATS names an unzipped copy.
string flatP = Path.Combine(Environment.GetEnvironmentVariable("FC_OLD_FLATS") ?? @"C:\Users\Art\Documents\Astro Processing\Calibration Frames\Master Flats_1x1\11_30_2026", "master_flat_2026-11-30_V_-10.0_1.50_0_1x1.fits");
var lights = Directory.GetFiles(Environment.GetEnvironmentVariable("FC_LIGHTS_DIR") ?? @"W:\NINA Acquisitions\M 15\2026-12-08\LIGHT\V", "*.fits").OrderBy(f => f).Take(3).ToList();
int fails = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; }

// 1. Batch: 2 frames, dark+flat, plate solve
var inDir = Path.Combine(root, "batch_in"); if (Directory.Exists(inDir)) Directory.Delete(inDir, true); Directory.CreateDirectory(inDir);
foreach (var l in lights.Take(2)) File.Copy(l, Path.Combine(inDir, Path.GetFileName(l)));
var o = new PipelineOptions { InputDir = inDir, OutputDir = inDir, CalEnabled = true, UseMasterFiles = true, DarkPath = darkP, FlatPath = flatP,
                              PlateSolveEnabled = astap.Length > 0,
                              Solvers = new SolverSetup(SolverNames.Astap, SolverNames.None, astap, "", 0.5, true) };
Counters cal = default, ps = default;
using (var p = new CalibrationPipeline(o, log))
{
    p.CountersChanged += (c, s) => { cal = c; ps = s; };
    Check(p.BuildMasters(), "batch: masters load");
    await p.ScanExistingAsync();
}
var outs = Directory.GetFiles(Path.Combine(inDir, "Calibrated"));
Check(outs.Length == 2 && cal == new Counters(2, 0, 2), $"batch: 2 calibrated ({cal})");
if (astap.Length > 0)
{
    Check(ps == new Counters(2, 0, 2), $"batch: 2 solved ({ps})");
    var h = FitsFile.ReadHdus(outs[0])[0];
    double? ra = h.GetDouble("RA"), c1 = h.GetDouble("CRVAL1");
    Check(h.GetString("PLTSOLVD") == "T" && ra == c1, $"batch: PLTSOLVD=T, RA==CRVAL1 ({ra} vs {c1})");
    Check(!File.Exists(Path.ChangeExtension(outs[0], ".ini")) && !File.Exists(Path.ChangeExtension(outs[0], ".wcs")), "batch: .ini/.wcs removed");
    var px = FitsFile.ReadImageDouble(outs[0], out var hh);
    Check(hh.Bitpix == -32 && px.Length == 5496 * 3672, "batch: solved file still float32 5496x3672 and readable");
}
// re-scan must skip the Calibrated folder
using (var p = new CalibrationPipeline(o with { PlateSolveEnabled = false }, log))
{
    p.CountersChanged += (c, s) => cal = c;
    p.BuildMasters(); await p.ScanExistingAsync();
    Check(cal.Total == 2, $"rescan: Calibrated folder skipped (total {cal.Total})");
}

// 2. #14: a missing master stops before any frame
var in2 = Path.Combine(root, "missing_in"); if (Directory.Exists(in2)) Directory.Delete(in2, true); Directory.CreateDirectory(in2);
File.Copy(lights[0], Path.Combine(in2, Path.GetFileName(lights[0])));
using (var p = new CalibrationPipeline(o with { InputDir = in2, OutputDir = in2, FlatPath = Path.Combine(root, "moved_flat.fits"), PlateSolveEnabled = false }, log))
{
    bool ok = p.BuildMasters();
    Check(!ok && !Directory.Exists(Path.Combine(in2, "Calibrated")), "#14: missing master flat -> BuildMasters false, nothing written");
}
using (var p = new CalibrationPipeline(o with { InputDir = in2, OutputDir = in2, UseMasterFiles = false, DarkPath = Path.Combine(root, "empty_dark_dir"), FlatPath = null, PlateSolveEnabled = false }, log))
{
    Directory.CreateDirectory(Path.Combine(root, "empty_dark_dir"));
    Check(!p.BuildMasters(), "#14: empty raw dark folder -> BuildMasters false");
}

// 3. Watcher: a file copied in after start is calibrated
CalibrationPipeline.StabilityInterval = TimeSpan.FromSeconds(1);
var in3 = Path.Combine(root, "watch_in"); if (Directory.Exists(in3)) Directory.Delete(in3, true); Directory.CreateDirectory(Path.Combine(in3, "V"));
using (var p = new CalibrationPipeline(o with { InputDir = in3, OutputDir = in3, PlateSolveEnabled = false }, log))
{
    p.CountersChanged += (c, s) => cal = c;
    p.BuildMasters(); p.StartWatching(); await p.ScanExistingAsync();
    File.Copy(lights[2], Path.Combine(in3, "V", "new.tmp"));
    File.Move(Path.Combine(in3, "V", "new.tmp"), Path.Combine(in3, "V", "new.fits"));       // rename-on-complete
    File.Copy(lights[1], Path.Combine(in3, "V", "direct.fits"));                              // direct create
    var until = DateTime.Now.AddSeconds(60);
    while (cal.Done < 2 && DateTime.Now < until) await Task.Delay(500);
    Check(cal == new Counters(2, 0, 2), $"watch: 2 new frames calibrated, no duplicates ({cal})");
    Check(File.Exists(Path.Combine(in3, "Calibrated", "new_CAL.fits")) && File.Exists(Path.Combine(in3, "Calibrated", "direct_CAL.fits")), "watch: outputs present");
}

// 4–6. StarFix and the fallback chain (args[2] = StarFix install folder)
if (args.Length > 2)
{
    string sf = args[2];
    async Task<(bool ok, FitsHdu h)> SolveCopy(string tag, SolverSetup s, double raShift)
    {
        var d = Path.Combine(root, "solve_" + tag); if (Directory.Exists(d)) Directory.Delete(d, true); Directory.CreateDirectory(d);
        var f = Path.Combine(d, "frame.fits"); File.Copy(lights[0], f);
        if (raShift != 0) FitsFile.UpdatePrimaryHeader(f, c => { var ra = FitsCard.FindValue(c, "RA")!.AsDouble()!.Value; FitsFile.SetReal(c, "RA", ra + raShift); });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ok = await PlateSolver.SolveAsync(f, s, log);
        Console.WriteLine($"   ({tag}: {sw.Elapsed.TotalSeconds:0.0} s)");
        return (ok, FitsFile.ReadHdus(f)[0]);
    }
    var (ok4, h4) = await SolveCopy("starfix", new SolverSetup(SolverNames.StarFix, SolverNames.None, astap, sf, 0.5, false), 0);
    var c4 = AstapSolver.FieldCentre(h4.Cards)!.Value;
    Console.WriteLine($"   StarFix CRVAL {h4.GetDouble("CRVAL1")}, {h4.GetDouble("CRVAL2")}  centre {c4.Ra}, {c4.Dec}  RA/DEC {h4.GetDouble("RA")}, {h4.GetDouble("DEC")}");
    Check(ok4 && h4.GetString("PLTSOLVD") == "T" && Math.Abs(h4.GetDouble("RA")!.Value - c4.Ra) < 1e-12 && Math.Abs(h4.GetDouble("DEC")!.Value - c4.Dec) < 1e-12
          && Math.Abs(c4.Ra - 322.49284364) < 2e-6 && Math.Abs(c4.Dec - 12.16663334) < 2e-6,
          "StarFix primary: solved, PLTSOLVD=T, RA/DEC = field centre (matches astropy)");
    var (ok5, h5) = await SolveCopy("astapmissing", new SolverSetup(SolverNames.Astap, SolverNames.StarFix, Path.Combine(root, "no_astap.exe"), sf, 0.5, false), 0);
    Check(ok5 && h5.GetString("PLTSOLVD") == "T", "ASTAP fails -> StarFix fallback solves");
    var (ok6, h6) = await SolveCopy("wrongpos", new SolverSetup(SolverNames.StarFix, SolverNames.Astap, astap, sf, 0.5, true), 5.0);
    var c6 = AstapSolver.FieldCentre(h6.Cards)!.Value;
    Check(ok6 && h6.GetDouble("RA") == h6.GetDouble("CRVAL1") && Math.Abs(c6.Ra - c4.Ra) * Math.Cos(c4.Dec * Math.PI / 180) * 3600 < 3 && Math.Abs(c6.Dec - c4.Dec) * 3600 < 3,
          $"RA off by 5°: StarFix, ASTAP fail -> ASTAP blind solves; RA/DEC = CRVAL as in 2.x; centre within 3 arcsec of StarFix's ({c6.Ra}, {c6.Dec})");
    var (ok7, _) = await SolveCopy("allfail", new SolverSetup(SolverNames.StarFix, SolverNames.Astap, astap, sf, 0.5, false), 5.0);
    Check(!ok7, "RA off by 5°, no blind retry: reported FAILED");
}
Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");

class ConsoleLog : IActivityLog
{
    public void Log(LogLevel level, string m) { lock (this) Console.WriteLine($"   {level.Tag(),-8} {m}"); }
}
