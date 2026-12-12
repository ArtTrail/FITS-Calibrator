using System;
using FitsCalibrator.Core.Pipeline;

namespace FitsCalibrator.Services;

/// <summary>The app's activity log: every line goes to the session log (Tools → Diagnostics, and
/// %AppData%\FITSCalibrator\logs) and to the Run tab's Activity Log; warnings and errors also to its
/// Errors &amp; Warnings panel.</summary>
public sealed class ActivityLogService : IActivityLog
{
    public static ActivityLogService Instance { get; } = new();

    /// <summary>Raised (on the calling thread) with the level and the formatted line.</summary>
    public event Action<LogLevel, string>? LineAdded;

    public void Log(LogLevel level, string message)
    {
        var body = $"{level.Tag(),-8}  {message}";
        SessionLogService.Write(body);
        LineAdded?.Invoke(level, $"[{DateTime.Now:HH:mm:ss}]  {body}");
    }
}
