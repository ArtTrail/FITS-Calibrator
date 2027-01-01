// Issue #36 test: calibration frames under the input folder are not calibrated as lights. Uses the real
// data set that showed the bug: lights plus a "darks" subfolder whose files say IMAGETYP = 'LIGHT'.
// Everything runs on copies in scratch.
// Usage: FrameType <scratchDir> <data folder (lights + darks\)> <a raw flat with IMAGETYP FLAT>
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;

string root = args[0], data = args[1], rawFlat = args[2];
int fails = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; }
var log = new CaptureLog();

// 1. Words
string? W(string s, out bool l) => FrameTypeCheck.TypeWord(s, out l);
foreach (var (text, want) in new (string, string?)[] {
    ("LIGHT", null), ("Light Frame", null), ("Dark Frame", "dark"), ("DARK", "dark"), ("Flat Field", "flat"), ("FLAT", "flat"),
    ("Bias Frame", "bias"), ("BIAS", "bias"), ("ZERO", "bias"), ("DARKFLAT", "dark-flat"), ("FlatDark", "dark-flat"), ("Dark Flat", "dark-flat"),
    ("TWILIGHT FLAT", "flat"), ("Master Dark", "dark"), ("MASTERDARK", "dark"), ("dark_2026-12-20_exp_60.00", "dark"), ("darks60s", "dark"),
    ("FlatWizard", "flat"), ("dark-flats", "dark-flat"), ("Tobias", null), ("Flatiron", null), ("Darkened", null), ("M 15", null), ("V1298 Tau", null), ("", null) })
    Check(W(text, out _) == want, $"word: '{text}' -> {want ?? "none"} (got {W(text, out _) ?? "none"})");
Check(W("TWILIGHT FLAT", out var tl) == "flat" && !tl, "TWILIGHT is not the word light");

// 2. Paths, header saying LIGHT
FrameInfo F(string path, string? type) => new(path, 60, 0, 0, 1, 1, -10, "V", null, 10, 10, type, false);
string inp = Path.Combine(root, "Flat tests", "in");      // words in the input folder's own path don't count
bool Skips(string rel, string? type = "LIGHT") => FrameTypeCheck.Check(F(Path.Combine(inp, rel), type), inp) is not null;
Check(!Skips("a.fits") && !Skips("a.fits", null), "a plain light is kept, with or without IMAGETYP; the input folder's own name is ignored");
Check(Skips(Path.Combine("darks", "x_001.fits")) && Skips(Path.Combine("darks", "x_001.fits"), null), "a darks folder skips");
Check(Skips(Path.Combine("darks", "60s", "x_LIGHT_001.fits")), "a darks folder skips even when the file name says LIGHT (as the header does)");
Check(!Skips(Path.Combine("Dark Nebula", "2026-12-30", "LIGHT", "R", "x_001.fits")), "a LIGHT folder nearer the file settles it (NINA's folders)");
Check(!Skips("Dark Nebula_LIGHT_R_001.fits") && Skips("dark_001.fits"), "file name: light + dark is kept, dark alone skips");
string dn = Path.Combine("Dark Nebula", "2026-12-30", "LIGHT", "R", "Dark Nebula_R_60s_0001.fits");
Check(!Skips(dn) && Skips(dn, null), "a target's name in the file name: kept in a LIGHT folder when IMAGETYP says light too");
Check(Skips(Path.Combine("LIGHT", "darks", "dark_001.fits")), "a darks folder inside LIGHT still skips");
Check(Skips(Path.Combine("LIGHT", "x.fits"), "FLAT"), "IMAGETYP FLAT skips wherever it is");

// 3. The real data set, Process Existing Files' way in (raw darks folder as the dark)
var all = Directory.GetFiles(data, "*", SearchOption.AllDirectories).Where(CalibrationPipeline.IsFits).ToList();
var darks = all.Where(f => Path.GetFileName(Path.GetDirectoryName(f)!) == "darks").ToList();
var lights = all.Except(darks).OrderBy(f => f).Take(3).ToList();
Check(darks.Count > 1 && FrameInfo.Read(darks[0]).ImageType == "LIGHT", $"data: {darks.Count} darks that say IMAGETYP LIGHT");
string Fresh(string n) { var d = Path.Combine(root, n); if (Directory.Exists(d)) Directory.Delete(d, true); Directory.CreateDirectory(d); return d; }
string Copy(string src, string dir, string? name = null) { Directory.CreateDirectory(dir); var t = Path.Combine(dir, name ?? Path.GetFileName(src)); File.Copy(src, t); return t; }
var dir = Fresh("run");
foreach (var l in lights) Copy(l, dir);
foreach (var d in darks) Copy(d, Path.Combine(dir, "darks"));
Copy(rawFlat, dir, "x_0001.fits");
var o = new PipelineOptions { InputDir = dir, OutputDir = dir, CalEnabled = true, UseMasterFiles = false, DarkPath = Path.Combine(dir, "darks") };
Counters cal = default;
using (var p = new CalibrationPipeline(o, log) { ConfirmMismatches = _ => Task.FromResult(true) })
{
    p.CountersChanged += (c, _) => cal = c;
    Check(p.BuildMasters(), "run: dark master built from the raw darks");
    await p.ScanExistingAsync();
    var outs = Directory.GetFiles(Path.Combine(dir, "Calibrated"));
    Check(outs.Length == 3 && !outs.Any(f => Path.GetFileName(f).StartsWith("dark_") || f.Contains("x_0001")), $"run: only the 3 lights are calibrated ({outs.Length} files)");
    Check(cal == new Counters(3, 0, 3) && p.Skipped == darks.Count + 1, $"run: counters {cal}, {p.Skipped} skipped");
    Check(p.Summary() == $"3 calibrated · {darks.Count + 1} calibration frames skipped", "run: summary = " + p.Summary());
    Check(log.Warnings.Any(w => w.Contains(Path.GetFileName(darks[0])) && w.Contains("IMAGETYP says LIGHT")) && log.Warnings.Any(w => w.Contains("x_0001.fits") && w.Contains("IMAGETYP says FLAT")),
          "run: the log names the skipped files and says why");
}

// 4. Check Masters: the same frames are left out
log.Clear();
using (var p = new CalibrationPipeline(o, log))
{
    p.BuildMasters(); p.CheckOnly();
    Check(p.Skipped == darks.Count + 1 && log.All.Any(w => w.StartsWith("Check Masters:") && w.Contains("3 light")), "check masters: 3 lights checked, the rest left out");
}
var only = Fresh("onlydarks"); foreach (var d in darks) Copy(d, Path.Combine(only, "darks"));
using (var p = new CalibrationPipeline(o with { InputDir = only, OutputDir = only }, log))
{
    p.BuildMasters();
    Check(p.CheckOnly() == -1, "check masters: a folder of darks only has no lights to check");
    await p.ScanExistingAsync();
    Check(!Directory.Exists(Path.Combine(only, "Calibrated")), "run: a folder of darks only writes nothing");
}

// 5. Monitor: a dark and a light arrive while watching. Plate solving only must leave a dark's header alone too.
CalibrationPipeline.StabilityInterval = TimeSpan.FromMilliseconds(200);
var w5 = Fresh("watch");
using (var p = new CalibrationPipeline(o with { InputDir = w5, OutputDir = w5 }, log) { ConfirmMismatches = _ => Task.FromResult(true) })
{
    p.CountersChanged += (c, _) => cal = c;
    p.BuildMasters(); p.StartWatching(); await p.ScanExistingAsync();
    Copy(darks[0], Path.Combine(w5, "darks")); Copy(lights[0], w5);
    for (int i = 0; i < 100 && (cal.Done < 1 || p.Skipped < 1); i++) await Task.Delay(200);
    await Task.Delay(500);
    Check(cal == new Counters(1, 0, 1) && p.Skipped == 1 && Directory.GetFiles(Path.Combine(w5, "Calibrated")).Length == 1, $"watch: the light is calibrated, the dark is skipped ({cal}, {p.Skipped} skipped)");
}
Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
return fails == 0 ? 0 : 1;

class CaptureLog : IActivityLog
{
    public List<string> All { get; } = new();
    public List<string> Warnings { get; } = new();
    public void Clear() { lock (All) { All.Clear(); Warnings.Clear(); } }
    public void Log(LogLevel level, string m)
    {
        lock (All) { All.Add(m); if (level == LogLevel.Warning) Warnings.Add(m); }
        Console.WriteLine($"   {level.Tag(),-8} {m}");
    }
}
