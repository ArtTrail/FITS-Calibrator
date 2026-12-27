// Issues #30/#31 test: .fz input through the whole pipeline, compressed output, master building from
// .fz frames, the plate-solve guard and the folder watcher. Masters are read-only; everything written
// goes into scratch.
// Usage: Compression <scratchDir>   — scratchDir holds raw.fits (an ASI183 SI light, 43 s) and the
// astropy-made fixtures from make_fixtures.py (run it first: python make_fixtures.py <scratchDir>
// [--nina <a NINA .fits.fz light>]).
// Env: FC_SI_FLAT = an SI master flat (default: the 11/30 one in Calibration Frames\Current);
//      FC_PYTHON = a python with astropy: the RICE_1 output is then also decoded by astropy (CFITSIO).
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;

string root = args[0];
var log = new ConsoleLog();
string cur = @"C:\Users\Art\Documents\Astro Processing\Calibration Frames\Current";
string bias = Path.Combine(cur, "Master Bias 1x1 Gain 0", "master_bias_2026-12-09_Dark_-10.0_0.00_0_1x1.fits");
string dark = Path.Combine(cur, "Master Dark_Scaled 1x1 Gain 0 Mean", "master_dark_2026-11-21_Dark_-10.0_360.00_0_1x1.fits");
string flat = Environment.GetEnvironmentVariable("FC_SI_FLAT") ?? Path.Combine(cur, "Master Flats with DarkFlats cal", "master_flat_2026-11-30_SI_-10.0_3.75_0_1x1.fits");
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

    // 3b. The same file decoded by astropy (CFITSIO's code), not by FITS Calibrator's own reader: a
    //     mistake shared by our writer and reader (dither sequence, zero point) shows only here.
    var py = Environment.GetEnvironmentVariable("FC_PYTHON");
    if (string.IsNullOrEmpty(py)) Console.WriteLine("SKIP  RICE_1 output decoded by astropy (set FC_PYTHON)");
    else
    {
        var dec = Path.Combine(dC, "astropy_decoded.fits");
        var psi = new System.Diagnostics.ProcessStartInfo(py) { UseShellExecute = false };
        foreach (var a in new[] { Path.Combine(AppContext.BaseDirectory, "make_fixtures.py"), "decode", outFz, dec }) psi.ArgumentList.Add(a);
        using (var pr = System.Diagnostics.Process.Start(psi)!) pr.WaitForExit();
        var ap = File.Exists(dec) ? FitsFile.ReadImageDouble(dec, out _) : [];
        bool same = ap.Length == px.Length && ap.AsSpan().SequenceEqual(px);
        Check(same, "RICE_1 output: astropy (CFITSIO) decodes exactly the pixels FITS Calibrator reads back");
    }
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
log.Clear();
var (_, psF) = await Run(new PipelineOptions { InputDir = dF, OutputDir = dF, CalEnabled = false, PlateSolveEnabled = true,
                                               Solvers = new SolverSetup(SolverNames.Astap, SolverNames.None, @"C:\Program Files\astap\astap.exe", "", 0.5, false) });
Check(psF == new Counters(0, 1, 1) && File.ReadAllBytes(fzIn).AsSpan().SequenceEqual(before), $"Calibration off + plate solve on a .fz: counted failed, file untouched ({psF})");
// ASTAP also fails on a .fz, so the counts alone can't tell a refusal from a failed solve.
Check(log.Has("Not plate-solved: light.fits.fz is compressed") && !log.Has("Platesolve FAILED"), "… refused before any solver was started");

// 7b. The Start check finds those .fz frames before the run (recursive; plain .fits and the
//     folder's own Calibrated output are not counted)
var dH = Fresh("cmp_precheck");
Directory.CreateDirectory(Path.Combine(dH, "SI"));
Directory.CreateDirectory(Path.Combine(dH, "Calibrated"));
File.Copy(rice, Path.Combine(dH, "SI", "a.fits.fz"));
File.Copy(raw, Path.Combine(dH, "b.fits"));
File.Copy(rice, Path.Combine(dH, "Calibrated", "old_CAL.fits.fz"));
var found = CalibrationPipeline.FirstCompressedInput(dH, dH);
Check(Path.GetFileName(found) == "a.fits.fz", $"Start check: finds the .fz in a subfolder, skips plain .fits and Calibrated output ({found})");
File.Delete(Path.Combine(dH, "SI", "a.fits.fz"));
Check(CalibrationPipeline.FirstCompressedInput(dH, dH) is null, "Start check: only the folder's own Calibrated output is .fz → nothing");
Check(Path.GetFileName(CalibrationPipeline.FirstCompressedInput(dH, Path.Combine(root, "elsewhere"))) == "old_CAL.fits.fz", "Start check: output elsewhere → the input's Calibrated folder is just another subfolder");
Check(CalibrationPipeline.FirstCompressedInput(Path.Combine(root, "missing"), dH) is null, "Start check: missing input folder → nothing (Batch waits for it)");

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
if (!File.Exists(hc)) Console.WriteLine("SKIP  HCOMPRESS_1 refusal (run make_fixtures.py)");
else
{
    string msg = "";
    try { FitsFile.ReadImageDouble(hc, out _); } catch (Exception ex) { msg = ex.Message; }
    Check(msg.Contains("HCOMPRESS_1") && msg.Contains("does not read"), "HCOMPRESS_1 → clear 'not supported' message");
}

// 10. ±Infinity pixels (a master flat with a 0 pixel) don't stop compression: stored as blank
{
    var img = refPx.Select(v => (float)v).ToArray();
    img[5] = float.PositiveInfinity; img[5496 * 1000 + 17] = float.NegativeInfinity; img[9] = float.NaN;
    var dI = Fresh("cmp_inf");
    var f = Path.Combine(dI, "inf.fits.fz");
    string err = "";
    FzWriter.Result? r = null;
    try { r = FzWriter.Write(f, refHdu.Cards, img, refHdu.Width, refHdu.Height, new FzOptions { Type = FzType.Rice1, QuantizeLevel = 16, Dither = FzDither.SubtractiveDither2 }); }
    catch (Exception ex) { err = ex.Message; }
    Check(r is { InfinitePixels: 2 }, $"RICE_1 with 2 infinite pixels: written, 2 counted {err}");
    if (r is not null)
    {
        var back = FitsFile.ReadImageDouble(f, out _);
        double maxD = 0;
        for (int i = 0; i < img.Length; i++) if (float.IsFinite(img[i])) maxD = Math.Max(maxD, Math.Abs(back[i] - img[i]));
        Check(double.IsNaN(back[5]) && double.IsNaN(back[5496 * 1000 + 17]) && double.IsNaN(back[9]) && maxD < 10,
              $"… infinite and NaN pixels read back blank, the rest of those rows still quantized normally (max |Δ| {maxD:0.000})");
    }
    var fl = Path.Combine(dI, "inf_lossless.fits.fz");
    FzWriter.Write(fl, refHdu.Cards, img, refHdu.Width, refHdu.Height, new FzOptions { Type = FzType.Gzip2, QuantizeLevel = 0 });
    var bl = FitsFile.ReadImageDouble(fl, out _);
    Check(double.IsPositiveInfinity(bl[5]) && double.IsNegativeInfinity(bl[5496 * 1000 + 17]), "lossless GZIP_2 keeps ±Infinity as it is");
}

// 11. A compressed cube is refused, as an uncompressed one is (not read as its first plane)
{
    string msg = "";
    try { FitsFile.ReadImageDouble(Path.Combine(root, "cube_RICE_1.fits.fz"), out _); } catch (Exception ex) { msg = ex.Message; }
    Check(msg.Contains("no 2-D image data"), $"3-plane .fz cube refused: {msg}");
}

// 12. x.fits and x.fits.fz in one folder: the second is refused, not written over the first
{
    var dK = Fresh("cmp_twins");
    File.Copy(raw, Path.Combine(dK, "light.fits"));
    File.Copy(gz2, Path.Combine(dK, "light.fits.fz"));
    log.Clear();
    var (cK, _) = await Run(Opt(dK));
    Check(cK == new Counters(1, 1, 2) && log.Has("Not calibrated: light.fits.fz would be written as light_CAL.fits, which light.fits was already calibrated to"),
          $"light.fits + light.fits.fz: the second refused by name ({cK})");
}

// 12b. Two Batch rows writing to one output folder, a frame of the same name in each: the second refused
{
    var dP = Fresh("cmp_plan");
    string inA = Directory.CreateDirectory(Path.Combine(dP, "A")).FullName, inB = Directory.CreateDirectory(Path.Combine(dP, "B")).FullName;
    string outP = Path.Combine(dP, "out");
    File.Copy(raw, Path.Combine(inA, "light.fits"));
    File.Copy(raw, Path.Combine(inB, "light.fits"));
    log.Clear();
    using var hub = new CalibrationPipeline(Opt(inA) with { OutputDir = outP }, log);
    hub.BuildMasters();
    using var a = hub.ForFolder(inA, outP, log);
    using var b = hub.ForFolder(inB, Path.Combine(dP, ".", "out").Replace('\\', '/') + "/", log);   // the same folder, spelled differently
    await a.ScanExistingAsync();
    await b.ScanExistingAsync();
    Check(log.Has("Not calibrated: light.fits would be written as light_CAL.fits, which light.fits was already calibrated to"),
          "Batch: two rows, one output folder (spelled two ways), same frame name → the second row's frame refused");
}

// 12d. With plate solving on, the refused frame is not solved in place: its raw file stays as it was
{
    var dS = Fresh("cmp_clashsolve");
    string inA = Directory.CreateDirectory(Path.Combine(dS, "A")).FullName, inB = Directory.CreateDirectory(Path.Combine(dS, "B")).FullName;
    string outS = Path.Combine(dS, "out");
    File.Copy(raw, Path.Combine(inA, "light.fits"));
    File.Copy(raw, Path.Combine(inB, "light.fits"));
    var hashBefore = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(inB, "light.fits"))));
    log.Clear();
    var o = Opt(inA) with { OutputDir = outS, PlateSolveEnabled = true,
        Solvers = new SolverSetup(SolverNames.Astap, SolverNames.None, @"C:\Program Files\astap\astap.exe", "", 0.5, false) };
    using var hub = new CalibrationPipeline(o, log);
    hub.BuildMasters();
    using var a = hub.ForFolder(inA, outS, log);
    using var b = hub.ForFolder(inB, outS, log);
    await a.ScanExistingAsync();
    await b.ScanExistingAsync();
    var hashAfter = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(inB, "light.fits"))));
    Check(hashBefore == hashAfter && log.Has("Not plate-solved: light.fits was not calibrated"),
          $"name clash with solving on: raw frame not solved, file unchanged (unchanged={hashBefore == hashAfter})");
}

// 12c. A write that fails doesn't keep the name: the next frame of that name gets the real write error, not "already calibrated"
{
    var dW = Fresh("cmp_writefail");
    File.Copy(raw, Path.Combine(dW, "light.fits"));
    File.Copy(gz2, Path.Combine(dW, "light.fits.fz"));
    Directory.CreateDirectory(Path.Combine(dW, "Calibrated", "light_CAL.fits"));     // a folder where the file should go
    log.Clear();
    var (cW, _) = await Run(Opt(dW));
    Check(cW.Failed == 2 && !log.Has("already calibrated to") && log.Has("Cannot write calibrated file"),
          $"failed write: the name is freed, the second frame reports its own write error ({cW})");
}

// 13. Decoding checked against astropy (CFITSIO): a dithered float file astropy wrote, and a real NINA file
{
    var a = FitsFile.ReadImageDouble(Path.Combine(root, "float_RICE_1_d2.fits.fz"), out _);
    var b = FitsFile.ReadImageDouble(Path.Combine(root, "float_RICE_1_d2_decoded.fits"), out _);
    Check(a.AsSpan().SequenceEqual(b), "astropy-written RICE_1 SUBTRACTIVE_DITHER_2 float file: decoded exactly as astropy decodes it");
    var nina = Path.Combine(root, "nina.fits.fz");
    if (!File.Exists(nina)) Console.WriteLine("SKIP  real NINA .fz (make_fixtures.py --nina <file>)");
    else
    {
        var n1 = FitsFile.ReadImageDouble(nina, out var nh);
        var n2 = FitsFile.ReadImageDouble(Path.Combine(root, "nina_decoded.fits"), out _);
        Check(n1.AsSpan().SequenceEqual(n2), $"real NINA {nh.Tiles?.CmpType} light: decoded exactly as astropy decodes it");
    }
}

Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
return fails;

class ConsoleLog : IActivityLog
{
    private readonly List<string> _lines = new();
    public void Log(LogLevel level, string m) { lock (this) { _lines.Add(m); Console.WriteLine($"   {level.Tag(),-8} {m}"); } }
    public void Clear() { lock (this) _lines.Clear(); }
    public bool Has(string part) { lock (this) return _lines.Any(l => l.Contains(part)); }
}
