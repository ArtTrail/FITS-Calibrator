using System;
using System.IO;
using System.Linq;

namespace FitsCalibrator.Services;

/// <summary>
/// Writes a timestamped session log to %AppData%\FITSCalibrator\logs\.
/// Keeps the five most recent sessions (this one included); older files are deleted at startup.
/// All writes are best-effort — exceptions are silently swallowed.
/// </summary>
public static class SessionLogService
{
    public static readonly string LogDir = Path.Combine(ConfigService.AppDataDir, "logs");

    private static string _logPath = "";

    public static string CurrentLogPath => _logPath;

    public static void Initialize(string appVersion)
    {
        try
        {
            Directory.CreateDirectory(LogDir);

            // Keep 5 sessions in all: the 4 most recent prior logs plus the one starting now.
            var old = Directory.GetFiles(LogDir, "FITSCalibrator_diagnostics_*.log")
                               .OrderByDescending(f => f)
                               .Skip(4)
                               .ToArray();
            foreach (var f in old)
                try { File.Delete(f); } catch { }

            _logPath = Path.Combine(LogDir, $"FITSCalibrator_diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        }
        catch { return; }

        Write($"=== FITS Calibrator {appVersion} — Session started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
        Write("");
    }

    /// <summary>
    /// Fired on the calling thread whenever a new line is written.
    /// Subscribers are responsible for dispatching to the UI thread if needed.
    /// </summary>
    public static event Action<string>? LineWritten;

    /// <summary>
    /// Writes a single line with a [HH:mm:ss] prefix.
    /// Pass an empty string to write a blank separator line.
    /// </summary>
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        if (string.IsNullOrEmpty(_logPath)) return;
        var line = string.IsNullOrEmpty(message)
            ? ""
            : $"[{DateTime.Now:HH:mm:ss}]  {message}";
        // Pipeline threads and the UI write concurrently.
        lock (Gate)
        {
            try { File.AppendAllText(_logPath, line + Environment.NewLine); }
            catch { }
        }
        LineWritten?.Invoke(line);
    }

    /// <summary>Returns the full text of the current session log.</summary>
    public static string ReadAll()
    {
        if (string.IsNullOrEmpty(_logPath) || !File.Exists(_logPath)) return "";
        try { return File.ReadAllText(_logPath); }
        catch { return ""; }
    }
}
