using System;
using System.Collections.Generic;
using System.Linq;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #15 "Test dark scaling": scales one of the user's master darks to another's exposure
/// and measures the error against the real one, region by region, with sigma-clipped means (master
/// darks can be stored in coarse ADU steps, which hides a few-ADU dark signal from a median).</summary>
public static class DarkScalingTest
{
    public sealed record Row(string Region, double ScaledError, double UnscaledError, double DarkSignal);

    public sealed record Report(
        FrameInfo Bias, FrameInfo From, FrameInfo To, double Scale, bool ScalesUp,
        List<Row> Rows, List<string> Problems);

    public const int Box = 200;
    public const int Inset = 50;

    public static Report Run(string biasPath, string fromDarkPath, string toDarkPath)
    {
        var bias = MasterFrame.Load(biasPath);
        var from = MasterFrame.Load(fromDarkPath);
        var to = MasterFrame.Load(toDarkPath);
        var bi = FrameInfo.FromMaster(bias);
        var fi = FrameInfo.FromMaster(from);
        var ti = FrameInfo.FromMaster(to);

        var problems = new List<string>();
        problems.AddRange(FlatDarkPlan.BiasCheck(bi));
        problems.AddRange(MatchRules.Camera(bi, ti, "Master bias", "dark " + ti.Name));
        problems.AddRange(MatchRules.Camera(fi, ti, "Dark " + fi.Name, "dark " + ti.Name));
        if (fi.Exposure is null || ti.Exposure is null)
            throw new CalibrationException("Both darks need an EXPTIME keyword.");
        if (bias.Width != to.Width || from.Width != to.Width || bias.Height != to.Height || from.Height != to.Height)
            throw new CalibrationException("The bias and the two darks must be the same size.");

        var sd = new ScaledDark
        {
            Bias = bias, Dark = from,
            BiasExposure = bi.Exposure ?? 0,
            DarkExposure = fi.Exposure.Value,
            TargetExposure = ti.Exposure.Value,
        };
        var scaled = sd.Build();
        int w = to.Width, h = to.Height;

        var regions = new List<(string Name, int X, int Y)>
        {
            ("Centre", (w - Box) / 2, (h - Box) / 2),
            ("Top-left corner", Inset, Inset),
            ("Top-right corner", w - Box - Inset, Inset),
            ("Bottom-left corner", Inset, h - Box - Inset),
            ("Bottom-right corner", w - Box - Inset, h - Box - Inset),
            ("Left edge", Inset, (h - Box) / 2),
            ("Right edge", w - Box - Inset, (h - Box) / 2),
        };
        var rows = new List<Row>();
        foreach (var (name, x0, y0) in regions)
        {
            if (x0 < 0 || y0 < 0) continue;
            var dScaled = new List<double>(Box * Box);
            var dUnscaled = new List<double>(Box * Box);
            var dSignal = new List<double>(Box * Box);
            for (int y = y0; y < y0 + Box; y++)
                for (int x = x0; x < x0 + Box; x++)
                {
                    int i = y * w + x;
                    dScaled.Add(scaled[i] - to.Data[i]);
                    dUnscaled.Add(from.Data[i] - to.Data[i]);
                    dSignal.Add(to.Data[i] - bias.Data[i]);
                }
            rows.Add(new Row(name, ClippedMean(dScaled), ClippedMean(dUnscaled), ClippedMean(dSignal)));
        }
        bool up = fi.Exposure.Value < ti.Exposure.Value;
        return new Report(bi, fi, ti, sd.Scale, up, rows, problems);
    }

    /// <summary>Mean after iterative 3σ clipping (up to 5 passes).</summary>
    public static double ClippedMean(List<double> v)
    {
        var a = v.Where(x => !double.IsNaN(x)).ToArray();
        for (int pass = 0; pass < 5 && a.Length > 2; pass++)
        {
            double m = a.Average();
            double sd = Math.Sqrt(a.Sum(x => (x - m) * (x - m)) / a.Length);
            var keep = a.Where(x => Math.Abs(x - m) <= 3 * sd).ToArray();
            if (keep.Length == a.Length) break;
            a = keep;
        }
        return a.Length == 0 ? double.NaN : a.Average();
    }
}
