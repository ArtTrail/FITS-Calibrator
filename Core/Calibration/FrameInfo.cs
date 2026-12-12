using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FitsCalibrator.Core.Fits;

namespace FitsCalibrator.Core.Calibration;

/// <summary>The header values the AAVSO matching rules look at (guide ch. 4): exposure, gain, offset,
/// binning, set temperature, filter, readout mode and image size. A missing keyword is null.</summary>
public sealed record FrameInfo(
    string Path,
    double? Exposure,
    double? Gain,
    double? Offset,
    double? XBin,
    double? YBin,
    double? SetTemp,
    string? Filter,
    string? ReadoutMode,
    int Width,
    int Height,
    string? ImageType,
    bool DarkFlatSubtracted)
{
    public string Name => System.IO.Path.GetFileName(Path);
    /// <summary>DATE-OBS as written (used to prefer the newest of several matching library masters).</summary>
    public string? DateObs { get; init; }

    public static FrameInfo FromCards(string path, IReadOnlyList<string> cards, int width, int height)
    {
        double? D(string k)
        {
            var v = FitsCard.FindValue(cards, k);
            if (v is null) return null;
            if (v.IsString)
                return double.TryParse(v.AsString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
            return v.AsDouble();
        }
        string? S(string k)
        {
            var v = FitsCard.FindValue(cards, k);
            if (v is null) return null;
            var s = (v.IsString ? v.AsString() : v.Raw)?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        return new FrameInfo(path,
            D("EXPTIME") ?? D("EXPOSURE"),
            D("GAIN"), D("OFFSET"),
            D("XBINNING"), D("YBINNING"),
            D("SET-TEMP"),
            S("FILTER"),
            S("READOUTM"),
            width, height,
            S("IMAGETYP"),
            FitsCard.FindValue(cards, "DFLATSUB") is not null) { DateObs = S("DATE-OBS") };
    }

    /// <summary>Header-only read (the pixel data is not read).</summary>
    public static FrameInfo Read(string path)
    {
        var hdus = FitsFile.ReadHdus(path);
        var hdu = FitsFile.FindImageHdu(hdus, System.IO.Path.GetFileName(path));
        return FromCards(path, hdu.Cards, hdu.Width, hdu.Height);
    }

    public static FrameInfo FromMaster(MasterFrame m) => FromCards(m.Source, m.Cards, m.Width, m.Height);

    /// <summary>The values that must agree among lights calibrated by one set of masters.</summary>
    public string GroupKey =>
        string.Join("|", Fmt(Exposure), Fmt(Gain), Fmt(Offset), Fmt(XBin), Fmt(YBin), Fmt(SetTemp),
                    NormFilter(Filter), ReadoutMode ?? "", Width, Height);

    public static string Fmt(double? v) => v is null ? "?" : v.Value.ToString("0.#####", CultureInfo.InvariantCulture);
    public static string Secs(double? v) => v is null ? "?" : v.Value.ToString("0.###", CultureInfo.InvariantCulture) + " s";
    public static string NormFilter(string? f) => (f ?? "").Trim().ToUpperInvariant().Replace(" ", "");

    public bool IsBiasFrame =>
        (ImageType?.Contains("BIAS", StringComparison.OrdinalIgnoreCase) ?? false) ||
        (ImageType?.Contains("ZERO", StringComparison.OrdinalIgnoreCase) ?? false);
}

/// <summary>The AAVSO matching rules (CCD/CMOS guide ch. 4, pp. 55–61): gain, offset, binning and
/// readout mode exact; set temperature within 10%; exposure within 1%; filter ignoring case and
/// spaces; image size exact. Each check returns problem lines (empty = matches).</summary>
public static class MatchRules
{
    public const double ExposureTolerance = 0.01;   // NINA writes e.g. 1.49999 for 1.5 s
    public const double TempTolerance = 0.10;

    public static bool SameExposure(double a, double b) =>
        Math.Abs(a - b) <= ExposureTolerance * Math.Max(Math.Abs(a), Math.Abs(b));

    public static bool SameTemp(double master, double light) =>
        light == 0 ? master == 0 : Math.Abs(master - light) <= TempTolerance * Math.Abs(light) + 1e-9;

    /// <summary>Gain, offset, binning, set temperature, readout mode and size. <paramref name="what"/>
    /// names the master ("Master dark"), <paramref name="against"/> the frames ("lights").</summary>
    public static List<string> Camera(FrameInfo master, FrameInfo frame, string what, string against)
    {
        var p = new List<string>();
        void Exact(string label, double? m, double? f)
        {
            if (m is null || f is null) { p.Add($"{what} {label}: can't verify (no {label} keyword in the {(m is null ? what.ToLowerInvariant() : against)})"); return; }
            if (m.Value != f.Value) p.Add($"{what} {label} {FrameInfo.Fmt(m)} — {against} {FrameInfo.Fmt(f)}");
        }
        if (master.Width != frame.Width || master.Height != frame.Height)
            p.Add($"{what} size {master.Width}×{master.Height} — {against} {frame.Width}×{frame.Height}");
        Exact("GAIN", master.Gain, frame.Gain);
        Exact("OFFSET", master.Offset, frame.Offset);
        Exact("XBINNING", master.XBin, frame.XBin);
        Exact("YBINNING", master.YBin, frame.YBin);
        if (master.SetTemp is null || frame.SetTemp is null)
            p.Add($"{what} SET-TEMP: can't verify (no SET-TEMP keyword in the {(master.SetTemp is null ? what.ToLowerInvariant() : against)})");
        else if (!SameTemp(master.SetTemp.Value, frame.SetTemp.Value))
            p.Add($"{what} set temperature {FrameInfo.Fmt(master.SetTemp)} °C — {against} {FrameInfo.Fmt(frame.SetTemp)} °C (more than 10% apart)");
        // Readout mode only when the keyword is present on both (NINA writes none for many cameras).
        if (master.ReadoutMode is not null && frame.ReadoutMode is not null &&
            !string.Equals(master.ReadoutMode.Trim(), frame.ReadoutMode.Trim(), StringComparison.OrdinalIgnoreCase))
            p.Add($"{what} readout mode {master.ReadoutMode} — {against} {frame.ReadoutMode}");
        return p;
    }

    public static List<string> Exposure(FrameInfo master, FrameInfo frame, string what, string against)
    {
        if (master.Exposure is null || frame.Exposure is null)
            return new() { $"{what} exposure: can't verify (no EXPTIME keyword in the {(master.Exposure is null ? what.ToLowerInvariant() : against)})" };
        return SameExposure(master.Exposure.Value, frame.Exposure.Value)
            ? new()
            : new() { $"{what} exposure {FrameInfo.Secs(master.Exposure)} — {against} {FrameInfo.Secs(frame.Exposure)}" };
    }

    public static List<string> Filter(FrameInfo master, FrameInfo frame, string what, string against)
    {
        if (master.Filter is null || frame.Filter is null)
            return new() { $"{what} FILTER: can't verify (no FILTER keyword in the {(master.Filter is null ? what.ToLowerInvariant() : against)})" };
        return FrameInfo.NormFilter(master.Filter) == FrameInfo.NormFilter(frame.Filter)
            ? new()
            : new() { $"{what} filter {master.Filter} — {against} {frame.Filter}" };
    }

    /// <summary>Raw frames of one kind that disagree with each other (e.g. darks of mixed exposures).</summary>
    public static List<string> Consistency(IReadOnlyList<FrameInfo> frames, string what, bool checkExposure, bool checkFilter)
    {
        var p = new List<string>();
        if (frames.Count < 2) return p;
        var first = frames[0];
        foreach (var f in frames.Skip(1))
        {
            var d = Camera(first, f, $"{what} {first.Name}", f.Name).Where(s => !s.Contains("can't verify")).ToList();
            if (checkExposure && first.Exposure is double a && f.Exposure is double b && !SameExposure(a, b))
                d.Add($"{what} {first.Name} exposure {FrameInfo.Secs(a)} — {f.Name} {FrameInfo.Secs(b)}");
            if (checkFilter && FrameInfo.NormFilter(first.Filter) != FrameInfo.NormFilter(f.Filter))
                d.Add($"{what} {first.Name} filter {first.Filter} — {f.Name} {f.Filter}");
            if (d.Count > 0) { p.Add($"{what} frames don't all match: " + d[0] + (d.Count > 1 ? $" (+{d.Count - 1} more)" : "")); break; }
        }
        return p;
    }
}
