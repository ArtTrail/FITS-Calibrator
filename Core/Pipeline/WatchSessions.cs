using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FitsCalibrator.Core.Pipeline;

/// <summary>A request that is understood but can't be done, with a sentence for the user.</summary>
public sealed class SessionRefusedException(string message, bool badArgs = false) : Exception(message)
{
    /// <summary>The request itself is wrong (a missing or relative folder), not the setup.</summary>
    public bool BadArgs { get; } = badArgs;
}

/// <summary>The app's current calibration setup, as a session will use it. Errors: what Start would
/// refuse for (empty = fine). Summary: one line for the caller.</summary>
public sealed record SessionSetup(PipelineOptions Options, IReadOnlyList<string> Errors, string Summary);

public enum SessionState { Waiting, Watching, Finishing, Stopped, Ended }

/// <summary>One session as shown to the caller and on the Run tab.</summary>
public sealed record SessionInfo(
    string Id, string Name, string WatchFolder, string OutputFolder, DateTime StartedUtc, SessionState State,
    int Calibrated, int Solved, int Failed, int Skipped, int Queued, string Note, string Summary);

/// <summary>Issue #35: folders watched because another app (NINA, over Orbit) asked for it, each with
/// the masters and options set in the app when it was opened. Independent of the Run tab's Monitor and
/// Batch, except that frames are still processed one at a time.
///
/// A session processes only the frames that arrive after it was opened: the watched folder is usually a
/// target's top folder, which also holds earlier nights. It ends when asked to; with <see cref="IdleLimit"/>
/// set, also after a time with no new frames or at Schedule Stop. The frames it already has are finished first.</summary>
public sealed class WatchSessions : IDisposable
{
    private sealed class Session
    {
        public required string Id, Name, Watch, Output;
        public required PipelineOptions Options;
        /// <summary>The master files as they were when it was opened (see MastersMark).</summary>
        public required string Masters;
        public required CalibrationPipeline Pipe;
        public required IActivityLog Log;
        public DateTime StartedUtc, SinceUtc, EndAskedUtc, NextRescanUtc;
        public SessionState State;
        public string Note = "";
        public bool WatcherOn;
        /// <summary>The paired computer that asked for it last; null = an app on this one.</summary>
        public string? From;
        /// <summary>FITS files that were there when it was opened, and are not its own.</summary>
        public int Ignored;
        /// <summary>Finish the frames it has, but take no more (a newer session has the folder).</summary>
        public bool TakesNoMore;
        public string? StopText;
        public DateTime? StopAt;
        public bool Open => State is SessionState.Waiting or SessionState.Watching;
    }

    private readonly IActivityLog _log;
    private readonly Func<string, string, Task<SessionSetup>> _setup;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly object _gate = new();
    private readonly List<Session> _sessions = new();
    private readonly CancellationTokenSource _stop = new();
    private CalibrationPipeline? _hub;
    private PipelineOptions? _hubOptions;
    private string _hubMasters = "";
    private bool _refusing;
    /// <summary>The session being opened, while its masters are loaded.</summary>
    private (string Name, string Folder)? _opening;
    /// <summary>Pairings that have ended. A new pairing has a new id.</summary>
    private readonly HashSet<string> _unpaired = new();
    private DateTime _hubUsedUtc;
    private readonly Task _loop;

    /// <summary>Null (the default): sessions end only when asked to. Set: a session whose frames stop coming ends
    /// after this long, counted from its last frame, so one opened well before dark isn't ended while it waits
    /// for the first; and <see cref="NoFrameLimit"/> and <see cref="ScheduleStop"/> apply too.</summary>
    public Func<TimeSpan?> IdleLimit { get; set; } = () => null;
    /// <summary>With <see cref="IdleLimit"/>: a session that never got a frame ends after this long.</summary>
    public TimeSpan NoFrameLimit { get; set; } = TimeSpan.FromHours(12);
    /// <summary>Schedule Stop: its text ("06:00") and the next time it falls, or null when it is off.</summary>
    public Func<(string Text, DateTime At)?> ScheduleStop { get; set; } = () => null;
    /// <summary>Writes the run's setup to the log when a session opens.</summary>
    public Action<string, PipelineOptions>? LogHeader { get; set; }

    /// <summary>After End, how long to keep looking for a frame the camera program is still saving.</summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>How often the folder is listed as well as watched: a watch on a network folder can miss
    /// files or die when the connection drops.</summary>
    public TimeSpan Rescan { get; set; } = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan KeepMasters = TimeSpan.FromMinutes(10);
    private const int EndedShown = 10;

    /// <summary>Raised (on any thread) when a session opens, changes state or its counts change.</summary>
    public event Action? Changed;

    /// <param name="setup">Reads the app's current setup for a watch and an output folder.</param>
    public WatchSessions(Func<string, string, Task<SessionSetup>> setup, IActivityLog log)
    {
        _setup = setup;
        _log = log;
        _loop = Task.Run(LoopAsync);
    }

    public bool AnyOpen { get { lock (_gate) return _sessions.Any(s => s.State != SessionState.Ended && s.State != SessionState.Stopped); } }

    public IReadOnlyList<SessionInfo> List(bool includeEnded = true)
    {
        lock (_gate) return _sessions.Where(s => includeEnded || s.State != SessionState.Ended).Select(Info).ToList();
    }

    /// <summary>The folders sessions watch, also one that is just being opened: Monitor must not start on these.</summary>
    public IReadOnlyList<(string Name, string Folder)> Watched()
    {
        lock (_gate)
        {
            var l = _sessions.Where(s => s.State != SessionState.Ended && s.State != SessionState.Stopped).Select(s => (s.Name, s.Watch)).ToList();
            if (_opening is { } o) l.Add(o);
            return l;
        }
    }

    private static SessionInfo Info(Session s)
    {
        var (cal, solved, failed, pending) = s.Pipe.Progress();
        return new SessionInfo(s.Id, s.Name, s.Watch, s.Output, s.StartedUtc, s.State, cal, solved, failed, s.Pipe.Skipped, pending, s.Note, s.Pipe.Summary());
    }

    /// <summary>Opens a session, or returns the one already open on the same two folders. Throws
    /// <see cref="SessionRefusedException"/> with the reason when it can't. <paramref name="ct"/> is
    /// checked before the session is opened: a caller that has stopped waiting leaves nothing running.
    /// <paramref name="from"/>: the paired computer that asks; null = an app on this one. Ignored: how many
    /// FITS files were in the folder when the session was opened.</summary>
    public async Task<(string Id, string Summary, int Ignored)> StartAsync(string name, string watchFolder, string outputFolder, bool includeSubfolders, CancellationToken ct, string? from = null)
    {
        var watch = CleanFolder(watchFolder, "watch folder");
        var output = CleanFolder(outputFolder, "output folder");
        name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(watch) is { Length: > 0 } n ? n : watch : name.Trim();

        await _startGate.WaitAsync(ct);
        try
        {
            Session? open;
            lock (_gate)
            {
                RefuseIfGone(from, ct);
                open = _sessions.FirstOrDefault(s => s.Open && Same(s, watch, output) && s.Options.IncludeSubfolders == includeSubfolders);
                if (_sessions.FirstOrDefault(s => s.Open && s != open && Overlap(s.Watch, watch)) is { } other)
                    throw new SessionRefusedException($"The session '{other.Name}' is already watching {other.Watch} (output {other.Output}), so frames would be calibrated twice. End it first.");
                _opening = (name, watch);     // before the setup is read, which refuses if Monitor is on this folder
            }

            var setup = await _setup(watch, output);
            if (setup.Errors.Count > 0 && open is null) throw new SessionRefusedException(string.Join(" ", setup.Errors));
            var options = setup.Options with { InputDir = "", OutputDir = "", IncludeSubfolders = includeSubfolders };
            var masters = await Task.Run(() => MastersMark(options));

            // Already open: the same session. But one left open (NINA was closed before its End) may be from
            // another night: if the setup or the master files have changed since, a new one takes its place.
            if (open is not null)
                lock (_gate)
                {
                    RefuseIfGone(from, ct);
                    if (open.Open && (setup.Errors.Count > 0 || (open.Options == options && open.Masters == masters)))
                    {
                        open.From = from;
                        open.SinceUtc = DateTime.UtcNow;     // so it isn't ended as idle at this very moment
                        return (open.Id, $"This session was already open ({open.Name}).", open.Ignored);
                    }
                }
            if (setup.Errors.Count > 0) throw new SessionRefusedException(string.Join(" ", setup.Errors));

            // Asked to start again while the last session on these folders is finishing (the same target
            // twice in a row): carry on with it, so no frame falls between the two.
            Session? finishing;
            List<Session> older;
            lock (_gate)
            {
                RefuseIfGone(from, ct);
                finishing = _sessions.FirstOrDefault(s => s.State == SessionState.Finishing && !s.TakesNoMore && Same(s, watch, output));
                // Not one that has left part of its folder to another session: it would go on ignoring that part.
                if (finishing is not null && (finishing.Options != options || finishing.Masters != masters || finishing.Pipe.HasLeft)) finishing = null;
                if (finishing is not null)
                {
                    finishing.State = finishing.WatcherOn ? SessionState.Watching : SessionState.Waiting;
                    finishing.Note = ""; finishing.From = from; finishing.EndAskedUtc = default;
                    finishing.SinceUtc = DateTime.UtcNow;
                    finishing.StopText = null; finishing.StopAt = null;
                }
                older = _sessions.Where(s => (s.State == SessionState.Finishing || (s == open && s.Open)) && Overlap(s.Watch, watch)).ToList();
            }
            if (finishing is not null)
            {
                finishing.Log.Info("Orbit session carries on: it was asked to start again before it had finished.");
                Changed?.Invoke();
                return (finishing.Id, setup.Summary, finishing.Ignored);
            }

            // What is there now is not this session's: earlier nights, or frames of an earlier session.
            // After that an older session here (its setup was different) takes all it can see, so each frame in this
            // list has been offered to it. The other way round, one saved in between would be nobody's.
            var existing = await Task.Run(() =>
            {
                var there = CheckFolders(watch, output, includeSubfolders);
                foreach (var x in older) x.Pipe.PickUpNew();
                return there;
            });

            var hub = await HubAsync(options with { IncludeSubfolders = true }, masters);
            ct.ThrowIfCancellationRequested();

            var log = new PrefixedLog(_log, name);
            var pipe = hub.ForFolder(watch, output, log, includeSubfolders, ownRun: true);
            pipe.Ignore(existing ?? []);
            var now = DateTime.UtcNow;
            var s = new Session
            {
                Id = "S" + Guid.NewGuid().ToString("N")[..8], Name = name, Watch = watch, Output = output, Options = options, Masters = masters, From = from, Ignored = existing?.Count ?? 0,
                Pipe = pipe, Log = log, StartedUtc = now, SinceUtc = now,     // listed again at once: a frame may have come since the listing above
                State = existing is null ? SessionState.Waiting : SessionState.Watching,
            };
            // From here each new frame goes to this session, and what the older ones have taken stays theirs.
            foreach (var x in older) x.Pipe.LeaveTo(watch, pipe);
            void GiveBack() { pipe.Dispose(); foreach (var x in older) x.Pipe.TakeBack(pipe); }
            if (existing is not null) Watch(s);
            pipe.CountersChanged += (_, _) => Changed?.Invoke();
            pipe.StopRequested += reason =>
            {
                lock (_gate) { if (s.State == SessionState.Ended) return; s.State = SessionState.Stopped; s.Note = reason.TrimStart('✗', ' '); s.SinceUtc = DateTime.UtcNow; }
                Changed?.Invoke();
            };
            bool replaced = false;
            lock (_gate)
            {
                try { RefuseIfGone(from, ct); } catch { GiveBack(); throw; }
                if (open is { Open: true })
                {
                    open.State = SessionState.Finishing; open.EndAskedUtc = DateTime.UtcNow; open.Note = "started again with changed settings or masters";
                    replaced = true;
                }
                foreach (var x in older.Where(x => Within(x.Watch, watch))) { x.TakesNoMore = true; x.Pipe.StopWatching(); }
                // A stopped session (masters didn't match) on these folders is replaced by this one.
                foreach (var old in _sessions.Where(x => x.State == SessionState.Stopped && Same(x, watch, output)))
                { old.State = SessionState.Ended; old.Pipe.Cancel(); }
                _sessions.Add(s);
                foreach (var old in _sessions.Where(x => x.State == SessionState.Ended).Reverse().Skip(EndedShown).ToList()) _sessions.Remove(old);
            }
            if (replaced) open!.Log.Info($"Orbit session ending ({open.Note}): the frames it has are finished first.");
            LogHeader?.Invoke($"Orbit session STARTED [{name}]", options with { InputDir = watch, OutputDir = output });
            if (existing is null) log.Info($"Waiting for the folder to appear: {watch}");
            else if (existing.Count > 0) log.Info($"{existing.Count} FITS file{(existing.Count == 1 ? " is" : "s are")} already in the folder and left alone: a session processes the frames that arrive from now on.");
            Changed?.Invoke();
            return (s.Id, setup.Summary, s.Ignored);
        }
        finally { lock (_gate) _opening = null; _startGate.Release(); }
    }

    /// <summary>Watches the folder. Some network shares can't report changes: then it is only listed now and then.</summary>
    private void Watch(Session s)
    {
        try { s.Pipe.StartWatching(); }
        catch (Exception ex)
        {
            s.Pipe.StopWatching();
            s.Log.Warn($"The folder can't be watched for changes ({ex.Message}). It is looked through every {Rescan.TotalSeconds:0} seconds instead.");
        }
        s.WatcherOn = true;
    }

    /// <summary>Ends a session. Returns at once; the frames it has are finished first.</summary>
    public (bool WasOpen, string Message) End(string id, string why = "asked to end") => End(id, why, null);

    /// <param name="still">Checked again at the moment of ending: a session that was just asked for again
    /// must not be ended for having been idle.</param>
    private (bool WasOpen, string Message) End(string id, string why, Func<Session, bool>? still)
    {
        Session? s;
        SessionState was;
        lock (_gate)
        {
            s = _sessions.FirstOrDefault(x => x.Id == id);
            if (s is null) return (false, "No such session is open.");
            if (still is not null && !(s.Open && still(s))) return (true, "");
            was = s.State;
            if (was == SessionState.Ended) return (false, $"The session had already ended ({s.Note}).");
            if (was == SessionState.Finishing) return (true, "The session is already finishing.");
            if (was != SessionState.Stopped)
            {
                s.State = SessionState.Finishing;
                s.EndAskedUtc = DateTime.UtcNow;
                s.NextRescanUtc = default;
                s.Note = why;
            }
        }
        if (was == SessionState.Stopped)
        {
            var note = s.Note;
            Close(s, SessionState.Stopped);
            return (true, $"The session had stopped: {note}. {s.Pipe.Summary()}.");
        }
        s.Log.Info($"Orbit session ending ({why}): the frames it has are finished first.");
        Changed?.Invoke();
        int queued = s.Pipe.Progress().Pending;
        return (true, "The session is ending" + (queued > 0 ? $"; {queued} frame{(queued == 1 ? "" : "s")} still to finish." : "."));
    }

    /// <summary>Checked again wherever a session is handed out: loading masters can take minutes, and nobody could end
    /// a session of a computer that was unpaired, or whose connection was closed, meanwhile.</summary>
    private void RefuseIfGone(string? from, CancellationToken ct)
    {
        RefuseIfOff();
        ct.ThrowIfCancellationRequested();
        if (from is not null && _unpaired.Contains(from)) throw new SessionRefusedException("This computer is no longer paired.");
    }

    private void RefuseIfOff() { if (_refusing) throw new SessionRefusedException("FITS Calibrator is no longer taking Orbit sessions."); }

    /// <summary>Takes sessions again after <see cref="EndAll"/>.</summary>
    public void Accept() { lock (_gate) _refusing = false; }

    /// <summary>Ends every session and refuses new ones, also one that is being opened at this moment.</summary>
    public void EndAll(string why)
    {
        List<string> ids;
        lock (_gate) _refusing = true;
        lock (_gate) ids = _sessions.Where(s => s.Open || s.State == SessionState.Stopped).Select(s => s.Id).ToList();
        foreach (var id in ids) End(id, why);
    }

    /// <summary>Ends the sessions of a computer that is no longer paired (null = of all other computers, when they are
    /// no longer answered): they can't end them themselves.</summary>
    public void EndFrom(string? pairing, string why)
    {
        List<string> ids;
        lock (_gate)
        {
            if (pairing is not null) _unpaired.Add(pairing);
            ids = _sessions.Where(s => (s.Open || s.State == SessionState.Stopped) && s.From is { } f && (pairing is null || f == pairing)).Select(s => s.Id).ToList();
        }
        foreach (var id in ids) End(id, why);
    }

    /// <param name="expected">Closed only if it is still in this state: it may have been started again.</param>
    private void Close(Session s, SessionState? expected = null)
    {
        lock (_gate)
        {
            if (s.State == SessionState.Ended || (expected is { } e && s.State != e)) return;
            s.State = SessionState.Ended;
        }
        s.Pipe.Cancel();
        s.Pipe.GiveUpMissing();
        s.Log.Info($"Orbit session ENDED ({s.Note}): {s.Pipe.Summary()}");
        Changed?.Invoke();
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(Tick, _stop.Token); } catch (OperationCanceledException) { return; }
            List<Session> all;
            lock (_gate) all = _sessions.Where(s => s.State != SessionState.Ended).ToList();
            foreach (var s in all)
            {
                try { Step(s); }
                catch (Exception ex) { s.Log.Warn($"Orbit session: {ex.Message}"); }
            }
            lock (_gate)
                if (_hub is not null && DateTime.UtcNow - _hubUsedUtc > KeepMasters && _sessions.All(s => s.State == SessionState.Ended))
                { _hub = null; _hubOptions = null; }     // free the masters
        }
    }

    private void Step(Session s)
    {
        var now = DateTime.UtcNow;
        if (s.State == SessionState.Stopped)
        {
            // End was asked before it stopped (on one of its last frames): nobody will ask again.
            if (s.EndAskedUtc != default || (IdleLimit() is { } shown && now - s.SinceUtc > shown)) Close(s, SessionState.Stopped);
            return;
        }
        if (!s.WatcherOn && !s.TakesNoMore && Directory.Exists(s.Watch))
        {
            Watch(s);
            s.NextRescanUtc = default;
            lock (_gate) if (s.State == SessionState.Waiting) s.State = SessionState.Watching;
            s.Log.Info("The folder has appeared — watching it now.");
            Changed?.Invoke();
        }
        if (s.WatcherOn && !s.TakesNoMore && now >= s.NextRescanUtc)
        {
            s.NextRescanUtc = now + (s.State == SessionState.Finishing && Rescan > Grace / 4 ? Grace / 4 : Rescan);
            s.Pipe.PickUpNew();
        }

        var last = s.Pipe.LastArrivalUtc;
        bool busy = s.Pipe.Progress().Pending > 0;
        if (s.State == SessionState.Finishing)
        {
            var quietSince = last is { } l && l > s.EndAskedUtc ? l : s.EndAskedUtc;
            // Longer for frames whose file went away: a share that dropped, or a folder being renamed.
            if (!busy && (s.TakesNoMore || now - quietSince > (s.Pipe.Missing > 0 ? Grace * 5 : Grace))) Close(s, SessionState.Finishing);
            return;
        }

        // The safety net, if the user wants one: End may never come (sequence aborted, clouds, crash).
        if (IdleLimit() is not { } limit) { s.StopText = null; s.StopAt = null; return; }
        if (ScheduleStop() is { } stop)
        {
            // As for Monitor: the time is worked out again only when its text changes, or it would roll
            // over to tomorrow the moment it is reached.
            if (stop.Text != s.StopText) { s.StopText = stop.Text; s.StopAt = stop.At; }
            if (DateTime.Now >= s.StopAt) { End(s.Id, "Schedule Stop"); return; }
        }
        else { s.StopText = null; s.StopAt = null; }
        if (busy) return;
        if (last is { } at)
        {
            bool Idle(Session x) => now - (at > x.SinceUtc ? at : x.SinceUtc) > limit;
            if (Idle(s)) End(s.Id, $"no new frames for {limit.TotalMinutes:0} minutes", Idle);
        }
        else if (now - s.SinceUtc > NoFrameLimit) End(s.Id, $"no frames in {NoFrameLimit.TotalHours:0} hours", x => now - x.SinceUtc > NoFrameLimit);
    }

    /// <summary>The pipeline holding the masters. Sessions with the same setup share one; it is kept for a
    /// while, so a caller that gave up while big raw-frame masters were being combined can ask again.</summary>
    private async Task<CalibrationPipeline> HubAsync(PipelineOptions options, string masters)
    {
        lock (_gate)
            if (_hub is not null && _hubOptions == options && _hubMasters == masters) { _hubUsedUtc = DateTime.UtcNow; return _hub; }
        var errors = new ErrorCapture(_log);
        var hub = new CalibrationPipeline(options, errors);
        if (!await Task.Run(hub.BuildMasters))
            throw new SessionRefusedException(errors.First ?? "A calibration master could not be loaded.");
        lock (_gate) { _hub = hub; _hubOptions = options; _hubMasters = masters; _hubUsedUtc = DateTime.UtcNow; }
        return hub;
    }

    /// <summary>Changes when a master file, or anything in a library or raw frame folder, is replaced, added
    /// or removed, so a session never uses masters loaded before that.</summary>
    private static string MastersMark(PipelineOptions o)
    {
        var bits = new List<string>();
        foreach (var p in new[] { o.BiasPath, o.DarkPath, o.FlatPath, o.DarkFlatPath })
        {
            if (p is null) continue;
            try
            {
                var files = Directory.Exists(p) ? new DirectoryInfo(p).EnumerateFiles("*", SearchOption.AllDirectories) : [new FileInfo(p)];
                bits.AddRange(files.Where(f => CalibrationPipeline.IsFits(f.Name)).Select(f => $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}").Order(StringComparer.Ordinal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { bits.Add(p + "|" + Guid.NewGuid()); /* missing: loading it gives the reason */ }
        }
        return string.Join("\n", bits);
    }

    private sealed class ErrorCapture(IActivityLog inner) : IActivityLog
    {
        public string? First;
        public void Log(LogLevel level, string message)
        {
            if (level == LogLevel.Error) First ??= message;
            inner.Log(level, message);
        }
    }

    /// <summary>Checks that both folders can be used from this PC. Returns the FITS files already in the
    /// watch folder, or null when it doesn't exist yet (it is waited for).</summary>
    private static List<FileInfo>? CheckFolders(string watch, string output, bool includeSubfolders)
    {
        try
        {
            Directory.CreateDirectory(output);
            var probe = Path.Combine(output, $".fitscalibrator_{Guid.NewGuid():N}.tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception ex) { throw new SessionRefusedException($"Can't write to the output folder {output}: {ex.Message}"); }

        if (!Directory.Exists(watch))
        {
            var root = Path.GetPathRoot(watch);
            if (!Directory.Exists(root)) throw new SessionRefusedException($"Can't open {watch}: {root} can't be reached from this PC.");
            return null;
        }
        // Not IgnoreInaccessible: a subfolder that can't be listed now would look full of new frames later.
        try
        {
            return new DirectoryInfo(watch).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = includeSubfolders, IgnoreInaccessible = false })
                            .Where(f => CalibrationPipeline.IsFits(f.Name)).ToList();
        }
        catch (Exception ex) { throw new SessionRefusedException($"Can't open {watch}: {ex.Message}"); }
    }

    private static string CleanFolder(string? path, string what)
    {
        var p = (path ?? "").Trim();
        if (p.Length == 0) throw new SessionRefusedException($"The {what} is empty.", badArgs: true);
        if (!Path.IsPathFullyQualified(p)) throw new SessionRefusedException($"The {what} must be a full path: {p}", badArgs: true);
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)); }
        catch (Exception ex) { throw new SessionRefusedException($"The {what} is not a valid path ({p}): {ex.Message}", badArgs: true); }
    }

    private static bool Same(Session s, string watch, string output) => SamePath(s.Watch, watch) && SamePath(s.Output, output);

    private static StringComparison PathCase => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    private static bool SamePath(string a, string b) => string.Equals(a, b, PathCase);

    /// <summary>True when <paramref name="folder"/> is <paramref name="top"/> or inside it.</summary>
    private static bool Within(string folder, string top) => CalibrationPipeline.IsWithin(folder, top);

    /// <summary>True when the two folders are the same, or one is inside the other.</summary>
    public static bool Overlap(string a, string b)
    {
        try { a = Path.GetFullPath(a); b = Path.GetFullPath(b); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
        return Within(a, b) || Within(b, a);
    }

    /// <summary>Stops every session at once (the app is closing). A frame in progress finishes.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        List<Session> open;
        lock (_gate) _refusing = true;
        lock (_gate) open = _sessions.Where(s => s.State != SessionState.Ended).ToList();
        foreach (var s in open) { s.Note = "FITS Calibrator was closed"; Close(s); }
    }
}
