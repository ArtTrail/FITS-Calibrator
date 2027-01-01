using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FitsCalibrator.Services;

/// <summary>Loads and saves config.json in %AppData%\FITSCalibrator\. One shared instance
/// (<see cref="Current"/>) for the whole process, so no window saves a stale copy over another's
/// changes. Setting the FITSCALIBRATOR_CONFIG_DIR environment variable points it at another
/// folder (used by test runs so they never touch the real configuration).</summary>
public static class ConfigService
{
    public static readonly string AppDataDir =
        Environment.GetEnvironmentVariable("FITSCALIBRATOR_CONFIG_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FITSCalibrator");

    public static string ConfigPath => Path.Combine(AppDataDir, "config.json");

    private static AppConfig? _current;
    public static AppConfig Current => _current ??= Load();

    /// <summary>True when config.json already existed at startup — distinguishes an upgrade from a
    /// brand-new install for the What's New popup.</summary>
    public static bool ExistedAtStartup { get; private set; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                ExistedAtStartup = true;
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), Options) ?? new AppConfig();
            }
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Config] Could not read {ConfigPath}: {ex.Message} — using defaults.");
        }
        return new AppConfig();
    }

    public static void Save() => Save(Current);

    public static void Save(AppConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Options));
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Config] Could not save {ConfigPath}: {ex.Message}");
        }
    }

    /// <summary>Copies the settings of a FITS Calibrator 2.x installation
    /// (fits_calibrator_settings.json, kept beside the 2.x program) into <paramref name="cfg"/>.
    /// Returns how many values were imported.</summary>
    public static int ImportV2Settings(string path, AppConfig cfg)
    {
        var o = JsonNode.Parse(File.ReadAllText(path))?.AsObject()
                ?? throw new InvalidDataException("The file is not a FITS Calibrator settings file.");
        int n = 0;
        string? S(string k) => o.TryGetPropertyValue(k, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
        bool? B(string k) => o.TryGetPropertyValue(k, out var v) && v is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : null;
        double? D(string k) => o.TryGetPropertyValue(k, out var v) && v is JsonValue jv && jv.TryGetValue<double>(out var d) ? d : null;
        void Set<T>(T? v, Action<T> apply) where T : struct { if (v is not null) { apply(v.Value); n++; } }
        void SetS(string? v, Action<string> apply) { if (v is not null) { apply(v); n++; } }

        SetS(S("watch_dir"), v => cfg.InputDir = v);
        SetS(S("output_dir"), v => cfg.OutputDir = v);
        Set(B("ps_enabled"), v => cfg.PlateSolveEnabled = v);
        SetS(S("astap_exe"), v => cfg.AstapExe = v);
        Set(D("search_radius"), v => cfg.SearchRadius = v);
        Set(B("blind_retry"), v => cfg.BlindRetry = v);
        Set(B("cal_enabled"), v => cfg.CalEnabled = v);
        Set(B("cal_use_master"), v => cfg.UseMasterFiles = v);
        Set(B("darks_enabled"), v => cfg.DarksEnabled = v);
        SetS(S("darks_dir"), v => cfg.DarksDir = v);
        SetS(S("darks_master_file"), v => cfg.DarksMasterFile = v);
        Set(B("flats_enabled"), v => cfg.FlatsEnabled = v);
        SetS(S("flats_dir"), v => cfg.FlatsDir = v);
        SetS(S("flats_master_file"), v => cfg.FlatsMasterFile = v);
        Set(B("bias_enabled"), v => cfg.BiasEnabled = v);
        SetS(S("bias_dir"), v => cfg.BiasDir = v);
        SetS(S("bias_master_file"), v => cfg.BiasMasterFile = v);
        Set(B("schedule_enabled"), v => cfg.ScheduleStartEnabled = v);
        SetS(S("schedule_time"), v => cfg.ScheduleStartTime = v);
        Set(B("schedule_stop_enabled"), v => cfg.ScheduleStopEnabled = v);
        SetS(S("schedule_stop_time"), v => cfg.ScheduleStopTime = v);
        SetS(S("master_frame_type"), v => cfg.MasterFrameType = v);
        Set(D("master_sigma"), v => cfg.MasterSigma = v);
        return n;
    }
}

/// <summary>Everything FITS Calibrator remembers between sessions. Names follow the 2.x settings
/// keys (see <see cref="ConfigService.ImportV2Settings"/>).</summary>
public class AppConfig
{
    // Directories
    public string InputDir { get; set; } = "";
    public string OutputDir { get; set; } = "";

    // Calibration (science frames)
    public bool CalEnabled { get; set; }
    public bool UseMasterFiles { get; set; }
    public bool DarksEnabled { get; set; } = true;
    public string DarksDir { get; set; } = "";
    public string DarksMasterFile { get; set; } = "";
    public bool FlatsEnabled { get; set; } = true;
    public string FlatsDir { get; set; } = "";
    public string FlatsMasterFile { get; set; } = "";
    public bool BiasEnabled { get; set; }
    public string BiasDir { get; set; } = "";
    public string BiasMasterFile { get; set; } = "";
    /// <summary>#9: dark-flats subtracted from the flats.</summary>
    public bool DarkFlatsEnabled { get; set; }
    public string DarkFlatsDir { get; set; } = "";
    public string DarkFlatsMasterFile { get; set; } = "";
    /// <summary>#15: in Master files mode, the Darks box is a folder of master darks (a library).</summary>
    public bool DarkLibrary { get; set; }
    public string DarksLibraryDir { get; set; } = "";
    /// <summary>Issue #17: Flats points at a folder of master flats (one per filter).</summary>
    public bool FlatLibrary { get; set; }
    public string FlatsLibraryDir { get; set; } = "";
    /// <summary>With the flat library: one master dark-flat file, or a folder of master dark-flats.</summary>
    public string DarkFlatsLibraryPath { get; set; } = "";
    /// <summary>#15: scale the dark to each light's exposure (needs a master bias).</summary>
    public bool ScaleDarks { get; set; }
    /// <summary>Issue #22: Raw frame folders mode combines with a sigma-clipped mean (default) or, when false, a
    /// median (what 2.x always did). Defaults to Mean: a median of coarse-step camera data loses the level.</summary>
    public bool RawCombineMean { get; set; } = true;
    /// <summary>Calibrated lights go into a subfolder of Calibrated for each filter.</summary>
    public bool FilterSubfolders { get; set; }
    /// <summary>Issues #30/#31: compression for calibrated lights — "None" (default: plain .fits),
    /// "RICE_1", "GZIP_2" or "GZIP_1" (written as &lt;frame&gt;_CAL.fits.fz).</summary>
    public string OutputCompression { get; set; } = "None";
    /// <summary>Rounding (quantize) level q: steps of tile noise ÷ q. Default 16.</summary>
    public double QuantizeLevel { get; set; } = 16;
    /// <summary>No rounding at all (GZIP only; float frames then shrink only ~1.2×).</summary>
    public bool CompressLossless { get; set; }
    /// <summary>"SUBTRACTIVE_DITHER_2" (default), "SUBTRACTIVE_DITHER_1" or "NO_DITHER".</summary>
    public string QuantizeDither { get; set; } = "SUBTRACTIVE_DITHER_2";
    /// <summary>Run tab: Monitor and Process Existing Files use the Batch's folders instead of
    /// the Data tab's Input/Output Directory.</summary>
    public bool UseNightPlan { get; set; }
    public System.Collections.Generic.List<NightPlanRow> NightPlan { get; set; } = new();
    /// <summary>Issue #23: the last master checked on the QC tab.</summary>
    public string QcLastFile { get; set; } = "";

    // Plate solve
    public bool PlateSolveEnabled { get; set; } = true;
    public string AstapExe { get; set; } = "";
    /// <summary>StarFix's install folder (or StarFix.app on macOS).</summary>
    public string StarFixDir { get; set; } = "";
    /// <summary>"ASTAP" or "StarFix".</summary>
    public string PrimarySolver { get; set; } = "ASTAP";
    /// <summary>"None", or the solver that is not the primary.</summary>
    public string FallbackSolver { get; set; } = "None";
    public double SearchRadius { get; set; } = 0.5;
    public bool BlindRetry { get; set; } = true;

    // Run / schedule
    public bool ScheduleStartEnabled { get; set; }
    public string ScheduleStartTime { get; set; } = "20:00";
    public bool ScheduleStopEnabled { get; set; }
    public string ScheduleStopTime { get; set; } = "06:00";

    // Master Frames tab
    public string MasterSourceDir { get; set; } = "";
    public string MasterOutputDir { get; set; } = "";
    public string MasterFrameType { get; set; } = "dark";
    public double MasterSigma { get; set; } = 3.0;
    /// <summary>Master Frames combine: true = sigma-clipped mean (default), false = sigma-clipped median (2.x).</summary>
    public bool MasterCombineMean { get; set; } = true;
    /// <summary>Issue #18: build one master from each subfolder of Source Frames.</summary>
    public bool MasterPerSubfolder { get; set; }
    /// <summary>#9, flats only: "darkflat", "scaled" (master bias + scaled master dark) or "none".</summary>
    public string MasterFlatSubtract { get; set; } = "darkflat";
    public string MasterDarkFlatPath { get; set; } = "";
    public string MasterScaleBias { get; set; } = "";
    public string MasterScaleDark { get; set; } = "";

    // Orbit (#35)
    /// <summary>Other ArtTrail apps on this PC may ask FITS Calibrator to open watch sessions.</summary>
    public bool AllowOrbit { get; set; }
    /// <summary>The same, for paired computers on the local network. Needs <see cref="AllowOrbit"/>.</summary>
    public bool AllowOrbitLan { get; set; }
    /// <summary>Off: a session ends when the app that opened it says so, and only then.</summary>
    public bool OrbitIdleEnd { get; set; }
    /// <summary>With <see cref="OrbitIdleEnd"/>: a session ends by itself after this long with no new frames.</summary>
    public int OrbitIdleMinutes { get; set; } = 120;
    /// <summary>Not saved: the Schedule Stop time when it is ticked and valid, else null.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public volatile string? ScheduleStopLive;

    // App
    public bool CheckForUpdatesAtStartup { get; set; } = true;
    public string SkippedUpdateVersion { get; set; } = "";
    public string LastWhatsNewVersion { get; set; } = "";
    public int SelectedTab { get; set; }
    /// <summary>Issue #11: the folder each Browse button last opened a file or folder in, keyed by
    /// the picker's title (one title per field). Used when that field is empty, so a Browse never
    /// starts in the folder some other field last used.</summary>
    public System.Collections.Generic.Dictionary<string, string> BrowseDirs { get; set; } = new();
}

/// <summary>One row of the Run tab's Batch: a folder of lights and where its Calibrated folder goes.</summary>
public class NightPlanRow
{
    public bool Enabled { get; set; } = true;
    /// <summary>Shown in the log as [Name]; blank = the input folder's name.</summary>
    public string Name { get; set; } = "";
    public string InputDir { get; set; } = "";
    public string OutputDir { get; set; } = "";
}
