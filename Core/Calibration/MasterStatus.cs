using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FitsCalibrator.Core.Fits;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #19: the one-line status shown under each master on the Data tab, so a moved,
/// missing or wrong master is seen before a run. Reads headers only. Lines start with ✓, ⚠ or ✗
/// (the StatusBrush converter colours them).</summary>
public static class MasterStatus
{
    public enum Kind { Dark, Flat, DarkFlat, Bias }

    /// <param name="path">What the box holds.</param>
    /// <param name="useMasterFiles">Master files (true) or raw frame folders (false).</param>
    /// <param name="library">The box holds a library folder of masters (dark or flat library, or
    /// a dark-flats folder with the flat library).</param>
    /// <param name="scalingBias">Bias used for dark scaling: flag a "bias" that is not one.</param>
    /// <param name="darkFlatsTicked">Flats: Dark flats is ticked, so a DFLATSUB flat is a conflict.</param>
    public static string Describe(string path, Kind kind, bool useMasterFiles, bool library,
                                  bool scalingBias = false, bool darkFlatsTicked = false)
    {
        path = path.Trim();
        if (path.Length == 0) return "";
        string noun = kind switch { Kind.Dark => "dark", Kind.Flat => "flat", Kind.DarkFlat => "dark-flat", _ => "bias" };
        try
        {
            if (library || !useMasterFiles)
            {
                // A dark-flat box with the flat library may hold a single file.
                if (library && kind == Kind.DarkFlat && File.Exists(path)) return Master(path, kind, scalingBias, darkFlatsTicked);
                if (!Directory.Exists(path)) return File.Exists(path) ? "✗  This is a file — a folder is expected here" : "✗  Folder not found";
                var files = Pipeline.CalibrationPipeline.ListFolderFits(path);
                if (files.Count == 0) return "⚠  No FITS files in this folder";
                if (!useMasterFiles && !library) return $"✓  {files.Count} raw {noun} frame{(files.Count == 1 ? "" : "s")}";
                var infos = new List<FrameInfo>();
                foreach (var f in files) { try { infos.Add(FrameInfo.Read(f)); } catch { } }
                if (infos.Count == 0) return "✗  No readable FITS images in this folder";
                string extra = kind switch
                {
                    Kind.Flat => " (" + string.Join(", ", infos.Select(i => i.Filter ?? "?").Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase)) + ")",
                    _ => ExposureRange(infos),
                };
                return $"✓  {infos.Count} master {noun}{(infos.Count == 1 ? "" : "s")}{extra}";
            }
            if (Directory.Exists(path)) return "✗  This is a folder — a master FITS file is expected here";
            if (!File.Exists(path)) return "✗  File not found";
            return Master(path, kind, scalingBias, darkFlatsTicked);
        }
        catch (Exception ex) { return "✗  " + ex.Message; }
    }

    private static string ExposureRange(List<FrameInfo> infos)
    {
        var e = infos.Where(i => i.Exposure is not null).Select(i => i.Exposure!.Value).OrderBy(x => x).ToList();
        if (e.Count == 0) return "";
        string S(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        return e[0] == e[^1] ? $" ({S(e[0])} s)" : $" ({S(e[0])}–{S(e[^1])} s)";
    }

    private static string Master(string path, Kind kind, bool scalingBias, bool darkFlatsTicked)
    {
        FitsHdu hdu;
        try
        {
            var hdus = FitsFile.ReadHdus(path);
            hdu = FitsFile.FindImageHdu(hdus, Path.GetFileName(path));
        }
        catch (Exception ex) { return "✗  Not a readable FITS image: " + ex.Message; }
        var f = FrameInfo.FromCards(path, hdu.Cards, hdu.Width, hdu.Height);
        var parts = new List<string>();
        if (kind != Kind.Bias || f.Exposure is > 0.01) parts.Add(FrameInfo.Secs(f.Exposure));
        if (kind == Kind.Flat && f.Filter is not null) parts.Add(f.Filter);
        if (f.Gain is not null) parts.Add($"gain {FrameInfo.Fmt(f.Gain)}");
        if (f.Offset is not null) parts.Add($"offset {FrameInfo.Fmt(f.Offset)}");
        if (f.XBin is not null) parts.Add($"{FrameInfo.Fmt(f.XBin)}×{FrameInfo.Fmt(f.YBin)}");
        if (f.SetTemp is not null) parts.Add($"{FrameInfo.Fmt(f.SetTemp)} °C");
        var comb = FitsCard.FindValue(hdu.Cards, "COMBINE");
        var n = FitsCard.FindValue(hdu.Cards, "NCOMBINE");
        if (comb is not null && comb.IsString)
            parts.Add(n is null ? $"{comb.AsString()?.Trim()}" : $"{comb.AsString()?.Trim()} of {FrameInfo.Fmt(n.AsDouble())}");
        if (kind == Kind.Flat && f.DarkFlatSubtracted) parts.Add("dark-flat subtracted");

        var line = "✓  " + string.Join(" · ", parts);
        if (kind == Kind.Bias && scalingBias)
        {
            var bad = FlatDarkPlan.BiasCheck(f);
            if (bad.Count > 0) return "✗  Not a bias frame (IMAGETYP " + (f.ImageType ?? "missing") + ", " + FrameInfo.Secs(f.Exposure) + ") — dark scaling needs a real master bias";
        }
        if (kind == Kind.Flat && darkFlatsTicked && f.DarkFlatSubtracted)
            return "⚠  " + string.Join(" · ", parts) + " — already corrected: untick Dark flats";
        if (kind == Kind.Flat && !darkFlatsTicked && !f.DarkFlatSubtracted)
            return "⚠  " + string.Join(" · ", parts) + " — no dark-flat subtracted (tick Dark flats, or correct it on Master Frames)";
        return line;
    }
}
