using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #21: a quality summary of a finished master (bias, dark, dark-flat or flat) and
/// warnings about odd results. Read-only; shared with a future QC tab (#23).
/// Statistics come from a regular sample of up to ~1 million pixels, so they are quick on big frames;
/// NaN, saturated and region figures use every pixel they cover.</summary>
public static class MasterAnalysis
{
    public enum Kind { Bias, Dark, DarkFlat, Flat }

    public sealed record Region(string Name, double Level);

    public sealed record Report(
        Kind Kind, int Width, int Height, int Frames,
        double Mean, double Median, double Sigma, double Min, double Max,
        long NaNs, long Hot, long Cold, long Saturated,
        double LevelStep,
        IReadOnlyList<Region> Regions,
        double? CornerToCentre, double? NormMin, double? NormMax,
        List<string> Warnings)
    {
        /// <summary>The summary as log lines (no warnings).</summary>
        public List<string> Lines()
        {
            string F(double v) => double.IsNaN(v) ? "—" : v.ToString(Math.Abs(v) >= 1000 ? "0" : "0.##", CultureInfo.InvariantCulture);
            var l = new List<string>
            {
                $"Quality: {Width}×{Height}{(Frames > 0 ? $", {Frames} frame{(Frames == 1 ? "" : "s")}" : "")} · median {F(Median)} · mean {F(Mean)} · clipped σ {F(Sigma)} · min {F(Min)} · max {F(Max)} ADU",
                Kind == Kind.Flat
                    // Against one median, a flat's "cold" pixels are just its vignetting: not shown.
                    ? $"  NaN pixels: {NaNs:N0} · saturated (≥ {SaturationAdu:0} ADU): {Saturated:N0}"
                    : $"  Hot pixels (> median + 5σ): {Hot:N0} ({Pct(Hot)}) · cold (< median − 5σ): {Cold:N0} ({Pct(Cold)}) · NaN: {NaNs:N0}",
            };
            if (Regions.Count > 0)
                l.Add("  Regions: " + string.Join(" · ", Regions.Select(r => $"{r.Name} {F(r.Level)}")));
            if (Kind == Kind.Flat && CornerToCentre is double cc)
                l.Add($"  Flat: corners {cc * 100:0}% of the centre · normalised range {NormMin:0.000}–{NormMax:0.000}");
            return l;
        }

        private string Pct(long n) => (100.0 * n / Math.Max(1L, (long)Width * Height)).ToString("0.###", CultureInfo.InvariantCulture) + "%";
    }

    public static Kind KindFor(string frameType) => frameType switch
    {
        "bias" => Kind.Bias,
        "dark" => Kind.Dark,
        "darkflat" => Kind.DarkFlat,
        _ => Kind.Flat,
    };

    private const int SampleTarget = 1_000_000;
    private const double SaturationAdu = 65000;

    public static Report Analyse(MasterFrame m, Kind kind, int frames, bool usedMean)
    {
        int w = m.Width, h = m.Height;
        var d = m.Data;
        long n = d.LongLength;
        int step = (int)Math.Max(1, n / SampleTarget);

        long nan = 0, sat = 0;
        for (long i = 0; i < n; i++)
        {
            var v = d[i];
            if (double.IsNaN(v)) nan++;
            else if (kind == Kind.Flat && v >= SaturationAdu) sat++;
        }

        var sample = new List<double>((int)(n / step) + 1);
        for (long i = 0; i < n; i += step) if (!double.IsNaN(d[i])) sample.Add(d[i]);
        var sorted = sample.ToArray();
        Array.Sort(sorted);
        double median = sorted.Length == 0 ? double.NaN : Quantile(sorted, 0.5);
        double min = sorted.Length == 0 ? double.NaN : sorted[0];
        double max = sorted.Length == 0 ? double.NaN : sorted[^1];
        double mean = sample.Count == 0 ? double.NaN : sample.Average();
        double sigma = ClippedSigma(sorted, median);

        long hot = 0, cold = 0;
        if (sigma > 0)
        {
            double hi = median + 5 * sigma, lo = median - 5 * sigma;
            for (long i = 0; i < n; i++)
            {
                var v = d[i];
                if (v > hi) hot++;
                else if (v < lo) cold++;
            }
        }

        double levelStep = LevelStep(sorted, median, sigma);

        int box = Math.Min(DarkScalingTest.Box, Math.Min(w, h) / 4);
        int inset = Math.Min(DarkScalingTest.Inset, Math.Min(w, h) / 20);
        var regions = new List<Region>();
        if (box >= 8)
        {
            var spots = new (string Name, int X, int Y)[]
            {
                ("centre", (w - box) / 2, (h - box) / 2),
                ("top-left", inset, inset),
                ("top-right", w - box - inset, inset),
                ("bottom-left", inset, h - box - inset),
                ("bottom-right", w - box - inset, h - box - inset),
                ("left edge", inset, (h - box) / 2),
                ("right edge", w - box - inset, (h - box) / 2),
            };
            foreach (var (name, x0, y0) in spots)
            {
                if (x0 < 0 || y0 < 0) continue;
                var vals = new List<double>(box * box);
                for (int y = y0; y < y0 + box; y++)
                    for (int x = x0; x < x0 + box; x++) vals.Add(d[(long)y * w + x]);
                regions.Add(new Region(name, DarkScalingTest.ClippedMean(vals)));
            }
        }

        double? cornerToCentre = null, normMin = null, normMax = null;
        if (kind == Kind.Flat && regions.Count >= 5 && mean > 0)
        {
            var centre = regions[0].Level;
            var corners = regions.Skip(1).Take(4).Select(r => r.Level).Average();
            if (centre > 0) cornerToCentre = corners / centre;
            normMin = Quantile(sorted, 0.001) / mean;
            normMax = Quantile(sorted, 0.999) / mean;
        }

        var warn = new List<string>();
        if (nan > 0)
            warn.Add($"{nan:N0} pixel(s) are NaN (every frame was rejected there). Calibrated lights get NaN at those pixels.");
        if (!usedMean && kind != Kind.Flat && levelStep > 0 && (levelStep >= 2 || levelStep >= sigma / 2))
            warn.Add($"This median master's values snap to {levelStep:0.##}-ADU steps (the camera data is quantised), so a median of it is off by up to half a step ({levelStep / 2:0.#} ADU). Building it with Combine: Mean gives a smoother, unbiased master.");
        if (kind == Kind.Flat)
        {
            if (median < 5000)
                warn.Add($"The flat's median level is only {median:0} ADU. A flat that low is noisy: a longer flat exposure (or a brighter panel) gives a cleaner master.");
            if (sat > 0)
                warn.Add($"{sat:N0} flat pixel(s) are at or above {SaturationAdu:0} ADU (saturated or near it). Saturated flats don't correct the lights properly: shorten the flat exposure.");
            if (cornerToCentre is double cc && cc < 0.5)
                warn.Add($"The flat's corners are only {cc * 100:0}% of the centre (strong vignetting). The flat still corrects it, but the corners of the lights will be noisier. If this is new, check that the flat panel evenly fills the aperture.");
        }
        // No hot-pixel warning: a long dark legitimately has many pixels above 5σ of the read noise.
        // One frame = an existing master re-processed (Master Frames: fixing a master flat), not a stack.
        if (frames > 1 && frames < 5)
            warn.Add($"Only {frames} frame{(frames == 1 ? "" : "s")} were combined. More frames lower the master's noise and reject outliers better.");

        return new Report(kind, w, h, frames, mean, median, sigma, min, max, nan, hot, cold, sat, levelStep,
                          regions, cornerToCentre, normMin, normMax, warn);
    }

    /// <summary>Warns when a bias or dark-flat level is far from the other masters of the same kind
    /// and camera setup in its folder (a sign of a wrong offset, light leak or wrong frames).</summary>
    public static string? CompareWithSiblings(string savedPath, Report r, string frameType)
    {
        if (r.Kind is not (Kind.Bias or Kind.DarkFlat) || double.IsNaN(r.Median) || r.Sigma <= 0) return null;
        try
        {
            var me = FrameInfo.Read(savedPath);
            var dir = Path.GetDirectoryName(savedPath)!;
            var prefix = "master_" + frameType + "_";
            var others = new List<(string Name, double Median)>();
            foreach (var f in Directory.EnumerateFiles(dir, prefix + "*"))
            {
                if (string.Equals(Path.GetFullPath(f), Path.GetFullPath(savedPath), StringComparison.OrdinalIgnoreCase)) continue;
                if (!Pipeline.CalibrationPipeline.IsFits(f)) continue;
                var fi = FrameInfo.Read(f);
                if (fi.Gain != me.Gain || fi.Offset != me.Offset || fi.XBin != me.XBin || fi.Width != me.Width || fi.Height != me.Height) continue;
                if (r.Kind == Kind.DarkFlat && !(fi.Exposure is double a && me.Exposure is double b && MatchRules.SameExposure(a, b))) continue;
                var m = MasterFrame.Load(f);
                var s = new List<double>();
                int step = Math.Max(1, m.Data.Length / 200_000);
                for (int i = 0; i < m.Data.Length; i += step) if (!double.IsNaN(m.Data[i])) s.Add(m.Data[i]);
                var arr = s.ToArray(); Array.Sort(arr);
                if (arr.Length > 0) others.Add((Path.GetFileName(f), Quantile(arr, 0.5)));
                if (others.Count >= 5) break;
            }
            if (others.Count == 0) return null;
            var typical = others.Select(o => o.Median).OrderBy(x => x).ElementAt(others.Count / 2);
            double diff = r.Median - typical;
            if (Math.Abs(diff) > Math.Max(5 * r.Sigma, 0.02 * Math.Abs(typical)))
                return $"This master's level ({r.Median:0.#} ADU) differs by {diff:+0.#;-0.#} ADU from the other {frameType} master{(others.Count == 1 ? "" : "s")} of the same setup in this folder (typically {typical:0.#} ADU). Check the offset and that the right frames were used.";
        }
        catch { }
        return null;
    }

    /// <summary>The spacing of the values near the median when they sit on a regular grid (camera data
    /// in whole-ADU or coarser steps, kept by a median combine); 0 when they don't.</summary>
    private static double LevelStep(double[] sorted, double median, double sigma)
    {
        if (sorted.Length < 100 || sigma <= 0) return 0;
        double lo = median - 3 * sigma, hi = median + 3 * sigma;
        var levels = new List<double>();
        foreach (var v in sorted)
        {
            if (v < lo) continue;
            if (v > hi) break;
            if (levels.Count == 0 || v - levels[^1] > 1e-6) { levels.Add(v); if (levels.Count > 4000) return 0; }
        }
        if (levels.Count < 3) return levels.Count == 2 ? levels[1] - levels[0] : 0;
        var diffs = new double[levels.Count - 1];
        for (int i = 1; i < levels.Count; i++) diffs[i - 1] = levels[i] - levels[i - 1];
        double smallest = diffs.Min();
        // A grid: every gap is a whole multiple of the smallest one, and that step is at least 0.5 ADU.
        if (smallest < 0.5) return 0;
        bool grid = diffs.All(d => Math.Abs(d / smallest - Math.Round(d / smallest)) < 1e-3);
        return grid ? smallest : 0;
    }

    internal static double Quantile(double[] sorted, double q)
    {
        if (sorted.Length == 0) return double.NaN;
        double pos = q * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    /// <summary>Robust σ: 1.4826 × the median absolute deviation, then one 3σ-clipped standard deviation.</summary>
    internal static double ClippedSigma(double[] sorted, double median)
    {
        if (sorted.Length < 3) return 0;
        var dev = sorted.Select(v => Math.Abs(v - median)).ToArray();
        Array.Sort(dev);
        double mad = 1.4826 * Quantile(dev, 0.5);
        if (mad <= 0)
        {
            // Mostly-identical values (heavily quantised): fall back to the plain standard deviation.
            double mu = sorted.Average();
            return Math.Sqrt(sorted.Sum(v => (v - mu) * (v - mu)) / sorted.Length);
        }
        var keep = sorted.Where(v => Math.Abs(v - median) <= 3 * mad).ToArray();
        double m = keep.Average();
        return Math.Sqrt(keep.Sum(v => (v - m) * (v - m)) / keep.Length);
    }

    /// <summary>Writes the summary and warnings to a log. Never throws.</summary>
    public static void LogSummary(MasterFrame master, string frameType, int frames, bool usedMean, string? savedPath, IActivityLog log)
    {
        try
        {
            var r = Analyse(master, KindFor(frameType), frames, usedMean);
            foreach (var line in r.Lines()) log.Info(line);
            if (savedPath is not null && CompareWithSiblings(savedPath, r, frameType) is string s) r.Warnings.Add(s);
            foreach (var wl in r.Warnings) log.Warn("Quality: " + wl);
            if (r.Warnings.Count == 0) log.Success("Quality: no problems found.");
        }
        catch (Exception ex) { log.Warn($"Quality summary not available: {ex.Message}"); }
    }
}
