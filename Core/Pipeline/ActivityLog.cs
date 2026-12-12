namespace FitsCalibrator.Core.Pipeline;

/// <summary>Log levels, named like the Python versions' log columns.</summary>
public enum LogLevel { Info, Success, Detail, Warning, Error }

/// <summary>Where the pipeline reports what it is doing. The app routes this to the session log
/// and the Run tab's Activity Log / Errors &amp; Warnings panels.</summary>
public interface IActivityLog
{
    void Log(LogLevel level, string message);
}

/// <summary>Night plan: puts "[row name] " in front of every line one row's pipeline logs.</summary>
public sealed class PrefixedLog : IActivityLog
{
    private readonly IActivityLog _inner;
    private readonly string _prefix;
    public PrefixedLog(IActivityLog inner, string name) { _inner = inner; _prefix = "[" + name + "] "; }
    public void Log(LogLevel level, string message) => _inner.Log(level, _prefix + message);
}

public static class ActivityLogExtensions
{
    public static void Info(this IActivityLog l, string m) => l.Log(LogLevel.Info, m);
    public static void Success(this IActivityLog l, string m) => l.Log(LogLevel.Success, m);
    public static void Detail(this IActivityLog l, string m) => l.Log(LogLevel.Detail, m);
    public static void Warn(this IActivityLog l, string m) => l.Log(LogLevel.Warning, m);
    public static void Error(this IActivityLog l, string m) => l.Log(LogLevel.Error, m);

    public static string Tag(this LogLevel level) => level switch
    {
        LogLevel.Success => "SUCCESS",
        LogLevel.Detail => "  ·",
        LogLevel.Warning => "WARNING",
        LogLevel.Error => "ERROR",
        _ => "INFO",
    };
}
