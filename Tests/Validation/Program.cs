// Validation harness: reproduces the Python 2.2.3 reference scenarios with the C# engine and diffs
// pixels (bit-for-bit, then max abs/rel) and header cards. Usage: Validation <dataDir> <outDir>
// <dataDir> is the permanent "Validation Data" folder: inputs/ (lights, master dark + flat, raw R
// flats) and ref/ (2.2.3's outputs, made by make_ref.py in this folder). Nothing outside it is read.
using System.Diagnostics;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;

string dataDir = args[0], outDir = args[1];
string inDir = Path.Combine(dataDir, "inputs"), refDir = Path.Combine(dataDir, "ref");
var lights = Directory.GetFiles(Path.Combine(inDir, "lights"), "*.fits").OrderBy(f => f, StringComparer.Ordinal).Take(3).ToList();
string darkP = Directory.GetFiles(inDir, "master_dark_*.fits").Single();
string flatP = Directory.GetFiles(inDir, "master_flat_*.fits").Single();
string rawFlats = Path.Combine(inDir, "rawflats_R");
var expected = File.ReadAllLines(Path.Combine(refDir, "expected.txt")).Select(l => l.Split(' ', 2)).ToDictionary(a => a[0], a => a[1]);
if (lights.Count != 3) { Console.WriteLine($"FAIL: expected 3 lights in {inDir}\\lights, found {lights.Count}"); return 1; }
int fails = 0;

var dark = MasterFrame.Load(darkP);
var flat = MasterFrame.Load(flatP);
flat.FlatNormed(out var fm);
var fmHex = Convert.ToHexString(BitConverter.GetBytes((float)fm).Reverse().ToArray()).ToLowerInvariant();
bool fmOk = fmHex == expected["FLATMEAN_HEX"]; if (!fmOk) fails++;
Console.WriteLine($"FLATMEAN {fm} {fmHex}  (python {expected["FLATMEAN_HEX"]}) {(fmOk ? "MATCH" : "DIFF")}");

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
bool m2Ok = m2.ToString("R", System.Globalization.CultureInfo.InvariantCulture) == expected["RAWFLATMEAN"]; if (!m2Ok) fails++;
Console.WriteLine($"Combine σ5 {sw2.ElapsedMilliseconds} ms  RAWFLATMEAN {m2:R} (python {expected["RAWFLATMEAN"]}) {(m2Ok ? "MATCH" : "DIFF")} masked={raw5.Mask is not null}");
Run("B", lights.Take(1), null, dark, raw5);

sw2.Restart();
var raw3 = CalibrationEngine.Combine(files, 3.0, Console.WriteLine, null, CancellationToken.None);
var mName = CalibrationEngine.MasterFileName("flat", raw3.Cards);
var md = Path.Combine(outDir, "M"); Directory.CreateDirectory(md);
CalibrationEngine.SaveMaster(raw3, Path.Combine(md, mName));
Console.Write($"Combine σ3 {sw2.ElapsedMilliseconds} ms  {mName}  ");
var refM = Path.Combine(refDir, "M", mName);
if (File.Exists(refM)) Compare(refM, Path.Combine(md, mName)); else { Console.WriteLine("NAME MISMATCH vs " + string.Join(",", Directory.GetFiles(Path.Combine(refDir, "M")).Select(Path.GetFileName))); fails++; }
Console.WriteLine(fails == 0 ? "ALL IDENTICAL" : $"{fails} not identical");
return fails == 0 ? 0 : 1;
