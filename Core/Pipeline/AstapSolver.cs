using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FitsCalibrator.Core.Fits;

namespace FitsCalibrator.Core.Pipeline;

/// <summary>Plate solving through ASTAP's command line, as the Python versions did: a directed solve
/// (<c>-f file -r radius -update</c>), optionally retried as a full blind search
/// (<c>-r 180 -fov 0</c>); success is <c>PLTSOLVD=T</c> in ASTAP's .ini; the .ini and .wcs side files
/// are deleted. <see cref="PlateSolver"/> decides the order of attempts.</summary>
public static class AstapSolver
{
    public const string DownloadUrl = "https://www.hnsky.org/astap.htm";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(300);

    public static readonly string[] CatalogPrefixes = { "h17", "h18", "h19", "w08", "d05", "d20", "d50", "d80", "g05", "g17", "m17", "v17", "v50" };

    /// <summary>Common install locations, checked by Auto-detect.</summary>
    public static IEnumerable<string> CandidatePaths()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return @"C:\Program Files\astap\astap.exe";
            yield return @"C:\Program Files (x86)\astap\astap.exe";
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            yield return Path.Combine(local, "astap", "astap.exe");
            yield return Path.Combine(local, "Programs", "astap", "astap.exe");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/ASTAP.app/Contents/MacOS/astap";
            yield return "/usr/local/bin/astap";
            yield return "/opt/homebrew/bin/astap";
        }
        else
        {
            yield return "/opt/astap/astap";
            yield return "/usr/bin/astap";
            yield return "/usr/local/bin/astap";
        }
    }

    public static string? AutoDetect() => CandidatePaths().FirstOrDefault(File.Exists);

    /// <summary>Looks for star-catalog files (H17/H18/…) anywhere under the executable's folder.
    /// Returns (message, ok).</summary>
    public static (string Message, bool Ok) CheckCatalog(string exePath)
    {
        string? dir;
        try { dir = Path.GetDirectoryName(exePath); } catch { dir = null; }
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return ("⚠  Cannot locate ASTAP directory", false);
        // macOS app bundle: catalogs usually sit in /usr/local/opt/astap or beside the app.
        var dirs = new List<string> { dir };
        if (OperatingSystem.IsMacOS()) dirs.AddRange(new[] { "/usr/local/opt/astap", "/opt/astap" }.Where(Directory.Exists));
        try
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var d in dirs)
                foreach (var f in Directory.EnumerateFiles(d, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    var name = Path.GetFileName(f).ToLowerInvariant();
                    var p = CatalogPrefixes.FirstOrDefault(name.StartsWith);
                    if (p is not null) found.Add(p.ToUpperInvariant());
                }
            if (found.Count > 0) return ($"✓  Catalog found: {string.Join(", ", found)}", true);
            return ("⚠  No catalog found — download a catalog (D50, D80, H18, etc.) from hnsky.org", false);
        }
        catch
        {
            return ("⚠  Could not read ASTAP directory", false);
        }
    }

    /// <summary>Runs ASTAP once. Returns (solved, stderr).</summary>
    public static async Task<(bool Solved, string Stderr)> RunOnceAsync(string exe, string workPath, double radius, bool blind, IActivityLog log)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(workPath);
        // Same text Python's str() gave: "0.5" for the directed search, "180" for the blind one.
        psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(blind ? "180" : PyFloat.Repr(radius));
        psi.ArgumentList.Add("-update");
        if (blind) { psi.ArgumentList.Add("-fov"); psi.ArgumentList.Add("0"); }

        string stderr = "";
        try
        {
            using var p = Process.Start(psi);
            if (p is null) { log.Error($"Solver not found: {exe}"); return (false, ""); }
            var errTask = p.StandardError.ReadToEndAsync();
            var outTask = p.StandardOutput.ReadToEndAsync();
            var exited = p.WaitForExitAsync();
            if (await Task.WhenAny(exited, Task.Delay(Timeout)) != exited)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                log.Error($"Solver timed out on {Path.GetFileName(workPath)}");
                return (false, "");
            }
            stderr = await errTask;
            await outTask;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            log.Error($"Solver not found: {exe}");
            return (false, "");
        }
        catch (Exception ex)
        {
            log.Error($"Solver error on {Path.GetFileName(workPath)}: {ex.Message}");
            return (false, "");
        }

        var ini = Path.ChangeExtension(workPath, ".ini");
        var wcs = Path.ChangeExtension(workPath, ".wcs");
        bool solved = false;
        if (File.Exists(ini))
        {
            try { solved = File.ReadAllText(ini).Contains("PLTSOLVD=T", StringComparison.Ordinal); } catch { }
            try { File.Delete(ini); } catch { }
        }
        if (File.Exists(wcs)) { try { File.Delete(wcs); } catch { } }
        return (solved, stderr);
    }

    /// <summary>The solvers add WCS keywords but never correct RA/DEC; overwrite them with the solved
    /// field centre so a wrong mount-reported position does not survive a successful solve. ASTAP puts
    /// its reference pixel at the image centre, so this is exactly CRVAL1/CRVAL2 (as in 2.x); StarFix
    /// puts it elsewhere, so the centre is worked out through the TAN projection.</summary>
    public static void SyncRaDecToSolution(string path, IActivityLog log)
    {
        try
        {
            FitsFile.UpdatePrimaryHeader(path, cards =>
            {
                var centre = FieldCentre(cards);
                if (centre is null) return;
                FitsFile.SetReal(cards, "RA", centre.Value.Ra);
                FitsFile.SetReal(cards, "DEC", centre.Value.Dec);
            });
        }
        catch (Exception ex)
        {
            log.Warn($"Could not sync RA/DEC header to solved position for {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    /// <summary>RA/DEC (degrees) of the image centre from a TAN WCS, or null if the header has none.</summary>
    public static (double Ra, double Dec)? FieldCentre(IReadOnlyList<string> cards)
    {
        double? V(string k) => FitsCard.FindValue(cards, k)?.AsDouble();
        var ra0 = V("CRVAL1"); var dec0 = V("CRVAL2");
        if (ra0 is null || dec0 is null) return null;
        double? n1 = V("NAXIS1"), n2 = V("NAXIS2"), p1 = V("CRPIX1"), p2 = V("CRPIX2");
        if (n1 is null || n2 is null || p1 is null || p2 is null) return (ra0.Value, dec0.Value);

        // FITS pixel coordinates are 1-based: the centre of an N-pixel axis is (N + 1) / 2.
        double dx = (n1.Value + 1) / 2 - p1.Value, dy = (n2.Value + 1) / 2 - p2.Value;
        if (dx == 0 && dy == 0) return (ra0.Value, dec0.Value);
        var ctype = FitsCard.FindValue(cards, "CTYPE1")?.AsString() ?? "";
        if (!ctype.Contains("TAN", StringComparison.OrdinalIgnoreCase)) return (ra0.Value, dec0.Value);

        double cd11, cd12, cd21, cd22;
        if (V("CD1_1") is double a)
        {
            cd11 = a; cd12 = V("CD1_2") ?? 0; cd21 = V("CD2_1") ?? 0; cd22 = V("CD2_2") ?? 0;
        }
        else
        {
            double c1 = V("CDELT1") ?? 0, c2 = V("CDELT2") ?? 0;
            cd11 = (V("PC1_1") ?? 1) * c1; cd12 = (V("PC1_2") ?? 0) * c1;
            cd21 = (V("PC2_1") ?? 0) * c2; cd22 = (V("PC2_2") ?? 1) * c2;
        }
        const double D = Math.PI / 180;
        double xi = (cd11 * dx + cd12 * dy) * D, eta = (cd21 * dx + cd22 * dy) * D;
        double d0 = dec0.Value * D;
        double den = Math.Cos(d0) - eta * Math.Sin(d0);
        double ra = ra0.Value + Math.Atan2(xi, den) / D;
        double dec = Math.Atan2(Math.Sin(d0) + eta * Math.Cos(d0), Math.Sqrt(xi * xi + den * den)) / D;
        ra = (ra % 360 + 360) % 360;
        return (ra, dec);
    }
}
