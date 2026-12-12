using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #17: which master flat each light gets. Either one chosen master flat (already
/// loaded, with any dark-flat already subtracted), or a library folder of master flats from which the
/// one matching the light's filter, gain, offset, binning, readout mode, temperature and size is
/// picked. Several matches: one with a dark-flat record (DFLATSUB) first, then the newest DATE-OBS.
/// A library flat without DFLATSUB gets a matching dark-flat subtracted when dark flats are on
/// (one dark-flat file, or a folder of master dark-flats picked by exposure).</summary>
public sealed class FlatChooser
{
    private readonly MasterFrame? _fixed;
    private readonly List<FrameInfo> _library;
    private readonly MasterFrame? _darkFlat;
    private readonly List<FrameInfo>? _darkFlatLibrary;
    private readonly bool _darkFlatsOn;
    private readonly LinkedList<MasterFrame> _cache = new();
    private readonly HashSet<string> _warned = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public bool UsesLibrary { get; }
    public IReadOnlyList<FrameInfo> Library => _library;
    /// <summary>Raised (once per flat) when a library flat has no dark-flat record and none is applied.</summary>
    public Action<string>? Warn { get; set; }
    /// <summary>Raised when a library flat is loaded (and what was subtracted from it).</summary>
    public Action<string>? Loaded { get; set; }

    /// <summary>One fixed master flat.</summary>
    public FlatChooser(MasterFrame fixedFlat)
    {
        _fixed = fixedFlat;
        _library = new();
    }

    /// <summary>A library of master flats. <paramref name="darkFlat"/> (one master) or
    /// <paramref name="darkFlatLibrary"/> (several, by exposure) when dark flats are on.</summary>
    public FlatChooser(IReadOnlyList<FrameInfo> library, bool darkFlatsOn, MasterFrame? darkFlat, IReadOnlyList<FrameInfo>? darkFlatLibrary)
    {
        _library = library.ToList();
        UsesLibrary = true;
        _darkFlatsOn = darkFlatsOn;
        _darkFlat = darkFlat;
        _darkFlatLibrary = darkFlatLibrary?.ToList();
    }

    public sealed record Choice(FrameInfo? Flat, FrameInfo? DarkFlat, string? Problem)
    {
        public bool Ok => Problem is null;
    }

    /// <summary>Header-only index of the master FITS files directly inside a folder.</summary>
    public static List<FrameInfo> IndexFolder(string folder, string what, Action<string> warn)
    {
        var list = new List<FrameInfo>();
        foreach (var f in Directory.EnumerateFiles(folder)
                     .Where(Pipeline.CalibrationPipeline.IsFits)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try { list.Add(FrameInfo.Read(f)); }
            catch (Exception ex) { warn($"  Skipping {Path.GetFileName(f)} in the {what}: {ex.Message}"); }
        }
        return list;
    }

    private static string Setup(FrameInfo l) =>
        $"filter {l.Filter ?? "?"}, gain {FrameInfo.Fmt(l.Gain)}, offset {FrameInfo.Fmt(l.Offset)}, " +
        $"{FrameInfo.Fmt(l.XBin)}×{FrameInfo.Fmt(l.YBin)}, {FrameInfo.Fmt(l.SetTemp)} °C";

    /// <summary>Picks the flat (and dark-flat, if one is to be subtracted) for a light — headers only.</summary>
    public Choice Choose(FrameInfo light)
    {
        if (!UsesLibrary) return new(FrameInfo.FromMaster(_fixed!), null, null);
        if (light.Filter is null)
            return new(null, null, $"Light {light.Name} has no FILTER keyword, so no flat can be picked from the library");
        var matches = _library
            .Where(f => FrameInfo.NormFilter(f.Filter) == FrameInfo.NormFilter(light.Filter) && DarkChooser.CameraMatch(f, light))
            .OrderByDescending(f => f.DarkFlatSubtracted)
            .ThenByDescending(f => f.DateObs ?? "", StringComparer.Ordinal)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (matches.Count == 0)
            return new(null, null, $"No master flat in the flat library matches lights of {Setup(light)}");
        var flat = matches[0];

        if (flat.DarkFlatSubtracted)
        {
            if (_darkFlatsOn)
                return new(flat, null, $"Master flat {flat.Name} is already dark-calibrated (DFLATSUB in its header). Untick Dark flats, or it would be subtracted twice.");
            return new(flat, null, null);
        }
        if (!_darkFlatsOn) return new(flat, null, null);

        if (_darkFlat is not null)
        {
            var df = FrameInfo.FromMaster(_darkFlat);
            var errs = MatchRules.Exposure(df, flat, "Dark-flat", $"flat {flat.Name}");
            errs.AddRange(MatchRules.Camera(df, flat, "Dark-flat", $"flat {flat.Name}"));
            return errs.Count == 0 ? new(flat, df, null) : new(flat, null, errs[0]);
        }
        var dfm = (_darkFlatLibrary ?? new())
            .FirstOrDefault(d => d.Exposure is double e && flat.Exposure is double fe && MatchRules.SameExposure(e, fe) && DarkChooser.CameraMatch(d, flat));
        return dfm is not null
            ? new(flat, dfm, null)
            : new(flat, null, $"No master dark-flat of {FrameInfo.Secs(flat.Exposure)} (the exposure of flat {flat.Name}) in the dark-flats folder");
    }

    /// <summary>The loaded flat for a choice (keeps the last two in memory), with its dark-flat
    /// subtracted when one was chosen.</summary>
    public MasterFrame Load(Choice c)
    {
        if (!UsesLibrary) return _fixed!;
        var flat = c.Flat!;
        lock (_gate)
        {
            var hit = _cache.FirstOrDefault(m => m.Source == flat.Path);
            if (hit is not null) { _cache.Remove(hit); _cache.AddFirst(hit); return hit; }
            var m = MasterFrame.Load(flat.Path);
            if (c.DarkFlat is not null)
            {
                var df = _darkFlat is not null && _darkFlat.Source == c.DarkFlat.Path ? _darkFlat : MasterFrame.Load(c.DarkFlat.Path);
                m = new FlatDarkPlan { DarkFlat = df }.ApplyToMaster(m);
                Loaded?.Invoke($"Flat library: {flat.Name}, dark-flat {c.DarkFlat.Name} subtracted");
            }
            else
            {
                Loaded?.Invoke($"Flat library: {flat.Name}");
                if (!flat.DarkFlatSubtracted && _warned.Add(flat.Path))
                    Warn?.Invoke($"Master flat {flat.Name} has no dark-flat subtracted (no DFLATSUB record). The AAVSO method subtracts a dark-flat from the flats: tick Dark flats, or rebuild the flat on the Master Frames tab. (If other software already dark-calibrated it, ignore this.)");
            }
            _cache.AddFirst(m);
            while (_cache.Count > 2) _cache.RemoveLast();
            return m;
        }
    }
}
