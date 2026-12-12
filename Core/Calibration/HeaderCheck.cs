using System.Collections.Generic;
using System.Linq;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #15: compares the masters' headers with the light frames' headers before anything is
/// calibrated (AAVSO guide ch. 4: same gain, offset, binning, readout mode and temperature; darks of
/// the same exposure unless scaled; flats of the same filter).</summary>
public static class HeaderCheck
{
    public sealed record Result(List<string> Problems, List<string> Notes);

    /// <param name="lights">Header summaries of the lights (one per frame).</param>
    /// <param name="darks">Dark choice (fixed / library, scaled or not); null when darks are off.</param>
    /// <param name="flats">The flat choice (one master flat, or a flat library, #17), or null.</param>
    /// <param name="separateBias">A bias subtracted on its own (unscaled technique), or null.</param>
    public static Result Check(IReadOnlyList<FrameInfo> lights, DarkChooser? darks, FlatChooser? flats, MasterFrame? separateBias)
    {
        var problems = new List<string>();
        var notes = new List<string>();
        var groups = lights.GroupBy(l => l.GroupKey).ToList();
        if (groups.Count > 1)
            notes.Add("Lights have " + groups.Count + " different setups: " +
                      string.Join("; ", groups.Select(g => $"{Describe(g.First())} ({g.Count()} frame{(g.Count() == 1 ? "" : "s")})")));

        FrameInfo? flatInfo = flats is null || flats.UsesLibrary ? null : flats.Choose(lights[0]).Flat;
        FrameInfo? biasInfo = separateBias is null ? null : FrameInfo.FromMaster(separateBias);
        FrameInfo? scaleBias = darks?.Scaling == true && darks.Bias is not null ? FrameInfo.FromMaster(darks.Bias) : null;
        string Against(IGrouping<string, FrameInfo> g) => groups.Count > 1 ? $"lights ({Describe(g.First())})" : "lights";

        foreach (var g in groups)
        {
            var l = g.First();
            var against = Against(g);
            if (darks is not null)
            {
                var c = darks.Choose(l);
                if (!c.Ok) problems.Add(c.Problem!);
                else if (c.Dark is not null)
                {
                    if (!darks.UsesLibrary)
                    {
                        problems.AddRange(MatchRules.Camera(c.Dark, l, "Master dark", against));
                        if (!darks.Scaling) problems.AddRange(MatchRules.Exposure(c.Dark, l, "Master dark", against));
                    }
                    if (darks.Scaling && c.Scale is double k)
                        notes.Add($"Dark {c.Dark.Name} ({FrameInfo.Secs(c.Dark.Exposure)}) scaled to {FrameInfo.Secs(l.Exposure)} (×{k:0.#####})");
                    else if (darks.UsesLibrary)
                        notes.Add($"Dark for {FrameInfo.Secs(l.Exposure)} lights: {c.Dark.Name}");
                }
            }
            if (flats is not null && flats.UsesLibrary)
            {
                var fc = flats.Choose(l);
                if (!fc.Ok) problems.Add(fc.Problem!);
                else notes.Add($"Flat for {l.Filter} lights: {fc.Flat!.Name}" + (fc.DarkFlat is null ? "" : $" (dark-flat {fc.DarkFlat.Name} subtracted)"));
            }
            if (flatInfo is not null)
            {
                problems.AddRange(MatchRules.Camera(flatInfo, l, "Master flat", against));
                problems.AddRange(MatchRules.Filter(flatInfo, l, "Master flat", against));
            }
            if (biasInfo is not null) problems.AddRange(MatchRules.Camera(biasInfo, l, "Master bias", against));
            if (scaleBias is not null) problems.AddRange(MatchRules.Camera(scaleBias, l, "Master bias", against));
        }
        if (scaleBias is not null) problems.AddRange(FlatDarkPlan.BiasCheck(scaleBias));
        return new Result(problems.Distinct().ToList(), notes.Distinct().ToList());
    }

    public static string Describe(FrameInfo f)
    {
        var parts = new List<string> { FrameInfo.Secs(f.Exposure) };
        if (f.Filter is not null) parts.Add(f.Filter);
        if (f.Gain is not null) parts.Add($"gain {FrameInfo.Fmt(f.Gain)}");
        if (f.XBin is not null) parts.Add($"{FrameInfo.Fmt(f.XBin)}×{FrameInfo.Fmt(f.YBin)}");
        if (f.SetTemp is not null) parts.Add($"{FrameInfo.Fmt(f.SetTemp)} °C");
        return string.Join(", ", parts);
    }
}
