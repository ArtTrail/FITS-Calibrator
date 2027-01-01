using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Core.Pipeline;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>One Orbit session on the Run tab.</summary>
public sealed record OrbitSessionRow(string Id, string Name, string Folders, string Status, IBrush Brush, bool CanEnd);

/// <summary>Issue #35: sessions opened by other apps over Orbit (NINA's Live Calibration plugin). They use
/// the Data and Plate Solve tabs' setup as it is when they are opened, and never change it.</summary>
public partial class ProcessingViewModel
{
    private WatchSessions _sessions = null!;
    private OrbitHost _orbit = null!;

    public ObservableCollection<OrbitSessionRow> OrbitRows { get; } = new();
    [ObservableProperty] private bool _hasOrbitRows;

    private void InitOrbit()
    {
        _sessions = new WatchSessions((w, o) => Dispatcher.UIThread.InvokeAsync(() => SessionSetupFor(w, o)).GetTask(), _log)
        {
            IdleLimit = () => _cfg.OrbitIdleEnd ? TimeSpan.FromMinutes(_cfg.OrbitIdleMinutes) : null,
            ScheduleStop = () => _cfg.ScheduleStopLive is { } t && NextOccurrence(t) is { } at ? (t, at) : null,
            LogHeader = (title, o) => LogRunHeader(title, o),
        };
        _orbit = new OrbitHost(_sessions, _log, AppVersion.Version);
        _sessions.Changed += () => Dispatcher.UIThread.Post(RefreshOrbitRows);
        PropertyChanged += (_, e) => { if (e.PropertyName is nameof(ScheduleStopEnabled) or nameof(ScheduleStopTime)) ShareScheduleStop(); };
        ShareScheduleStop();
    }

    /// <summary>The sessions run on another thread: they read the Schedule Stop time from one string.</summary>
    private void ShareScheduleStop() =>
        _cfg.ScheduleStopLive = ScheduleStopEnabled && ParseClock(ScheduleStopTime) is not null ? ScheduleStopTime.Trim() : null;

    /// <summary>Starts or stops answering other apps, as Tools → Settings → Orbit says. Turned off while
    /// sessions are open, they end as if asked to: the frames they have are finished.</summary>
    public Task ApplyOrbitSettings()
    {
        if (_cfg.AllowOrbit) _sessions.Accept();
        else _sessions.EndAll("Orbit was turned off");
        return _orbit.ApplyAsync(_cfg.AllowOrbit, _cfg.AllowOrbitLan);
    }

    /// <summary>For Tools → Settings → Orbit (pairing).</summary>
    public OrbitHost Orbit => _orbit;

    /// <summary>The Run tab's End button, for a session whose app never ended it.</summary>
    [RelayCommand]
    private void EndOrbitSession(string id) => _sessions.End(id, "ended on the Run tab");

    private SessionSetup SessionSetupFor(string watch, string output)
    {
        var errors = SetupErrors(nothingToDo: true);
        // .fz frames with Calibration off aren't looked for here: those already in the folder are left alone, and a
        // new one is refused at its turn.
        if (IsMonitoring || IsArmed)
        {
            var mine = UseNightPlan ? EnabledPlanRows().Select(r => r.InputDir.Trim()) : [InputDir.Trim()];
            if (mine.FirstOrDefault(m => m.Length > 0 && WatchSessions.Overlap(m, watch)) is { } m)
                errors.Add($"Monitor on the Run tab is already watching {m}, so its frames would be calibrated twice. Stop it first.");
        }
        var o = BuildOptions();
        return new SessionSetup(o, errors.Select(e => e.TrimStart('•', ' ')).ToList(), DescribeSetup(o));
    }

    /// <summary>The setup in one line, for the app that asked.</summary>
    private static string DescribeSetup(PipelineOptions o)
    {
        var bits = new List<string>();
        if (o.CalEnabled)
        {
            var m = new List<string>();
            if (o.BiasPath is not null) m.Add("bias");
            if (o.DarkPath is not null) m.Add(o.ScaleDarks ? "scaled darks" : o.DarkLibrary ? "dark library" : "dark");
            if (o.FlatPath is not null) m.Add(o.FlatLibrary ? "flat library" : "flat");
            bits.Add("Calibrating with " + string.Join(", ", m));
        }
        if (o.PlateSolveEnabled) bits.Add("plate solving with " + o.Solvers.Primary);
        if (o.OutputCompression is { Type: not Core.Fits.FzType.None } fz) bits.Add($"{Core.Fits.FzOptions.Name(fz.Type)} output");
        var s = string.Join("; ", bits);
        return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..] + ".";
    }

    private void RefreshOrbitRows()
    {
        var rows = _sessions.List().Select(s =>
        {
            string With(string head) => s.Summary.Length > 0 ? $"{head} — {s.Summary}" : head;
            var (text, brush) = s.State switch
            {
                SessionState.Waiting => ("⏳ Waiting for the folder to appear", BrushHint),
                SessionState.Watching => (With("● Watching"), BrushAccent),
                SessionState.Finishing => (With("⚙ Finishing"), BrushAccent),
                SessionState.Stopped => (With("✗ Stopped: the masters don't match these lights (see Errors & Warnings)"), BrushErr),
                _ => (With($"✓ Ended ({s.Note})"), s.Failed > 0 ? BrushWarn : BrushOk),
            };
            return new OrbitSessionRow(s.Id, s.Name, $"{s.WatchFolder}  →  {s.OutputFolder}", text, brush, s.State is SessionState.Waiting or SessionState.Watching or SessionState.Stopped);
        }).Reverse().ToList();
        if (rows.SequenceEqual(OrbitRows)) return;
        OrbitRows.Clear();
        foreach (var r in rows) OrbitRows.Add(r);
        HasOrbitRows = rows.Count > 0;
    }

    private void ShutdownOrbit()
    {
        _sessions.Dispose();
        // Marks this app as not running in the shared Orbit file. Not waited for beyond a moment: a stale
        // entry does no harm (callers check that the process is alive).
        _orbit.ApplyAsync(false).Wait(TimeSpan.FromSeconds(2));
    }
}
