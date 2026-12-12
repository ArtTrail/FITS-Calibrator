using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FitsCalibrator.Core.Fits;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #9: what is subtracted from the flats. AAVSO (guide p. 60, InfoBox 4-C p. 61): a
/// master flat is made from flats that have had a matching dark subtracted — a dark-flat (unscaled
/// technique) or a master bias plus a master dark scaled down to the flat exposure (scaled technique).
/// Subtracting a bias alone is not offered.</summary>
public sealed class FlatDarkPlan
{
    public MasterFrame? DarkFlat { get; init; }
    public MasterFrame? Bias { get; init; }
    public MasterFrame? Dark { get; init; }

    public bool IsDarkFlat => DarkFlat is not null;
    public bool IsScaled => Bias is not null && Dark is not null;

    private readonly Dictionary<string, double[]> _cache = new();

    /// <summary>Checks the plan against each flat. Any line returned stops the build (#9 decision:
    /// a dark-flat that does not match its flats is an error, not a question).</summary>
    public List<string> Validate(IReadOnlyList<FrameInfo> flats)
    {
        var p = new List<string>();
        if (IsDarkFlat)
        {
            var df = FrameInfo.FromMaster(DarkFlat!);
            foreach (var f in flats.DistinctBy(f => f.GroupKey))
            {
                p.AddRange(MatchRules.Exposure(df, f, "Dark-flat", $"flat {f.Name}"));
                p.AddRange(MatchRules.Camera(df, f, "Dark-flat", $"flat {f.Name}"));
            }
        }
        else if (IsScaled)
        {
            var b = FrameInfo.FromMaster(Bias!);
            var d = FrameInfo.FromMaster(Dark!);
            p.AddRange(BiasCheck(b));
            if (d.Exposure is null) p.Add($"Master dark {d.Name}: no EXPTIME keyword, so it cannot be scaled");
            foreach (var f in flats.DistinctBy(f => f.GroupKey))
            {
                p.AddRange(MatchRules.Camera(b, f, "Master bias", $"flat {f.Name}"));
                p.AddRange(MatchRules.Camera(d, f, "Master dark", $"flat {f.Name}"));
                if (f.Exposure is null) p.Add($"Flat {f.Name}: no EXPTIME keyword, so the dark cannot be scaled to it");
                else if (d.Exposure is double de && de < f.Exposure.Value && !MatchRules.SameExposure(de, f.Exposure.Value))
                    p.Add($"Master dark exposure {FrameInfo.Secs(de)} is shorter than flat {f.Name} ({FrameInfo.Secs(f.Exposure)}): darks are only scaled down");
            }
        }
        // "can't verify" is a stop too: a dark-flat that cannot be checked cannot be trusted.
        return p;
    }

    /// <summary>The frame to subtract from a flat of this exposure (cached per exposure).</summary>
    public double[] SubtractionFor(FrameInfo flat)
    {
        if (IsDarkFlat) return DarkFlat!.Data;
        var key = FrameInfo.Fmt(flat.Exposure);
        lock (_cache)
        {
            if (!_cache.TryGetValue(key, out var s))
            {
                s = ScaledFor(flat.Exposure!.Value).Build();
                _cache[key] = s;
            }
            return s;
        }
    }

    public ScaledDark ScaledFor(double exposure) => new()
    {
        Bias = Bias!,
        Dark = Dark!,
        BiasExposure = FrameInfo.FromMaster(Bias!).Exposure ?? 0,
        DarkExposure = FrameInfo.FromMaster(Dark!).Exposure!.Value,
        TargetExposure = exposure,
    };

    /// <summary>Header cards recording what was subtracted (written into the master flat).</summary>
    public List<string> HeaderCards(IReadOnlyList<FrameInfo> flats)
    {
        var c = new List<string>();
        if (IsDarkFlat)
        {
            var df = FrameInfo.FromMaster(DarkFlat!);
            c.AddRange(FitsCard.String("DFLATSUB", "dark-flat " + ShortName(DarkFlat!.Source), "Subtracted from each flat before combining"));
            if (df.Exposure is double e) c.Add(FitsCard.Real("DFLATEXP", e, "[s] Dark-flat exposure"));
        }
        else if (IsScaled)
        {
            c.AddRange(FitsCard.String("DFLATSUB", "bias + scaled dark", "Subtracted from each flat before combining"));
            c.AddRange(FitsCard.String("DFLATBIA", ShortName(Bias!.Source), "Master bias"));
            c.AddRange(FitsCard.String("DFLATDRK", ShortName(Dark!.Source), "Master dark, scaled to the flat exposure"));
            var exps = flats.Where(f => f.Exposure is not null).Select(f => f.Exposure!.Value).Distinct().ToList();
            if (exps.Count == 1) c.Add(FitsCard.Real("DFLATSCL", ScaledFor(exps[0]).Scale, "Dark scale (t_flat - t_bias) / (t_dark - t_bias)"));
        }
        return c;
    }

    public string Describe() =>
        IsDarkFlat ? $"dark-flat {ShortName(DarkFlat!.Source)}"
        : IsScaled ? $"master bias {ShortName(Bias!.Source)} + master dark {ShortName(Dark!.Source)} scaled to each flat's exposure"
        : "nothing";

    /// <summary>A finished master flat with this plan's frame subtracted (an existing master flat that
    /// was combined without dark-flats; subtracting from the master equals subtracting from each raw
    /// flat, since the median shifts with it).</summary>
    public MasterFrame ApplyToMaster(MasterFrame flat)
    {
        var info = FrameInfo.FromMaster(flat);
        var s = SubtractionFor(info);
        var d = new double[flat.Data.Length];
        for (int i = 0; i < d.Length; i++) d[i] = flat.Data[i] - s[i];
        var cards = new List<string>(flat.Cards);
        return new MasterFrame
        {
            Source = flat.Source,
            Width = flat.Width,
            Height = flat.Height,
            Data = d,
            IsFloat32 = false,
            Mask = flat.Mask,
            Cards = cards,
            NativeOrder = true,
        };
    }

    /// <summary>AAVSO: a bias is a zero-second or shortest-possible exposure (p. 57). A master dark
    /// (e.g. 1 s) is not accepted in its place.</summary>
    public static List<string> BiasCheck(FrameInfo b)
    {
        if (b.IsBiasFrame) return new();
        if (b.ImageType is null && b.Exposure is double e && e <= 0.01) return new();
        return new() { $"{b.Name} is not a bias frame (IMAGETYP {(b.ImageType ?? "missing")}, exposure {FrameInfo.Secs(b.Exposure)}). Scaled darks need a real master bias: zero-second or shortest-possible exposures (AAVSO guide p. 57)." };
    }

    public static string ShortName(string source)
    {
        var n = Path.GetFileName(source.TrimEnd('/', '\\'));
        return string.IsNullOrEmpty(n) ? source : n;
    }
}

/// <summary>Issue #15: which dark each light gets. Either one chosen master dark, or a library folder
/// of master darks from which the matching one is picked for each light. With scaling on (AAVSO's
/// scaled-dark technique) the dark is scaled DOWN to the light's exposure using a real master bias:
/// the nearest library dark at or above the light's exposure, or the chosen dark if it is at least as
/// long. One method per run: with scaling on, every light uses a scaled dark.</summary>
public sealed class DarkChooser
{
    private readonly MasterFrame? _fixed;
    private readonly List<FrameInfo> _library;
    private readonly MasterFrame? _bias;
    private readonly bool _scale;
    private readonly LinkedList<MasterFrame> _cache = new();
    private readonly object _gate = new();

    public bool UsesLibrary { get; }
    public bool Scaling => _scale;
    public MasterFrame? Bias => _bias;
    public IReadOnlyList<FrameInfo> Library => _library;

    public DarkChooser(MasterFrame? fixedDark, IReadOnlyList<FrameInfo>? library, MasterFrame? bias, bool scale)
    {
        _fixed = fixedDark;
        _library = library?.ToList() ?? new();
        UsesLibrary = library is not null;
        _bias = bias;
        _scale = scale;
    }

    /// <summary>Header-only index of a dark library folder (master darks directly inside it).</summary>
    public static List<FrameInfo> IndexLibrary(string folder, Action<string> warn)
    {
        var list = new List<FrameInfo>();
        foreach (var f in Directory.EnumerateFiles(folder)
                     .Where(f => Pipeline.CalibrationPipeline.IsFits(f))
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try { list.Add(FrameInfo.Read(f)); }
            catch (Exception ex) { warn($"  Skipping {Path.GetFileName(f)} in the dark library: {ex.Message}"); }
        }
        return list;
    }

    public sealed record Choice(FrameInfo? Dark, double? Scale, string? Problem)
    {
        public bool Ok => Problem is null;
    }

    internal static bool CameraMatch(FrameInfo d, FrameInfo l)
    {
        static bool Eq(double? a, double? b) => a is null && b is null || a is not null && b is not null && a.Value == b.Value;
        return d.Width == l.Width && d.Height == l.Height &&
               Eq(d.Gain, l.Gain) && Eq(d.Offset, l.Offset) && Eq(d.XBin, l.XBin) && Eq(d.YBin, l.YBin) &&
               (d.SetTemp is null && l.SetTemp is null || d.SetTemp is not null && l.SetTemp is not null && MatchRules.SameTemp(d.SetTemp.Value, l.SetTemp.Value)) &&
               (d.ReadoutMode is null || l.ReadoutMode is null || string.Equals(d.ReadoutMode, l.ReadoutMode, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Picks the dark for a light (header values only — nothing is loaded).</summary>
    public Choice Choose(FrameInfo light)
    {
        double? biasExp = _bias is null ? null : FrameInfo.FromMaster(_bias).Exposure ?? 0;
        if (!UsesLibrary)
        {
            if (_fixed is null) return new(null, null, null);
            var d = FrameInfo.FromMaster(_fixed);
            if (!_scale) return new(d, null, null);
            if (d.Exposure is null || light.Exposure is null)
                return new(d, null, "Dark scaling: no EXPTIME keyword in the " + (d.Exposure is null ? "master dark" : $"light {light.Name}"));
            if (d.Exposure.Value < light.Exposure.Value && !MatchRules.SameExposure(d.Exposure.Value, light.Exposure.Value))
                return new(d, null, $"Master dark exposure {FrameInfo.Secs(d.Exposure)} is shorter than the lights ({FrameInfo.Secs(light.Exposure)}): darks are only scaled down");
            return new(d, (light.Exposure.Value - biasExp!.Value) / (d.Exposure.Value - biasExp.Value), null);
        }

        if (light.Exposure is null)
            return new(null, null, $"Light {light.Name} has no EXPTIME keyword, so no dark can be picked from the library");
        var candidates = _library.Where(d => d.Exposure is not null && CameraMatch(d, light)).ToList();
        if (!_scale)
        {
            var exact = candidates.FirstOrDefault(d => MatchRules.SameExposure(d.Exposure!.Value, light.Exposure.Value));
            return exact is not null
                ? new(exact, null, null)
                : new(null, null, $"No master dark in the library matches lights of {FrameInfo.Secs(light.Exposure)} (gain {FrameInfo.Fmt(light.Gain)}, offset {FrameInfo.Fmt(light.Offset)}, {FrameInfo.Fmt(light.XBin)}×{FrameInfo.Fmt(light.YBin)}, {FrameInfo.Fmt(light.SetTemp)} °C)");
        }
        var down = candidates
            .Where(d => d.Exposure!.Value >= light.Exposure.Value || MatchRules.SameExposure(d.Exposure.Value, light.Exposure.Value))
            .OrderBy(d => d.Exposure!.Value)
            .FirstOrDefault();
        if (down is null)
            return new(null, null, $"No master dark in the library at or above {FrameInfo.Secs(light.Exposure)} (gain {FrameInfo.Fmt(light.Gain)}, offset {FrameInfo.Fmt(light.Offset)}, {FrameInfo.Fmt(light.SetTemp)} °C) to scale down from");
        return new(down, (light.Exposure.Value - biasExp!.Value) / (down.Exposure!.Value - biasExp.Value), null);
    }

    /// <summary>The loaded master for a library choice (keeps the last two in memory).</summary>
    public MasterFrame Load(FrameInfo dark)
    {
        if (!UsesLibrary) return _fixed!;
        lock (_gate)
        {
            var hit = _cache.FirstOrDefault(m => m.Source == dark.Path);
            if (hit is not null) { _cache.Remove(hit); _cache.AddFirst(hit); return hit; }
            var m = MasterFrame.Load(dark.Path);
            _cache.AddFirst(m);
            while (_cache.Count > 2) _cache.RemoveLast();
            return m;
        }
    }
}
