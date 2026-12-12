using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FitsCalibrator.Core.Pipeline;

/// <summary>Plate solving through StarFix (ArtTrail/StarFix), a separate app with its own offline
/// Gaia DR3 catalog. FITS Calibrator runs StarFix's bundled command-line solver
/// (<c>PySolver/solve/solve[.exe] file -r radius --json</c>), which writes the WCS and PLTSOLVD=T
/// into the file in place, as ASTAP does. StarFix only does a directed search around the header's
/// RA/DEC; it has no blind mode.</summary>
public static class StarFixSolver
{
    public const string DownloadUrl = "https://github.com/ArtTrail/StarFix/releases/latest";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(300);

    private static string ExeName => OperatingSystem.IsWindows() ? "solve.exe" : "solve";

    /// <summary>The folder that holds StarFix's PySolver folder. Accepts the install folder itself
    /// or, on macOS, the StarFix.app bundle.</summary>
    public static string ResolveRoot(string installPath)
    {
        var p = (installPath ?? "").Trim().TrimEnd('/', '\\');
        if (p.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(p, "Contents", "MacOS");
        return p;
    }

    public static string SolveExePath(string installPath) =>
        Path.Combine(ResolveRoot(installPath), "PySolver", "solve", ExeName);

    public static bool IsValidInstall(string installPath) =>
        !string.IsNullOrWhiteSpace(installPath) && File.Exists(SolveExePath(installPath));

    /// <summary>Finds an installed StarFix: the Windows uninstall entry its installer writes, then the
    /// usual install folders.</summary>
    public static string? AutoDetect()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var reg = RegistryInstallLocation();
            if (reg is not null) candidates.Add(reg);
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarFix"));
            candidates.Add(@"C:\Program Files\StarFix");
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.Add("/Applications/StarFix.app");
            var home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home)) candidates.Add(Path.Combine(home, "Applications", "StarFix.app"));
        }
        else
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home)) candidates.Add(Path.Combine(home, "StarFix"));
            candidates.Add("/opt/StarFix");
        }
        return candidates.FirstOrDefault(IsValidInstall);
    }

    [SupportedOSPlatform("windows")]
    private static string? RegistryInstallLocation()
    {
        try
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                using var baseKey = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (baseKey is null) continue;
                foreach (var name in baseKey.GetSubKeyNames())
                {
                    using var k = baseKey.OpenSubKey(name);
                    if (k?.GetValue("DisplayName") is not string dn || !dn.StartsWith("StarFix", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.GetValue("InstallLocation") is string loc && Directory.Exists(loc)) return loc.TrimEnd('\\', '/');
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>StarFix's own settings folder (same rule StarFix uses).</summary>
    private static string StarFixDataDir()
    {
        var path = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(path)) return Path.Combine(path, "StarFix");
        var home = Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrEmpty(home) ? "" : Path.Combine(home, ".config", "StarFix");
    }

    /// <summary>Where StarFix keeps its Gaia catalog: the path in StarFix's own config.json (read only,
    /// never written), else StarFix's default.</summary>
    public static string CatalogDir()
    {
        var dataDir = StarFixDataDir();
        if (dataDir.Length == 0) return "";
        try
        {
            var cfg = Path.Combine(dataDir, "config.json");
            if (File.Exists(cfg))
            {
                var p = JsonNode.Parse(File.ReadAllText(cfg))?["GaiaCatalogPath"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(p)) return p;
            }
        }
        catch { }
        return Path.Combine(dataDir, "gaia_catalog");
    }

    public static (string Message, bool Ok) CheckCatalog()
    {
        var dir = CatalogDir();
        try
        {
            if (dir.Length > 0 && Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
                return ($"✓  Gaia catalog found: {dir}", true);
        }
        catch { }
        return ("⚠  StarFix's Gaia catalog was not found — open StarFix and use Tools → Download Gaia Catalog", false);
    }

    /// <summary>Runs StarFix's solver once on <paramref name="path"/> (writes the WCS in place on success).
    /// Returns (solved, detail): the match summary, or why it failed.</summary>
    public static async Task<(bool Solved, string Detail)> RunOnceAsync(string installPath, string path, double radius, IActivityLog log)
    {
        var exe = SolveExePath(installPath);
        if (!File.Exists(exe)) return (false, $"StarFix solver not found: {exe}");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(path);
        psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(radius.ToString("0.####", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--json");
        var cat = CatalogDir();
        if (cat.Length > 0 && Directory.Exists(cat)) psi.Environment["STARFIX_GAIA_CATALOG_DIR"] = cat;

        string stdout, stderr;
        int exit;
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return (false, $"Could not start {exe}");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            var exited = p.WaitForExitAsync();
            if (await Task.WhenAny(exited, Task.Delay(Timeout)) != exited)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, $"timed out after {Timeout.TotalSeconds:0} s");
            }
            stdout = (await outTask).Trim();
            stderr = (await errTask).Trim();
            exit = p.ExitCode;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        if (exit != 0 || stdout.Length == 0)
            return (false, LastErrorLine(stderr) ?? $"exit code {exit}");

        try
        {
            // --json prints one JSON line; take the last line in case anything else reached stdout.
            var json = JsonNode.Parse(stdout.Split('\n').Last(l => l.Trim().Length > 0));
            int matched = json?["num_matched"]?.GetValue<int>() ?? 0;
            int detected = json?["num_detected"]?.GetValue<int>() ?? 0;
            double rms = json?["rms_pixels"]?.GetValue<double>() ?? double.NaN;
            return (true, $"{matched}/{detected} stars matched, RMS {rms.ToString("0.00", CultureInfo.InvariantCulture)} px");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return (false, "could not read StarFix's output");
        }
    }

    /// <summary>The last meaningful line of a Python traceback / error output.</summary>
    private static string? LastErrorLine(string stderr)
    {
        // PyInstaller adds a generic "[PYI-…] Failed to execute script" line after the real error.
        var line = stderr.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && !l.StartsWith("[PYI-"));
        if (line is null) return null;
        return line.Length > 200 ? line[..200] : line;
    }
}
