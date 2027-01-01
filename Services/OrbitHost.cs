using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ArtTrail.Orbit;
using ArtTrail.Orbit.Contracts;
using FitsCalibrator.Core.Pipeline;

namespace FitsCalibrator.Services;

/// <summary>Issue #35: FITS Calibrator's side of Orbit (github.com/ArtTrail/Orbit, PROTOCOL.md): answers
/// calibration.startWatch, endSession and status from other ArtTrail apps on this PC and, if that is allowed
/// too, on paired computers. Off unless Tools → Settings → Orbit allows it.</summary>
public sealed class OrbitHost
{
    private readonly WatchSessions _sessions;
    private readonly IActivityLog _log;
    private readonly OrbitServer _server;
    private readonly object _gate = new();
    private Task _last = Task.CompletedTask;

    /// <param name="registry">The shared Orbit file; null = the real one (tests pass their own).</param>
    public OrbitHost(WatchSessions sessions, IActivityLog log, string version, OrbitRegistry? registry = null, OrbitLanOptions? lan = null)
    {
        _sessions = sessions;
        _log = log;
        _server = new OrbitServer(new OrbitAppInfo(Calibration.AppId, Calibration.AppName, version), registry, s => _log.Info(s), null, lan);
        _server.PairingEnded += (ok, who) => PairingEnded?.Invoke(ok, who);
        _server.Unpaired += EndSessionsOf;
        _server.Register(Calibration.StartWatch, Calibration.Version1, "Watch a folder and calibrate the frames that arrive in it, with FITS Calibrator's current setup.", async (call, ct) =>
        {
            var a = call.ArgsAs<StartWatchArgs>();
            if (!a.NewFramesOnly) throw new OrbitRefusal("FITS Calibrator can only watch for new frames (newFramesOnly must be true). Use its Batch for frames that are already there.", OrbitErrorCodes.BadArgs);
            try
            {
                var (id, summary, ignored) = await _sessions.StartAsync(a.Name, a.WatchFolder, a.OutputFolder, a.IncludeSubfolders, ct, call.PairedId);
                return new StartWatchResult { SessionId = id, Summary = summary, ExistingIgnored = ignored };
            }
            catch (SessionRefusedException ex) { throw new OrbitRefusal(ex.Message, ex.BadArgs ? OrbitErrorCodes.BadArgs : OrbitErrorCodes.Refused); }
        });
        _server.Register(Calibration.EndSession, Calibration.Version1, "End a watch session. Returns at once; the frames it has are finished first.", (call, _) =>
        {
            var a = call.ArgsAs<EndSessionArgs>();
            if (string.IsNullOrWhiteSpace(a.SessionId)) throw new OrbitRefusal("The request names no session.", OrbitErrorCodes.BadArgs);
            var (wasOpen, message) = _sessions.End(a.SessionId, "asked by " + (call.Caller?.Name ?? "the caller"));
            return Task.FromResult<object?>(new EndSessionResult { WasOpen = wasOpen, Message = message });
        });
        _server.Register(Calibration.Status, Calibration.Version1, "The open watch sessions and their counts.", (_, _) =>
        {
            var r = new StatusResult();
            foreach (var s in _sessions.List(includeEnded: false))
                r.Sessions.Add(new SessionStatus
                {
                    SessionId = s.Id, Name = s.Name, WatchFolder = s.WatchFolder, OutputFolder = s.OutputFolder, StartedUtc = s.StartedUtc,
                    Calibrated = s.Calibrated, Solved = s.Solved, Failed = s.Failed, Queued = s.Queued,
                    // The contract has three states; a folder that is waited for is being watched for.
                    State = s.State == SessionState.Waiting ? nameof(SessionState.Watching) : s.State.ToString(),
                });
            return Task.FromResult<object?>(r);
        });
    }

    public bool IsRunning => _server.IsRunning;
    public bool IsLanRunning => _server.IsLanRunning;
    public int LanPort => _server.LanPort;

    /// <summary>Pairing ended: true = the computer named was paired; false = too many wrong codes. Any thread.</summary>
    public event Action<bool, string>? PairingEnded;
    public (string Code, DateTime UntilUtc) OpenPairing() => _server.OpenPairing();
    public void ClosePairing() => _server.ClosePairing();
    /// <summary>Computers that may call this one (every ArtTrail app on it). Throws IOException if they can't be read.</summary>
    public IReadOnlyList<OrbitLanClient> Paired => _server.Lan.Clients;
    public void Unpair(string id) { _server.Lan.RemoveClient(id); EndSessionsOf(id); }
    private void EndSessionsOf(string id) => _sessions.EndFrom(id, "its computer is no longer paired");

    /// <summary>Starts or stops answering. Runs in the background (the shared Orbit file may be held for a
    /// moment) and never throws: a problem is logged, and the app works as usual without Orbit.</summary>
    public Task ApplyAsync(bool allow, bool allowLan = false)
    {
        lock (_gate) return _last = Then(_last, allow, allow && allowLan);

        async Task Then(Task before, bool on, bool lan)
        {
            await before.ConfigureAwait(false);
            await Task.Run(async () =>
            {
                try
                {
                    if (on) _server.Start();
                    else if (_server.IsRunning) await _server.DisposeAsync();
                }
                catch (Exception ex) { _log.Error($"Orbit could not be {(on ? "started" : "stopped")}: {ex.Message}"); }
                try
                {
                    if (lan) _server.StartLan();
                    else
                    {
                        await _server.StopLanAsync();
                        // The computers that opened these can't reach FITS Calibrator any more to end them.
                        _sessions.EndFrom(null, "connections from other computers were turned off");
                    }
                }
                catch (Exception ex) { _log.Error($"Orbit could not be {(lan ? "opened to" : "closed for")} other computers: {ex.Message}"); }
            }).ConfigureAwait(false);
        }
    }
}
