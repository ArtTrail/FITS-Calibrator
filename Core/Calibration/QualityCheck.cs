using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FitsCalibrator.Core.Fits;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #23: the QC tab's read-only look at one master (bias, dark, dark-flat or flat, from
/// FITS Calibrator or other software): header summary, the #21 quality report, a histogram and a
/// stretched preview, and an optional comparison with a second master. Never writes the file.</summary>
public static class QualityCheck
{
    public sealed record HeaderRow(string Label, string Value);

    /// <summary>A grey-scale image as 8-bit values, row by row (top row first).</summary>
    public sealed record GreyImage(int Width, int Height, byte[] Pixels);

    public sealed record Histogram(double[] Counts, double Low, double High);

    public sealed record Result(
        MasterFrame Frame, FrameInfo Info, MasterAnalysis.Kind Kind, bool KindFromHeader,
        List<HeaderRow> Header, MasterAnalysis.Report Report,
        List<string> Verdicts, Histogram Histo, GreyImage Preview);

    public sealed record Comparison(List<string> Lines, GreyImage? Difference);

    public const int PreviewMax = 640;
    public const int HistogramBins = 200;

    /// <summary>The frame type from IMAGETYP, then the file name; null when neither says.</summary>
    public static MasterAnalysis.Kind? DetectKind(FrameInfo f)
    {
        string t = (f.ImageType ?? "").ToUpperInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
        string n = Path.GetFileName(f.Path).ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
        if (t.Contains("DARKFLAT") || t.Contains("FLATDARK") || n.Contains("darkflat") || n.Contains("flatdark")) return MasterAnalysis.Kind.DarkFlat;
        if (f.IsBiasFrame) return MasterAnalysis.Kind.Bias;
        if (t.Contains("FLAT")) return MasterAnalysis.Kind.Flat;
        if (t.Contains("DARK")) return MasterAnalysis.Kind.Dark;
        if (n.Contains("bias") || n.Contains("zero")) return MasterAnalysis.Kind.Bias;
        if (n.Contains("flat")) return MasterAnalysis.Kind.Flat;
        if (n.Contains("dark")) return MasterAnalysis.Kind.Dark;
        return null;
    }

    public static string KindName(MasterAnalysis.Kind k) => k switch
    {
        MasterAnalysis.Kind.Bias => "Bias",
        MasterAnalysis.Kind.Dark => "Dark",
        MasterAnalysis.Kind.DarkFlat => "Dark-flat",
        _ => "Flat",
    };

    public static string FrameType(MasterAnalysis.Kind k) => k switch
    {
        MasterAnalysis.Kind.Bias => "bias",
        MasterAnalysis.Kind.Dark => "dark",
        MasterAnalysis.Kind.DarkFlat => "darkflat",
        _ => "flat",
    };

    /// <summary>Reads the file (read-only) and analyses it. <paramref name="kind"/> null = detect.</summary>
    public static Result Run(string path, MasterAnalysis.Kind? kind = null) => Run(MasterFrame.Load(path), kind);

    public static Result Run(MasterFrame m, MasterAnalysis.Kind? kind = null)
    {
        var info = FrameInfo.FromMaster(m);
        var detected = DetectKind(info);
        var k = kind ?? detected ?? MasterAnalysis.Kind.Dark;

        string? S(string key)
        {
            var v = FitsCard.FindValue(m.Cards, key);
            if (v is null) return null;
            var s = (v.IsString ? v.AsString() : v.Raw)?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        var combine = S("COMBINE");
        bool usedMean = combine is not null && combine.Contains("mean", StringComparison.OrdinalIgnoreCase);
        int frames = 0;
        var nc = FitsCard.FindValue(m.Cards, "NCOMBINE");
        if (nc is not null && !nc.IsString && nc.AsDouble() is double ncv) frames = (int)Math.Round(ncv);

        var header = new List<HeaderRow>
        {
            new("File", Path.GetFileName(m.Source)),
            new("Folder", Path.GetDirectoryName(m.Source) ?? ""),
            new("Type", KindName(k) + (kind is not null && detected != kind ? " (chosen)" : detected is null ? " (not in the header: assumed)" : " (from the header)")),
            new("IMAGETYP", info.ImageType ?? "—"),
            new("Size", $"{m.Width} × {m.Height}" + (m.IsFloat32 ? " · 32-bit float" : " · integer")),
            new("Exposure", info.Exposure is null ? "—" : FrameInfo.Secs(info.Exposure)),
            new("Filter", info.Filter ?? "—"),
            new("Gain / offset", $"{FrameInfo.Fmt(info.Gain)} / {FrameInfo.Fmt(info.Offset)}".Replace("?", "—")),
            new("Binning", info.XBin is null ? "—" : $"{FrameInfo.Fmt(info.XBin)} × {FrameInfo.Fmt(info.YBin)}"),
            new("Set temperature", info.SetTemp is null ? "—" : $"{FrameInfo.Fmt(info.SetTemp)} °C"),
            new("Date", info.DateObs ?? "—"),
            new("Combined", combine is null && frames == 0 ? "— (no COMBINE or NCOMBINE record)"
                : $"{combine ?? "?"}{(frames > 0 ? $" of {frames} frame{(frames == 1 ? "" : "s")}" : "")}"
                  + (frames == 1 ? " (an existing master that was re-processed, e.g. a flat corrected with a dark-flat)" : "")),
        };
        var sub = new List<string>();
        foreach (var key in new[] { "DFLATSUB", "DFLATEXP", "BIASFILE", "DARKFILE", "DARKSCAL", "FLATFILE" })
            if (S(key) is string v) sub.Add($"{key} = {v}");
        header.Add(new("Subtracted / used", sub.Count == 0 ? "— (no record)" : string.Join(" · ", sub)));

        var report = MasterAnalysis.Analyse(m, k, frames, usedMean);
        if (MasterAnalysis.CompareWithSiblings(m.Source, report, FrameType(k)) is string sib) report.Warnings.Add(sib);

        var verdicts = new List<string>();
        foreach (var w in report.Warnings) verdicts.Add("⚠  " + w);
        if (k == MasterAnalysis.Kind.Flat && !info.DarkFlatSubtracted)
            verdicts.Add("⚠  No dark-flat record (DFLATSUB). Tick Dark flats on the Data tab when you use it, or correct it on the Master Frames tab. If other software already dark-calibrated it, ignore this.");
        if (k == MasterAnalysis.Kind.Bias)
            foreach (var b in FlatDarkPlan.BiasCheck(info)) verdicts.Add("⚠  " + b + " (only matters for dark scaling)");
        if (kind is not null && detected is not null && detected != kind)
            verdicts.Add($"⚠  The header says this is a {KindName(detected.Value).ToLowerInvariant()}, but it is being checked as a {KindName(kind.Value).ToLowerInvariant()}.");
        if (verdicts.All(v => !v.StartsWith('⚠')))
            verdicts.Insert(0, "✓  No problems found. This master looks fit to use.");

        return new Result(m, info, k, kind is null && detected is not null, header, report, verdicts,
                          MakeHistogram(m.Data, report), MakePreview(m.Data, m.Width, m.Height, null));
    }

    /// <summary>Histogram over the 0.1–99.9% range (so hot pixels don't squash it).</summary>
    public static Histogram MakeHistogram(double[] data, MasterAnalysis.Report r)
    {
        var sample = Sample(data);
        Array.Sort(sample);
        double lo = MasterAnalysis.Quantile(sample, 0.001), hi = MasterAnalysis.Quantile(sample, 0.999);
        if (!(hi > lo)) { lo -= 1; hi += 1; }
        var counts = new double[HistogramBins];
        double scale = HistogramBins / (hi - lo);
        foreach (var v in sample)
        {
            if (v < lo || v > hi) continue;
            int b = (int)((v - lo) * scale);
            counts[Math.Min(b, HistogramBins - 1)]++;
        }
        return new Histogram(counts, lo, hi);
    }

    /// <summary>A shrunk (block-averaged) copy, stretched from the 0.5% to the 99.5% level — or, for
    /// a difference image, symmetrically about zero.</summary>
    public static GreyImage MakePreview(double[] data, int w, int h, bool? symmetric)
    {
        int f = Math.Max(1, (int)Math.Ceiling(Math.Max(w, h) / (double)PreviewMax));
        int pw = w / f, ph = h / f;
        var small = new double[pw * ph];
        for (int y = 0; y < ph; y++)
            for (int x = 0; x < pw; x++)
            {
                double s = 0; int n = 0;
                for (int dy = 0; dy < f; dy++)
                {
                    long row = (long)(y * f + dy) * w;
                    for (int dx = 0; dx < f; dx++)
                    {
                        var v = data[row + x * f + dx];
                        if (!double.IsNaN(v)) { s += v; n++; }
                    }
                }
                small[y * pw + x] = n == 0 ? double.NaN : s / n;
            }
        var sorted = small.Where(v => !double.IsNaN(v)).ToArray();
        Array.Sort(sorted);
        double lo, hi;
        if (symmetric == true)
        {
            double a = Math.Max(Math.Abs(MasterAnalysis.Quantile(sorted, 0.005)), Math.Abs(MasterAnalysis.Quantile(sorted, 0.995)));
            if (!(a > 0)) a = 1;
            lo = -a; hi = a;
        }
        else
        {
            lo = MasterAnalysis.Quantile(sorted, 0.005);
            hi = MasterAnalysis.Quantile(sorted, 0.995);
            if (!(hi > lo)) { lo -= 1; hi += 1; }
        }
        var px = new byte[pw * ph];
        for (int i = 0; i < px.Length; i++)
        {
            var v = small[i];
            px[i] = double.IsNaN(v) ? (byte)0 : (byte)Math.Clamp((v - lo) / (hi - lo) * 255.0, 0, 255);
        }
        return new GreyImage(pw, ph, px);
    }

    /// <summary>Compares two masters: <paramref name="a"/> minus <paramref name="b"/>. Two flats are
    /// compared normalised (each divided by its own mean), as a % difference.</summary>
    public static Comparison Compare(MasterFrame a, MasterFrame b, MasterAnalysis.Kind kindA, MasterAnalysis.Kind? kindB)
    {
        var lines = new List<string>();
        string an = Path.GetFileName(a.Source), bn = Path.GetFileName(b.Source);
        if (a.Width != b.Width || a.Height != b.Height)
        {
            lines.Add($"✗  Different sizes: {an} is {a.Width}×{a.Height}, {bn} is {b.Width}×{b.Height}. They can't be compared pixel by pixel.");
            return new Comparison(lines, null);
        }
        bool flats = kindA == MasterAnalysis.Kind.Flat && (kindB ?? MasterAnalysis.Kind.Flat) == MasterAnalysis.Kind.Flat;
        double ma = 1, mb = 1;
        if (flats)
        {
            ma = Sample(a.Data).Average();
            mb = Sample(b.Data).Average();
            if (!(ma > 0 && mb > 0)) flats = false;
        }
        var d = new double[a.Data.Length];
        for (int i = 0; i < d.Length; i++)
            d[i] = flats ? (a.Data[i] / ma - b.Data[i] / mb) * 100.0 : a.Data[i] - b.Data[i];

        var s = Sample(d);
        Array.Sort(s);
        double median = MasterAnalysis.Quantile(s, 0.5);
        double mean = s.Length == 0 ? double.NaN : s.Average();
        double sigma = MasterAnalysis.ClippedSigma(s, median);
        string unit = flats ? "%" : " ADU";
        string F(double v) => v.ToString(Math.Abs(v) >= 1000 ? "0" : "0.###", CultureInfo.InvariantCulture);
        string who = an == bn ? $"This master − the second master (both named {an})" : $"This master ({an}) − the second master ({bn})";
        lines.Add(flats ? who + ", each divided by its own mean, in % of the mean:" : who + ", in ADU:");
        lines.Add($"  median {F(median)}{unit} · mean {F(mean)}{unit} · clipped σ {F(sigma)}{unit} · 0.1% {F(MasterAnalysis.Quantile(s, 0.001))}{unit} · 99.9% {F(MasterAnalysis.Quantile(s, 0.999))}{unit}");

        // Regions of the difference: shows a gradient or a shifted dust shadow.
        var rep = MasterAnalysis.Analyse(new MasterFrame { Source = "", Width = a.Width, Height = a.Height, Data = d }, MasterAnalysis.Kind.Dark, 0, true);
        if (rep.Regions.Count > 0)
            lines.Add("  Regions: " + string.Join(" · ", rep.Regions.Select(r => $"{r.Name} {F(r.Level)}{unit}")));
        if (flats)
        {
            double spread = rep.Regions.Count > 0 ? rep.Regions.Max(r => r.Level) - rep.Regions.Min(r => r.Level) : 0;
            lines.Add(spread < 1 && sigma < 1
                ? "✓  The two flats agree to within 1% everywhere measured."
                : "⚠  The flats differ (the difference image shows where). Dust that moved shows as rings; a gradient shows uneven panel light or a rotated camera.");
        }
        else
        {
            lines.Add(Math.Abs(median) < 1
                ? "·  The levels are the same to within 1 ADU (median)."
                : $"·  This master is {(median > 0 ? "higher" : "lower")} by about {F(Math.Abs(median))} ADU (median).");
        }
        return new Comparison(lines, MakePreview(d, a.Width, a.Height, true));
    }

    private static double[] Sample(double[] data)
    {
        int step = Math.Max(1, data.Length / 1_000_000);
        var s = new List<double>(data.Length / step + 1);
        for (int i = 0; i < data.Length; i += step) if (!double.IsNaN(data[i])) s.Add(data[i]);
        return s.ToArray();
    }
}
