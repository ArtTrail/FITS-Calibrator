// Validation harness: reproduces the Python 2.2.3 reference scenarios with the C# engine and diffs
// pixels (bit-for-bit, then max abs/rel) and header cards. Usage: Validation <refDir> <outDir>
using System.Diagnostics;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;

string refDir = args[0], outDir = args[1];
var lights = Directory.GetFiles(Environment.GetEnvironmentVariable("FC_LIGHTS_DIR") ?? @"W:\NINA Acquisitions\M 15\2026-12-08\LIGHT\V", "*.fits").OrderBy(f => f, StringComparer.Ordinal).Take(3).ToList();
string darkP = @"C:\Users\Art\Documents\Astro Processing\Calibration Frames\Master Darks 1x1 Gain 0\master_dark_2026-11-17_Dark_-10.0_180.00_0_1x1.fits";
// The 11/30 flats (uncorrected) are now zipped by the user: FC_OLD_FLATS names an unzipped copy.
string flatP = Path.Combine(Environment.GetEnvironmentVariable("FC_OLD_FLATS") ?? @"C:\Users\Art\Documents\Astro Processing\Calibration Frames\Master Flats_1x1\11_30_2026", "master_flat_2026-11-30_V_-10.0_1.50_0_1x1.fits");
string rawFlats = @"W:\NINA Acquisitions\FlatWizard\2026-11-21\FLAT\R";
int fails = 0;

var dark = MasterFrame.Load(darkP);
var flat = MasterFrame.Load(flatP);
flat.FlatNormed(out var fm);
var fmHex = Convert.ToHexString(BitConverter.GetBytes((float)fm).Reverse().ToArray()).ToLowerInvariant();
Console.WriteLine($"FLATMEAN {fm} {fmHex}  (python 4705edd8) {(fmHex == "4705edd8" ? "MATCH" : "DIFF")}");

void Run(string name, IEnumerable<string> ls, MasterFrame? b, MasterFrame? d, MasterFrame? f)
{
    var od = Path.Combine(outDir, name); Directory.CreateDirectory(od);
    foreach (var lp in ls)
    {
        var sw = Stopwatch.StartNew();
        var (px, cards, w, h) = CalibrationEngine.CalibrateLight(lp, b, d, f);
        var outP = Path.Combine(od, Path.GetFileNameWithoutExtension(lp) + "_CAL.fits");
        FitsFile.WriteFloat32(outP, cards, px);
        Console.Write($"{name} {Path.GetFileName(outP)} {sw.ElapsedMilliseconds} ms  ");
        Compare(Path.Combine(refDir, name, "Calibrated", Path.GetFileName(outP)), outP);
    }
}

void Compare(string refP, string myP)
{
    var a = File.ReadAllBytes(refP); var b = File.ReadAllBytes(myP);
    var ha = FitsFile.ReadHdus(refP)[0]; var hb = FitsFile.ReadHdus(myP)[0];
    bool hdrSame = ha.Cards.SequenceEqual(hb.Cards);
    var da = FitsFile.ReadImageDouble(refP, out _); var db = FitsFile.ReadImageDouble(myP, out _);
    long diff = 0; double maxAbs = 0, maxRel = 0;
    for (int i = 0; i < da.Length; i++)
    {
        if (da[i].Equals(db[i])) continue;
        diff++;
        double ad = Math.Abs(da[i] - db[i]); maxAbs = Math.Max(maxAbs, ad);
        if (da[i] != 0) maxRel = Math.Max(maxRel, ad / Math.Abs(da[i]));
    }
    bool bytesSame = a.AsSpan().SequenceEqual(b);
    Console.WriteLine($"file-identical={bytesSame} header-identical={hdrSame} pixels-differing={diff}/{da.Length} maxAbs={maxAbs:G4} maxRel={maxRel:G4}");
    if (!bytesSame) fails++;
    if (!hdrSame)
    {
        int n = Math.Max(ha.Cards.Count, hb.Cards.Count);
        for (int i = 0; i < n; i++)
        {
            var ca = i < ha.Cards.Count ? ha.Cards[i] : "<none>"; var cb = i < hb.Cards.Count ? hb.Cards[i] : "<none>";
            if (ca != cb) Console.WriteLine($"   [{i}] py: |{ca}|\n   [{i}] cs: |{cb}|");
        }
    }
}

Run("A", lights, null, dark, flat);
Run("C", lights, dark, dark, flat);

var sw2 = Stopwatch.StartNew();
var files = Directory.GetFiles(rawFlats).Where(f => f.EndsWith(".fits", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.Ordinal).ToList();
var raw5 = CalibrationEngine.Combine(files, 5.0, Console.WriteLine, null, CancellationToken.None);
raw5.FlatNormed(out var m2);
Console.WriteLine($"Combine σ5 {sw2.ElapsedMilliseconds} ms  RAWFLATMEAN {m2:R} (python 32810.632238776154) masked={raw5.Mask is not null}");
Run("B", lights.Take(1), null, dark, raw5);

sw2.Restart();
var raw3 = CalibrationEngine.Combine(files, 3.0, Console.WriteLine, null, CancellationToken.None);
var mName = CalibrationEngine.MasterFileName("flat", raw3.Cards);
var md = Path.Combine(outDir, "M"); Directory.CreateDirectory(md);
CalibrationEngine.SaveMaster(raw3, Path.Combine(md, mName));
Console.Write($"Combine σ3 {sw2.ElapsedMilliseconds} ms  {mName}  ");
var refM = Path.Combine(refDir, "M", mName);
if (File.Exists(refM)) Compare(refM, Path.Combine(md, mName)); else { Console.WriteLine("NAME MISMATCH vs " + string.Join(",", Directory.GetFiles(Path.Combine(refDir, "M")).Select(Path.GetFileName))); fails++; }
Console.WriteLine(fails == 0 ? "ALL IDENTICAL" : $"{fails} not byte-identical");
