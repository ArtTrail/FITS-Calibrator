using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FitsCalibrator.Core.Calibration;

/// <summary>Issue #36: is a file under the input folder a light, or a calibration frame that must not
/// be calibrated as one? Looks at IMAGETYP, then the file name, then the folders between the input
/// folder and the file.</summary>
public static class FrameTypeCheck
{
    /// <summary>Why a file is skipped. <see cref="Reason"/> is the same for every file of a folder that
    /// is skipped for the same cause, so the log can list them together.</summary>
    public sealed record Skip(string Reason);

    /// <summary>Null when the file is to be processed as a light.</summary>
    public static Skip? Check(FrameInfo f, string inputDir)
    {
        var header = TypeWord(f.ImageType, out bool headerLight);
        if (header is not null && !headerLight)
            return new Skip($"IMAGETYP says {f.ImageType}");

        string says = f.ImageType is null ? "there is no IMAGETYP" : $"IMAGETYP says {f.ImageType}";
        var name = TypeWord(Path.GetFileNameWithoutExtension(f.Path), out bool nameLight);
        // "Dark Nebula_LIGHT_R_0001.fits": the name says light as well, so it isn't a calibration frame's.
        // Nor is "Dark Nebula_R_0001.fits" in a LIGHT folder with IMAGETYP LIGHT: there it is the target's name.
        if (name is not null && !nameLight && !(headerLight && NearestTypeFolderIsLight(f.Path, inputDir)))
            return new Skip($"{says}, but the file name says {name}");

        // Nearest folder first. A LIGHT folder settles it: "Dark Nebula\2026-12-30\LIGHT\R\…" is a light.
        foreach (var folder in FoldersUp(f.Path, inputDir))
        {
            var t = TypeWord(folder, out bool light);
            if (light) return null;
            if (t is not null) return new Skip($"{says}, but the folder name '{folder}' says {t}");
        }
        return null;
    }

    /// <summary>The names of the folders between the input folder and the file, nearest the file first.</summary>
    private static string[] FoldersUp(string path, string inputDir)
    {
        try
        {
            var rel = Path.GetRelativePath(inputDir, Path.GetDirectoryName(Path.GetFullPath(path)) ?? inputDir);
            return rel.Split('\\', '/').Where(s => s.Length > 0 && s != "." && s != "..").Reverse().ToArray();
        }
        catch (ArgumentException) { return []; }
    }

    private static bool NearestTypeFolderIsLight(string path, string inputDir)
    {
        foreach (var folder in FoldersUp(path, inputDir))
        {
            var t = TypeWord(folder, out bool light);
            if (light) return true;
            if (t is not null) return false;
        }
        return false;
    }

    /// <summary>The calibration frame type a text names as a word of its own ("bias", "dark", "flat" or
    /// "dark-flat"), or null. "darks_60s", "MasterDark" and "FlatWizard" count; "Tobias" does not.
    /// <paramref name="light"/>: the text also has the word light.</summary>
    public static string? TypeWord(string? text, out bool light)
    {
        light = false;
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Words: runs of letters, also split where a capital follows a small letter.
        var words = Regex.Matches(text, @"\p{Lu}?\p{Ll}+|\p{Lu}+(?!\p{Ll})")
                         .Select(m => Regex.Replace(m.Value.ToLowerInvariant(), "^master", "")).ToList();
        light = words.Any(w => w is "light" or "lights");
        bool dark = words.Any(w => w is "dark" or "darks");
        bool flat = words.Any(w => w is "flat" or "flats" or "skyflat" or "skyflats" or "domeflat" or "domeflats" or "flatfield");
        if (words.Any(w => w is "darkflat" or "darkflats" or "flatdark" or "flatdarks") || (dark && flat)) return "dark-flat";
        if (words.Any(w => w is "bias" or "biases" or "zero")) return "bias";
        return flat ? "flat" : dark ? "dark" : null;
    }
}
