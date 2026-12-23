// Issues #30/#31 test: .fz input through the whole pipeline, compressed output, master building from
// .fz frames, the plate-solve guard and the folder watcher. Masters are read-only; everything written
// goes into scratch.
// Usage: Compression <scratchDir>   — scratchDir holds raw.fits (an ASI183 SI light) and astropy-made
// raw_RICE_1.fits.fz + raw_GZIP_2.fits.fz of the same frame.
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;

string root = args[0];
var log = new ConsoleLog();
string cur = @"C:\Users\Art\Documents\Astro Processing\Calibration Frames\Current";
string bias = Path.Combine(cur, "Master Bias 1x1 Gain 0", "master_bias_2026-12-09_Dark_-10.0_0.00_0_1x1.fits");
string dark = Path.Combine(cur, "Master Dark_Scaled 1x1 Gain 0 Mean", "master_dark_2026-11-21_Dark_-10.0_360.00_0_1x1.fits");
string flat = Path.Combine(cur, "Master Flats with DarkFlats cal", "master_flat_2026-11-30_SI_-10.0_3.75_0_1x1.fits");
string raw = Path.Combine(root, "raw.fits"), rice = Path.Combine(root, "raw_RICE_1.fits.fz"), gz2 = Path.Combine(root, "raw_GZIP_2.fits.fz");
int fails = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; }

string Fresh(string name)
{
    var d = Path.Combine(root, name);
    if (Directory.Exists(d)) Directory.Delete(d, true);
    Directory.CreateDirectory(d);
    return d;
}

PipelineOptions Opt(string dir) => new()
{
    InputDir = dir, OutputDir = dir, CalEnabled = true, UseMasterFiles = true,
    BiasPath = bias, DarkPath = dark, ScaleDarks = true, FlatPath = flat,
};

async Task<(Counters Cal, Counters Ps)> Run(PipelineOptions o)
{
    Counters c = default, s = default;
    using var p = new CalibrationPipeline(o, log);
    p.CountersChanged += (a, b) => { c = a; s = b; };
    if (!p.BuildMasters()) { Console.WriteLine("   masters failed"); return (c, s); }
    await p.ScanExistingAsync();
    return (c, s);
}

// 0. Names
Check(CalibrationPipeline.IsFits("a.fits.fz") && CalibrationPipeline.IsFits("a.FZ") && !CalibrationPipeline.IsFits("a.fz.part"), "IsFits accepts .fz");
Check(CalibrationPipeline.BaseName(@"x\a.b.fits.fz") == "a.b" && CalibrationPipeline.BaseName("a.fts") == "a" && CalibrationPipeline.BaseName("a.fz") == "a", "BaseName strips .fits.fz / .fz / .fts");

// 1. Reference: the plain raw frame, uncompressed output
var dA = Fresh("cmp_plain");
File.Copy(raw, Path.Combine(dA, "light.fits"));
var (cA, _) = await Run(Opt(dA));
var refPath = Path.Combine(dA, "Calibrated", "light_CAL.fits");
Check(cA == new Counters(1, 0, 1) && File.Exists(refPath), $"plain raw calibrated ({cA})");
var refPx = FitsFile.ReadImageDouble(refPath, out var refHdu);

// 2. .fz inputs (RICE_1 and GZIP_2), uncompressed output: pixels identical to the plain frame's
var dB = Fresh("cmp_fzin");
File.Copy(rice, Path.Combine(dB, "light_r.fits.fz"));
File.Copy(gz2, Path.Combine(dB, "light_g.fits.fz"));
var (cB, _) = await Run(Opt(dB));
Check(cB == new Counters(2, 0, 2), $".fz inputs calibrated ({cB})");
foreach (var n in new[] { "light_r_CAL.fits", "light_g_CAL.fits" })
{
    var f = Path.Combine(dB, "Calibrated", n);
    bool same = File.Exists(f) && FitsFile.ReadImageDouble(f, out _).AsSpan().SequenceEqual(refPx);
    Check(same, $".fz input → {n} pixel-identical to calibrating the uncompressed frame");
    if (File.Exists(f))
    {
        var h = FitsFile.ReadHdus(f)[0];
        Check(h.GetString("FILTER") == "SI" && h.GetDouble("EXPTIME") == 43 && h.GetString("ZCMPTYPE") is null && h.GetString("ZIMAGE") is null,
              $"{n}: header carried over (FILTER/EXPTIME), no compression keywords");
    }
}

// 3. Compressed output, RICE_1 q16 DITHER_2: .fits.fz only, within half a step of the reference
var dC = Fresh("cmp_fzout");
File.Copy(rice, Path.Combine(dC, "light.fits.fz"));
var (cC, _) = await Run(Opt(dC) with { OutputCompression = new FzOptions { Type = FzType.Rice1, QuantizeLevel = 16, Dither = FzDither.SubtractiveDither2 } });
var outFz = Path.Combine(dC, "Calibrated", "light_CAL.fits.fz");
var calFiles = Directory.GetFiles(Path.Combine(dC, "Calibrated"));
Check(cC == new Counters(1, 0, 1) && File.Exists(outFz) && calFiles.Length == 1, $"RICE_1 output: only light_CAL.fits.fz left ({string.Join(", ", calFiles.Select(Path.GetFileName))})");
if (File.Exists(outFz))
{
    var px = FitsFile.ReadImageDouble(outFz, out var hz);
    double maxD = 0, sum = 0;
    for (int i = 0; i < px.Length; i++) { double d = px[i] - refPx[i]; sum += d; maxD = Math.Max(maxD, Math.Abs(d)); }
    double meanD = sum / px.Length;
    long size = new FileInfo(outFz).Length;
    Console.WriteLine($"      size {size / 1048576.0:0.0} MB ({80.7 * 1048576 / size:0.0}× smaller), max |Δ| {maxD:0.000} ADU, mean Δ {meanD:+0.0000;-0.0000} ADU");
    Check(hz.IsCompressed && hz.Tiles!.CmpType == "RICE_1" && hz.Tiles.Quantiz == "SUBTRACTIVE_DITHER_2", "output is RICE_1 / SUBTRACTIVE_DITHER_2");
    Check(maxD < 10 && Math.Abs(meanD) < 0.01, "decoded output matches the uncompressed calibration (small, unbiased rounding)");
    Check(hz.Cards.Where(c => !c.StartsWith("SIMPLE") && !c.StartsWith("BITPIX") && !c.StartsWith("NAXIS")).SequenceEqual(
          refHdu.Cards.Where(c => !c.StartsWith("SIMPLE") && !c.StartsWith("BITPIX") && !c.StartsWith("NAXIS"))),
          "compressed header: every card of the uncompressed _CAL kept, in order");
}

// 4. Lossless GZIP_2 output: decodes to exactly the reference
var dD = Fresh("cmp_lossless");
File.Copy(raw, Path.Combine(dD, "light.fits"));
var (cD, _) = await Run(Opt(dD) with { OutputCompression = new FzOptions { Type = FzType.Gzip2, QuantizeLevel = 0 } });
var outL = Path.Combine(dD, "Calibrated", "light_CAL.fits.fz");
Check(cD.Done == 1 && File.Exists(outL) && FitsFile.ReadImageDouble(outL, out _).AsSpan().SequenceEqual(refPx), "GZIP_2 lossless output decodes to exactly the uncompressed calibration");

// 5. Filter subfolders + compression
var dE = Fresh("cmp_filter");
File.Copy(gz2, Path.Combine(dE, "light.fits.fz"));
await Run(Opt(dE) with { FilterSubfolders = true, OutputCompression = new FzOptions() });
Check(File.Exists(Path.Combine(dE, "Calibrated", "SI", "light_CAL.fits.fz")), "filter subfolder + compression → Calibrated\\SI\\light_CAL.fits.fz");

// 6. Master building from .fz frames = from the plain frames
var m1 = CalibrationEngine.Combine(new[] { raw, rice, gz2 }, 3.0, null, null, CancellationToken.None, null, true);
var m2 = CalibrationEngine.Combine(new[] { raw, raw, raw }, 3.0, null, null, CancellationToken.None, null, true);
Check(m1.Data.AsSpan().SequenceEqual(m2.Data), "Combine: .fz frames give the same master as the uncompressed frames");

// 7. Plate solving a compressed raw frame in place is refused (Calibration off)
var dF = Fresh("cmp_solve");
var fzIn = Path.Combine(dF, "light.fits.fz");
File.Copy(rice, fzIn);
var before = File.ReadAllBytes(fzIn);
var (_, psF) = await Run(new PipelineOptions { InputDir = dF, OutputDir = dF, CalEnabled = false, PlateSolveEnabled = true,
                                               Solvers = new SolverSetup(SolverNames.Astap, SolverNames.None, @"C:\Program Files\astap\astap.exe", "", 0.5, false) });
Check(psF == new Counters(0, 1, 1) && File.ReadAllBytes(fzIn).AsSpan().SequenceEqual(before), $"Calibration off + plate solve on a .fz: refused, file untouched ({psF})");

// 7b. The Start check finds those .fz frames before the run (recursive; plain .fits and the
//     folder's own Calibrated output are not counted)
var dH = Fresh("cmp_precheck");
Directory.CreateDirectory(Path.Combine(dH, "SI"));
Directory.CreateDirectory(Path.Combine(dH, "Calibrated"));
File.Copy(rice, Path.Combine(dH, "SI", "a.fits.fz"));
File.Copy(raw, Path.Combine(dH, "b.fits"));
File.Copy(rice, Path.Combine(dH, "Calibrated", "old_CAL.fits.fz"));
var found = CalibrationPipeline.CompressedInputs(dH, dH);
Check(found.Count == 1 && Path.GetFileName(found[0]) == "a.fits.fz", $"Start check: finds the .fz in a subfolder, skips plain .fits and Calibrated output ({found.Count})");
Check(CalibrationPipeline.CompressedInputs(dH, Path.Combine(root, "elsewhere")).Count == 2, "Start check: output elsewhere → the input's Calibrated folder is just another subfolder");
Check(CalibrationPipeline.CompressedInputs(Path.Combine(root, "missing"), dH).Count == 0, "Start check: missing input folder → nothing (Night plan waits for it)");

// 8. Watcher picks up a .fits.fz written under a temporary name and renamed
CalibrationPipeline.StabilityInterval = TimeSpan.FromSeconds(1);
var dG = Fresh("cmp_watch");
using (var p = new CalibrationPipeline(Opt(dG) with { OutputCompression = new FzOptions() }, log))
{
    Counters c = default;
    p.CountersChanged += (a, _) => c = a;
    p.BuildMasters(); p.StartWatching(); await p.ScanExistingAsync();
    File.Copy(gz2, Path.Combine(dG, "new.tmp"));
    File.Move(Path.Combine(dG, "new.tmp"), Path.Combine(dG, "new.fits.fz"));
    var until = DateTime.Now.AddSeconds(90);
    while (c.Done < 1 && DateTime.Now < until) await Task.Delay(500);
    await Task.Delay(3000);   // compression runs after the counter changes
    Check(c == new Counters(1, 0, 1) && File.Exists(Path.Combine(dG, "Calibrated", "new_CAL.fits.fz")), $"watcher: .fits.fz arrival calibrated and compressed ({c})");
}

// 9. Unsupported compression gets a clear message
var hc = Path.Combine(root, "raw_HCOMPRESS_1.fits.fz");
if (File.Exists(hc))
{
    string msg = "";
    try { FitsFile.ReadImageDouble(hc, out _); } catch (Exception ex) { msg = ex.Message; }
    Check(msg.Contains("HCOMPRESS_1") && msg.Contains("does not read"), "HCOMPRESS_1 → clear 'not supported' message");
}

Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
return fails;

class ConsoleLog : IActivityLog
{
    public void Log(LogLevel level, string m) { lock (this) Console.WriteLine($"   {level.Tag(),-8} {m}"); }
}
