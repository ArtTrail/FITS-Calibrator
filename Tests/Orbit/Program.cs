// Issue #35 test: watch sessions, asked for through the real Orbit client and server on this PC. Frames are
// copies of real lights; the masters are only read. The Orbit file is in scratch, never the user's.
// Usage: OrbitTest <scratchDir> <folder with 3 V lights> <master bias> <master dark> <V master flat>
using ArtTrail.Orbit;
using ArtTrail.Orbit.Contracts;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Fits;
using FitsCalibrator.Core.Pipeline;
using FitsCalibrator.Services;

string root = Path.GetFullPath(args[0]);
var lights = Directory.GetFiles(args[1], "*.fits").OrderBy(f => f).Take(3).ToList();
int fails = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; }
if (Directory.Exists(root)) Directory.Delete(root, true);
string Dir(params string[] p) => Directory.CreateDirectory(Path.Combine(new[] { root }.Concat(p).ToArray())).FullName;
void Drop(int light, string dir, string name, string? filter = null, string? type = null)
{
    Directory.CreateDirectory(dir);
    var tmp = Path.Combine(dir, name + ".tmp");
    File.Copy(lights[light], tmp);
    if (filter is not null || type is not null)
        FitsFile.UpdatePrimaryHeader(tmp, c => { void Set(string k, string v) { c.RemoveAll(x => x.StartsWith(k.PadRight(8) + "=")); c.AddRange(FitsCard.String(k, v, "")); }
                                                 if (filter is not null) Set("FILTER", filter); if (type is not null) Set("IMAGETYP", type); });
    File.Move(tmp, Path.Combine(dir, name + ".fits"));
}
async Task<bool> Until(Func<bool> c, double seconds = 20) { var end = DateTime.UtcNow.AddSeconds(seconds); while (!c()) { if (DateTime.UtcNow > end) return false; await Task.Delay(50); } return true; }

CalibrationPipeline.StabilityInterval = TimeSpan.FromMilliseconds(100);
var log = new CaptureLog();
var good = new PipelineOptions { InputDir = "x", OutputDir = "x", CalEnabled = true, UseMasterFiles = true, BiasPath = args[2], DarkPath = args[3], ScaleDarks = true, FlatPath = args[4] };
var current = good; var errors = new List<string>(); int setupDelay = 0;
var sessions = new WatchSessions(async (w, o) => { await Task.Delay(setupDelay); return new SessionSetup(current, errors, "Calibrating with the test masters."); }, log)
{ Tick = TimeSpan.FromMilliseconds(100), Grace = TimeSpan.FromSeconds(1.5), Rescan = TimeSpan.FromMilliseconds(500) };
var reg = new OrbitRegistry(Dir("orbit"));
int udp = 20000 + Random.Shared.Next(20000);     // loopback only: nothing is open to the network
var lan = new OrbitLanOptions { Listen = System.Net.IPAddress.Loopback, DiscoveryPort = udp, FirstPort = udp + 1 };
var host = new OrbitHost(sessions, log, "3.2.0", reg, lan);
var self = new OrbitAppInfo("Test", "Test caller", "1.0");
async Task<OrbitPeer> Connect(double timeout = 30) => await new OrbitClient(self, reg, TimeSpan.FromSeconds(timeout)).ConnectLocalAsync(Calibration.AppId, Calibration.AppName, false, TimeSpan.FromSeconds(1), default);
async Task<OrbitException?> Fails(Func<Task> a) { try { await a(); return null; } catch (OrbitException ex) { return ex; } }

Check((await Fails(async () => await Connect()))?.Failure == OrbitFailure.NotRunning, "off: the caller is told FITS Calibrator isn't running on Orbit");
await host.ApplyAsync(true);
var peer = await Connect();
Check(peer.Supports(Calibration.StartWatch, 1) && peer.Supports(Calibration.EndSession, 1) && peer.Supports(Calibration.Status, 1), "on: the three capabilities are offered");
Task<StartWatchResult> Start(string name, string watch, string output, OrbitPeer? p = null) => (p ?? peer).CallAsync<StartWatchResult>(Calibration.StartWatch, 1, new StartWatchArgs { Name = name, WatchFolder = watch, OutputFolder = output }, default);
Task<EndSessionResult> End(string id) => peer.CallAsync<EndSessionResult>(Calibration.EndSession, 1, new EndSessionArgs { SessionId = id }, default);
async Task<SessionStatus?> Status(string id) => (await peer.CallAsync<StatusResult>(Calibration.Status, 1, new { }, default)).Sessions.FirstOrDefault(s => s.SessionId == id);
SessionInfo Get(string id) => sessions.List().First(s => s.Id == id);

// 1. Refusals
Check((await Fails(() => Start("x", "relative", Dir("o0"))))?.ErrorCode == OrbitErrorCodes.BadArgs, "refused: a relative watch folder");
var noDrive = "ABCDEFGHIJKLMNOPQRSTUVWXYZ".First(c => !Directory.Exists($@"{c}:\")) + @":\NINA\M 15";
var e1 = await Fails(() => Start("x", noDrive, Dir("o0")));
Check(e1?.ErrorCode == OrbitErrorCodes.Refused && e1.Message.Contains("can't be reached"), "refused: a drive this PC doesn't have: " + e1?.Message);
current = good with { FlatPath = Path.Combine(root, "gone.fits") };
var e2 = await Fails(() => Start("x", Dir("w0"), Dir("o0")));
Check(e2?.ErrorCode == OrbitErrorCodes.Refused && e2.Message.Contains("gone.fits"), "refused: a missing master, named: " + e2?.Message);
current = good; errors.Add("ASTAP is not set up.");
Check((await Fails(() => Start("x", Dir("w0"), Dir("o0"))))?.Message.Contains("ASTAP is not set up") == true, "refused: what Start would refuse for");
errors.Clear();
Check((await Fails(() => peer.CallAsync<StartWatchResult>(Calibration.StartWatch, 1, new StartWatchArgs { Name = "x", WatchFolder = Dir("w0"), OutputFolder = Dir("o0"), NewFramesOnly = false }, default)))?.ErrorCode == OrbitErrorCodes.BadArgs, "refused: a session that isn't for new frames only");
Check(sessions.List().Count == 0, "refused requests leave no session");

// 2. A target's top folder with an earlier night in it (NINA's folders)
string w = Dir("NINA", "V1298 Tau"), o = Path.Combine(root, "cal", "V1298 Tau"), cal = Path.Combine(o, "Calibrated");
Drop(0, Path.Combine(w, "2026-12-19", "LIGHT", "V"), "old");
var s1 = await Start("V1298 Tau", w, o);
var again = await Start("V1298 Tau", w.ToUpperInvariant() + "\\", o);
Check(s1.ExistingIgnored == 1 && again.ExistingIgnored == 1, "the reply says how many frames were there and are ignored");
Check(again.SessionId == s1.SessionId && again.Summary.Contains("already open"), "start twice: the same session, and it says so");
var night = Path.Combine(w, "2026-12-20", "LIGHT", "V");
Drop(1, night, "new1"); Drop(2, Path.Combine(w, "2026-12-20", "FLAT"), "flat1", type: "FLAT");
Check(await Until(() => Get(s1.SessionId) is { Calibrated: 1, Skipped: 1, Queued: 0 }), "a new light is calibrated, a new flat is skipped");
Check(File.Exists(Path.Combine(cal, "new1_CAL.fits")) && Directory.GetFiles(cal).Length == 1, "the earlier night's frame is left alone");
var px = FitsFile.ReadImageDouble(Path.Combine(cal, "new1_CAL.fits"), out _);
var bias = MasterFrame.Load(args[2]); var dark = MasterFrame.Load(args[3]); var li = FrameInfo.Read(lights[1]);
var (want, _, _, _) = CalibrationEngine.CalibrateLight(lights[1], null, null, MasterFrame.Load(args[4]), new ScaledDark {
    Bias = bias, Dark = dark, BiasExposure = FrameInfo.FromMaster(bias).Exposure ?? 0, DarkExposure = FrameInfo.FromMaster(dark).Exposure!.Value, TargetExposure = li.Exposure!.Value });
bool same = px.Length == want.Length; for (int i = 0; same && i < want.Length; i++) same = (float)px[i] == want[i];
Check(same, "its pixels are identical to a direct calibration with the same masters");

// 3. A second session beside it: R lights don't match the V flat. It stops alone.
string w2 = Path.Combine(root, "NINA", "TOI-3714");
var s2 = await Start("TOI-3714", w2, Path.Combine(root, "cal", "TOI-3714"));
Check(Get(s2.SessionId).State == SessionState.Waiting && (await Status(s2.SessionId))?.State == "Watching", "a folder that doesn't exist yet is waited for");
Drop(0, Path.Combine(w2, "2026-12-20", "LIGHT", "R"), "r1", filter: "R");
Check(await Until(() => Get(s2.SessionId).State == SessionState.Stopped) && (await Status(s2.SessionId))?.State == "Stopped", "masters that don't match stop that session");
Check(!Directory.Exists(Path.Combine(root, "cal", "TOI-3714", "Calibrated")) && Get(s1.SessionId).State == SessionState.Watching, "nothing was written for it, and the other session carries on");
var r2 = await End(s2.SessionId);
Check(r2.WasOpen && r2.Message.Contains("don't match"), "End on it says why: " + r2.Message);

// 4. End: a frame still being saved is not lost; the session can be started again meanwhile
var t0 = DateTime.UtcNow; var r1 = await End(s1.SessionId);
Check(r1.WasOpen && (DateTime.UtcNow - t0).TotalSeconds < 1, "End answers at once");
await Task.Delay(500); Drop(2, night, "late");
var back = await Start("V1298 Tau", w, o);
Check(back.SessionId == s1.SessionId && Get(s1.SessionId).State == SessionState.Watching, "started again while finishing: the same session carries on");
Drop(0, night, "new2");
Check(await Until(() => Get(s1.SessionId).Calibrated == 3), "frames from both sides of the gap are calibrated");
await End(s1.SessionId); await Task.Delay(500); Drop(1, night, "last");
Check(await Until(() => Get(s1.SessionId).State == SessionState.Ended) && File.Exists(Path.Combine(cal, "last_CAL.fits")), "a frame saved just after End is calibrated before the session closes");
Check(log.Has("[V1298 Tau] Orbit session ENDED (asked by Test caller): 4 calibrated · 1 calibration frame skipped"), "the log has the summary");
Check(!(await End(s1.SessionId)).WasOpen && await Status(s1.SessionId) is null, "ended: End says it wasn't open, status no longer lists it");
var s3 = await Start("V1298 Tau", w, o);
Drop(0, night, "third");
Check(s3.SessionId != s1.SessionId && await Until(() => Get(s3.SessionId).Calibrated == 1) && Directory.GetFiles(cal).Length == 5, "a later session on the folder does only its own frame");

// 5. Without the safety net a session ends only when asked; with it, by itself
sessions.NoFrameLimit = TimeSpan.FromSeconds(0.5); sessions.ScheduleStop = () => ("06:00", DateTime.Now.AddSeconds(-1));
await Task.Delay(2500);
Check(Get(s3.SessionId).State == SessionState.Watching, "no safety net (the default): no frames and Schedule Stop don't end a session");
sessions.NoFrameLimit = TimeSpan.FromHours(12); sessions.ScheduleStop = () => null;
sessions.IdleLimit = () => TimeSpan.FromSeconds(1.5);
Check(await Until(() => Get(s3.SessionId).State == SessionState.Ended) && Get(s3.SessionId).Note.Contains("no new frames"), "no new frames: the session ends itself");
var s4 = await Start("quiet", Dir("NINA", "quiet"), Path.Combine(root, "cal", "quiet"));
await Task.Delay(3000);
Check(Get(s4.SessionId).State == SessionState.Watching, "a session waiting for its first frame isn't ended by the idle time");
sessions.IdleLimit = () => TimeSpan.FromMinutes(60);     // Schedule Stop belongs to the safety net
sessions.ScheduleStop = () => ("06:00", DateTime.Now.AddSeconds(1));      // a clock that is always a second ahead, as after a roll-over
Check(await Until(() => Get(s4.SessionId).State == SessionState.Ended, 8) && Get(s4.SessionId).Note == "Schedule Stop", "Schedule Stop ends it");
sessions.ScheduleStop = () => null; sessions.IdleLimit = () => null;

// 6. A caller that stops waiting leaves nothing running
setupDelay = 2500; int before = sessions.List().Count;
var impatient = await Connect(1);
var e6 = await Fails(() => Start("slow", Dir("NINA", "slow"), Path.Combine(root, "cal", "slow"), impatient));
await Task.Delay(2500); setupDelay = 0;
Check(e6?.Failure == OrbitFailure.NotAnswering && sessions.List().Count == before, "a caller that gave up: no session is opened");
var two = await Task.WhenAll(Start("pair", Dir("NINA", "pair"), Path.Combine(root, "cal", "pair")), Start("pair", Dir("NINA", "pair"), Path.Combine(root, "cal", "pair")));
Check(two[0].SessionId == two[1].SessionId, "two starts at the same moment open one session");

// 7. One frame, one session; one output, one frame
string N(string n) => Path.Combine(root, "NINA", n); string O(string n) => Path.Combine(root, "cal", n);
string Out(string n, string f) => Path.Combine(O(n), "Calibrated", f + "_CAL.fits");
Task<StartWatchResult> StartFlat(string name, bool sub) => peer.CallAsync<StartWatchResult>(Calibration.StartWatch, 1, new StartWatchArgs { Name = name, WatchFolder = N(name), OutputFolder = O(name), IncludeSubfolders = sub }, default);
await End(two[0].SessionId);
var p1 = await Start("over", Dir("NINA", "over"), O("over"));
var n1 = await Fails(() => Start("inner", Dir("NINA", "over", "M31"), O("inner")));
var n2 = await Fails(() => Start("over", N("over"), O("other")));
var n3 = await Fails(() => StartFlat("over", false));
Check(new[] { n1, n2, n3 }.All(x => x?.ErrorCode == OrbitErrorCodes.Refused && x.Message.Contains("'over' is already watching")), "refused: a folder inside an open session's, its folder with another output, and with another subfolder choice");
Drop(0, N("over"), "Light_0001");
Check(await Until(() => Get(p1.SessionId).Calibrated == 1), "session 1: Light_0001 calibrated");
var stamp = File.GetLastWriteTimeUtc(Out("over", "Light_0001"));
current = good with { FilterSubfolders = false, RawCombineMean = true };      // another setup: masters loaded separately
var p2 = await Start("clash", Dir("NINA", "clash"), O("over"));
Drop(1, N("clash"), "Light_0001");
Check(await Until(() => Get(p2.SessionId).Failed == 1) && File.GetLastWriteTimeUtc(Out("over", "Light_0001")) == stamp, "another session, another setup, same output name: refused, not overwritten");
current = good; await End(p2.SessionId); await End(p1.SessionId);
Check(await Until(() => Get(p1.SessionId).State == SessionState.Ended && Get(p2.SessionId).State == SessionState.Ended), "both ended");
File.Delete(Path.Combine(N("over"), "Light_0001.fits"));
var p3 = await Start("over", N("over"), O("over"));
Drop(2, N("over"), "Light_0001");
Check(await Until(() => Get(p3.SessionId).Calibrated == 1 && Get(p3.SessionId).Failed == 0), "a frame taken again under its old name in a later session is calibrated");

// 8. An earlier night's folder renamed during the session
Drop(1, Path.Combine(N("ren"), "2026-12-19"), "old1"); Drop(2, Path.Combine(N("ren"), "2026-12-19"), "old2");
var q = await Start("ren", N("ren"), O("ren"));
Drop(0, Path.Combine(N("ren"), "2026-12-20"), "new1");
Check(await Until(() => Get(q.SessionId).Calibrated == 1), "a new frame is calibrated");
Directory.Move(Path.Combine(N("ren"), "2026-12-19"), Path.Combine(N("ren"), "2026-12-19 good"));
Directory.Move(Path.Combine(N("ren"), "2026-12-20"), Path.Combine(N("ren"), "2026-12-20 good"));
await Task.Delay(2500);
Check(Get(q.SessionId) is { Calibrated: 1, Failed: 0, Queued: 0 } && Directory.GetFiles(Path.Combine(O("ren"), "Calibrated")).Length == 1, "renamed folders: nothing is calibrated again");

// 9. Restarted with another setup while finishing, frames arriving all the time: each is done once
var h1 = await Start("hand", Dir("NINA", "hand"), O("hand"));
Drop(0, N("hand"), "h0"); await Until(() => Get(h1.SessionId).Calibrated == 1);
await End(h1.SessionId);
current = good with { RawCombineMean = true };
int dropped = 1;
var h2t = Start("hand", N("hand"), O("hand"));
while (!h2t.IsCompleted && dropped < 12) { Drop(dropped % 3, N("hand"), "h" + dropped++); await Task.Delay(60); }
var h2 = await h2t;
for (int i = 0; i < 2; i++) Drop(i, N("hand"), "h" + dropped++);
bool doneAll = await Until(() => Get(h1.SessionId).Calibrated + Get(h2.SessionId).Calibrated >= dropped); await Task.Delay(1500);
Check(h2.SessionId != h1.SessionId && doneAll && Get(h1.SessionId).Calibrated + Get(h2.SessionId).Calibrated == dropped && Directory.GetFiles(Path.Combine(O("hand"), "Calibrated")).Length == dropped,
      $"handed over: {dropped} frames, {Get(h1.SessionId).Calibrated} by the old session and {Get(h2.SessionId).Calibrated} by the new one, none twice or lost");
current = good;

// 10. A master replaced under the same name while the masters are kept in memory
var myFlat = Path.Combine(root, "flat.fits"); File.Copy(args[4], myFlat); current = good with { FlatPath = myFlat };
var m1 = await Start("m1", Dir("NINA", "m1"), O("m1"));
File.WriteAllText(myFlat, "not a FITS file");
Check((await Fails(() => Start("m2", Dir("NINA", "m2"), O("m2"))))?.ErrorCode == OrbitErrorCodes.Refused, "a master replaced on disk is read again for the next session");
current = good;
// ... and a session left open from before: started again after the flat was replaced, a new one takes over
File.Copy(args[4], myFlat, true); current = good with { FlatPath = myFlat };
var k1 = await Start("left", Dir("NINA", "left"), O("left")); var k2 = await Start("left", N("left"), O("left"));
File.SetLastWriteTimeUtc(myFlat, DateTime.UtcNow.AddMinutes(-5));
var k3 = await Start("left", N("left"), O("left")); Drop(1, N("left"), "n1");
Check(k2.SessionId == k1.SessionId && k3.SessionId != k1.SessionId && await Until(() => Get(k3.SessionId).Calibrated == 1 && Get(k1.SessionId) is { State: SessionState.Ended, Calibrated: 0 }), "left open and started again: same setup = same session; masters replaced since = a new session takes over");
current = good;

// 10a. A folder renamed while its frames wait their turn, and one renamed after
var qn = await Start("queue", Dir("NINA", "queue"), O("queue")); string qa = Path.Combine(N("queue"), "2026-12-20"), qb = qa + " good";
for (int i = 0; i < 6; i++) Drop(i % 3, qa, "q" + i);
await Until(() => Get(qn.SessionId).Calibrated >= 1);
await Until(() => { try { Directory.Move(qa, qb); return true; } catch (IOException) { return false; } });
int doneBefore = Get(qn.SessionId).Calibrated;
bool allSix = await Until(() => Get(qn.SessionId) is { Calibrated: >= 6, Queued: 0 }); await Task.Delay(1500);
Check(doneBefore < 6 && allSix && Get(qn.SessionId) is { Calibrated: 6, Failed: 0 } && Directory.GetFiles(Path.Combine(O("queue"), "Calibrated")).Length == 6, $"folder renamed with {6 - doneBefore} of 6 frames still waiting: all calibrated, each once ({Get(qn.SessionId).Calibrated}, {Get(qn.SessionId).Failed} failed)");

// 10b. A frame that comes just before another session takes over, into a folder the first one was still waiting for
sessions.Tick = TimeSpan.FromSeconds(5); await Task.Delay(300);
var g1 = await Start("gap", N("gap"), O("gap")); await Task.Delay(200); Drop(0, N("gap"), "g0");
current = good with { RawCombineMean = true }; var g2 = await Start("gap", N("gap"), O("gap")); current = good;
Check(g1.ExistingIgnored == 0 && g2.SessionId != g1.SessionId && await Until(() => Get(g1.SessionId).Calibrated == 1), "a frame saved before a take-over is the older session's, not nobody's");
sessions.Tick = TimeSpan.FromMilliseconds(100); await Task.Delay(5000);

// 10c. Masters that don't match one of the last frames, after End
var x1 = await Start("lastbad", Dir("NINA", "lastbad"), O("lastbad")); Drop(0, N("lastbad"), "b1", filter: "R"); await Until(() => Get(x1.SessionId).Queued == 1, 3);
await End(x1.SessionId);
Check(await Until(() => Get(x1.SessionId).State == SessionState.Ended, 8) && Get(x1.SessionId).Note.Contains("don't match"), "stopped by its last frame after End: it still ends (" + Get(x1.SessionId).Note + ")");

// 10d. A session on a whole drive
Check(WatchSessions.Overlap(@"W:\", @"W:\M 31") && WatchSessions.Overlap(@"w:\m 31", @"W:\") && !WatchSessions.Overlap(@"W:\M 31", @"W:\M 310") && !WatchSessions.Overlap(@"W:\", @"X:\M 31"), "a drive's top folder overlaps every folder on it");

// 10e. Sessions of another computer end when it can no longer end them
await host.ApplyAsync(true, true);
using var far = new OrbitClient(self with { Machine = "FAR" }, new OrbitRegistry(Dir("orbitfar")), TimeSpan.FromSeconds(30), lan);
async Task<OrbitPeer> Far() => await far.ConnectLanAsync(await far.PairAsync("127.0.0.1:" + host.LanPort, Calibration.AppId, Calibration.AppName, host.OpenPairing().Code, default), Calibration.AppId, Calibration.AppName, default);
var f1 = await Start("far1", Dir("NINA", "far1"), O("far1"), await Far()); var near = await Start("near", Dir("NINA", "near"), O("near"));
host.Unpair(host.Paired.Single().Id);
Check(Get(f1.SessionId).State != SessionState.Watching && Get(near.SessionId).State == SessionState.Watching, "unpaired: its session ends, this computer's doesn't");
var f2 = await Start("far2", Dir("NINA", "far2"), O("far2"), await Far());
await host.ApplyAsync(true, false);
Check(await Until(() => Get(f2.SessionId).State == SessionState.Ended) && Get(near.SessionId).State == SessionState.Watching && host.IsRunning, "other computers turned off: their sessions end (" + Get(f2.SessionId).Note + ")");
var f3 = await Start("far3", Dir("NINA", "far3"), O("far3")); Drop(0, N("far3"), "r", filter: "R"); await Until(() => Get(f3.SessionId).State == SessionState.Stopped);
await End(near.SessionId); await End(qn.SessionId);

// 10f. The share drops (the files are gone for a while)
string Away(string n) => Path.Combine(Dir("away"), n);
async Task Move(string from, string to) => await Until(() => { try { Directory.Move(from, to); return true; } catch (IOException) { return false; } });
int Done(params string[] ids) => ids.Sum(i => Get(i).Calibrated);
int Files(string n) => Directory.Exists(Path.Combine(O(n), "Calibrated")) ? Directory.GetFiles(Path.Combine(O(n), "Calibrated")).Length : 0;
CalibrationPipeline.StabilityTimeout = TimeSpan.FromSeconds(1);
var v1 = await Start("drop", Dir("NINA", "drop"), O("drop")); string vn = Path.Combine(N("drop"), "night");
Drop(0, vn, "d0"); await Until(() => Get(v1.SessionId).Queued == 1, 3); await Move(vn, Away("drop"));
await Until(() => Get(v1.SessionId).Queued == 0); await Move(Away("drop"), vn);
Check(await Until(() => Get(v1.SessionId) is { Calibrated: 1, Failed: 0 }), "away while it was being saved: calibrated when the share is back");
using (var busy = new FileStream(Path.Combine(vn, "growing.fits"), FileMode.Create, FileAccess.Write, FileShare.Read))
{
    var end = DateTime.UtcNow.AddSeconds(12);
    while (DateTime.UtcNow < end && Get(v1.SessionId).Failed == 0) { busy.Write(new byte[2880]); busy.Flush(); await Task.Delay(40); }
}
Check(Get(v1.SessionId).Failed == 1 && log.Has("after 3 tries"), "a file that never settles is tried three times, then counted as failed");
CalibrationPipeline.StabilityTimeout = TimeSpan.FromSeconds(120);

// 10g. End, and then the share drops with frames still waiting: back in time, and never back
var v2 = await Start("end1", Dir("NINA", "end1"), O("end1")); vn = Path.Combine(N("end1"), "night"); for (int i = 0; i < 5; i++) Drop(i % 3, vn, "e" + i);
await Until(() => Get(v2.SessionId).Calibrated >= 1); await End(v2.SessionId); await Move(vn, Away("end1")); int had = Done(v2.SessionId);
await Until(() => Get(v2.SessionId).Queued == 0); await Task.Delay(2500); await Move(Away("end1"), vn);
Check(had < 5 && await Until(() => Get(v2.SessionId).State == SessionState.Ended) && Get(v2.SessionId) is { Calibrated: 5, Failed: 0 }, $"ended, share away longer than the usual wait with {5 - had} frames left: all done before it closes ({Get(v2.SessionId).Calibrated})");
var v3 = await Start("end2", Dir("NINA", "end2"), O("end2")); vn = Path.Combine(N("end2"), "night"); for (int i = 0; i < 4; i++) Drop(i % 3, vn, "e" + i);
await Until(() => Get(v3.SessionId).Calibrated >= 1); await Move(vn, Away("end2")); await End(v3.SessionId);
Check(await Until(() => Get(v3.SessionId).State == SessionState.Ended && log.Has("didn't come back"), 25) && Get(v3.SessionId) is { Failed: > 0 } gone && gone.Calibrated + gone.Failed == 4 && log.Has("didn't come back"), $"never back: counted as failed and named ({Get(v3.SessionId).Calibrated} + {Get(v3.SessionId).Failed})");

// 10h. Taken over with frames waiting, and then their folder is renamed
var u1 = await Start("take", Dir("NINA", "take"), O("take")); vn = Path.Combine(N("take"), "night"); for (int i = 0; i < 6; i++) Drop(i % 3, vn, "t" + i);
await Until(() => Get(u1.SessionId).Calibrated >= 1);
current = good with { RawCombineMean = true }; var u2 = await Start("take", N("take"), O("take")); current = good; await Move(vn, vn + " good"); int first = Done(u1.SessionId);
bool six = await Until(() => Done(u1.SessionId, u2.SessionId) >= 6); await Task.Delay(1500);
Check(u2.SessionId != u1.SessionId && first < 6 && six && Done(u1.SessionId, u2.SessionId) == 6 && Files("take") == 6, $"taken over and renamed: {Get(u1.SessionId).Calibrated} by the old session, {Get(u2.SessionId).Calibrated} by the new one, none lost or twice");

// 10i. The older session still writes into the folder the new one watches
var y1 = await Start("self", Dir("NINA", "self"), N("self")); for (int i = 0; i < 5; i++) Drop(i % 3, N("self"), "s" + i);
await Until(() => Get(y1.SessionId).Calibrated >= 1); await End(y1.SessionId); int early = Done(y1.SessionId);
var y2 = await Start("self", N("self"), Path.Combine(N("self"), "Out")); Drop(0, N("self"), "s9");
await Until(() => Get(y1.SessionId).State == SessionState.Ended && Get(y2.SessionId).Calibrated >= 1); await Task.Delay(2000);
Check(early < 5 && Get(y1.SessionId).Calibrated == 5 && Get(y2.SessionId) is { Calibrated: 1, Failed: 0 } && Directory.GetFiles(Path.Combine(N("self"), "Out", "Calibrated")).Length == 1, $"calibrated files of another session aren't taken for new lights ({Get(y2.SessionId).Calibrated})");

// 10j. Started again after part of its folder went to another session
var z1 = await Start("wide", Dir("NINA", "wide"), O("wide")); string zl = Path.Combine(N("wide"), "LIGHT"); for (int i = 0; i < 8; i++) Drop(i % 3, zl, "z" + i);
await Until(() => Get(z1.SessionId).Calibrated >= 1); await End(z1.SessionId);
var z2 = await Start("narrow", zl, O("narrow")); await End(z2.SessionId);
var z3 = await Start("wide", N("wide"), O("wide")); bool stillBusy = Get(z1.SessionId).State != SessionState.Ended; Drop(0, zl, "z9");
Check(stillBusy && await Until(() => File.Exists(Out("wide", "z9"))) && Done(z1.SessionId, z2.SessionId, z3.SessionId) >= 1, "started again after a session inside its folder: new frames there are calibrated");
foreach (var id in new[] { v1.SessionId, u2.SessionId, y2.SessionId, z3.SessionId }) await End(id);

// 10k. Unpaired while its session is being opened; and the folder counts as watched meanwhile
await host.ApplyAsync(true, true); var farPeer = await Far(); setupDelay = 1500;
var opening = Start("half", Dir("NINA", "half"), O("half"), farPeer); await Task.Delay(600);
Check(sessions.Watched().Any(x => x.Name == "half") && !sessions.List().Any(x => x.Name == "half"), "a session being opened already counts as watching its folder (for Monitor)");
foreach (var c in host.Paired.ToList()) host.Unpair(c.Id);
Check((await Fails(async () => await opening))?.Message.Contains("no longer paired") == true && !sessions.List().Any(x => x.Name == "half") && !sessions.Watched().Any(x => x.Name == "half"), "unpaired while its session is being opened: it isn't opened");
setupDelay = 0; await host.ApplyAsync(true, false);

// 10l. A share that can't report changes
var realWatcher = CalibrationPipeline.NewWatcher; CalibrationPipeline.NewWatcher = _ => throw new IOException("not supported here");
var l1 = await Start("nowatch", N("nowatch"), O("nowatch")); Drop(0, N("nowatch"), "n1");
var l2 = await Start("nowatch2", Dir("NINA", "nowatch2"), O("nowatch2")); Drop(0, N("nowatch2"), "n2");
Check(await Until(() => Done(l1.SessionId) == 1 && Done(l2.SessionId) == 1) && log.Count("can't be watched for changes") == 2, "a folder that can't be watched is looked through instead, and that is said once");
CalibrationPipeline.NewWatcher = realWatcher; await End(l1.SessionId); await End(l2.SessionId);

// 10m. Plate solving only: the folder is renamed while the solver works
if (OperatingSystem.IsWindows())
{
    string solver = Path.Combine(root, "solver.cmd");
    File.WriteAllText(solver, "@echo off\r\nping -n 3 127.0.0.1 >nul\r\nif exist \"%~2\" echo PLTSOLVD=T> \"%~dpn2.ini\"\r\n");
    current = good with { CalEnabled = false, PlateSolveEnabled = true, Solvers = new SolverSetup(SolverNames.Astap, SolverNames.None, solver, "", 1, false) };
    var w1 = await Start("solve", Dir("NINA", "solve"), O("solve")); vn = Path.Combine(N("solve"), "night"); Drop(0, vn, "w0");
    await Task.Delay(1500); await Move(vn, vn + " good");
    Check(await Until(() => Get(w1.SessionId).Solved == 1) && Get(w1.SessionId).Failed == 0, $"renamed while it was being solved: solved under its new path ({Get(w1.SessionId).Solved} solved, {Get(w1.SessionId).Failed} failed)");
    await End(w1.SessionId); current = good;
}

// 11. Asked for again just as it closes: the session returned is open
sessions.Grace = TimeSpan.FromMilliseconds(40); sessions.Tick = TimeSpan.FromMilliseconds(1); Dir("NINA", "race");
int lost = 0; var rnd = new Random(1);
for (int i = 0; i < 60; i++)
{
    var a = await Start("race", N("race"), O("race")); await End(a.SessionId);
    await Task.Delay(rnd.Next(20, 60));
    var b = await Start("race", N("race"), O("race")); await Task.Delay(8);
    if (Get(b.SessionId).State != SessionState.Watching) lost++;
}
Check(lost == 0, $"60 restarts around the moment of closing: {lost} sessions lost");

// 12. Orbit turned off while a session is being opened
setupDelay = 600; var openNow = Start("off", Dir("NINA", "off"), O("off")); await Task.Delay(200);
sessions.EndAll("Orbit was turned off"); setupDelay = 0;
Check(Get(f3.SessionId).State == SessionState.Ended, "turned off: a stopped session is closed too");
Check((await Fails(async () => await openNow))?.ErrorCode == OrbitErrorCodes.Refused && !sessions.List().Any(x => x.Name == "off"), "turned off while a session is being opened: it is not opened");
sessions.Accept();
Check((await Start("off", N("off"), O("off"))).SessionId.Length > 0, "turned on again: sessions are taken");

// 13. Closing the app
sessions.Dispose(); await host.ApplyAsync(false);
Check(!sessions.AnyOpen && (await Fails(async () => await Connect()))?.Failure == OrbitFailure.NotRunning, "closed: no session is open and the app is no longer listed as running");
Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
return fails == 0 ? 0 : 1;

class CaptureLog : IActivityLog
{
    private readonly List<string> _lines = new();
    public int Count(string s) { lock (_lines) return _lines.Count(l => l.Contains(s)); }
    public bool Has(string s) { lock (_lines) return _lines.Any(l => l.Contains(s)); }
    public void Log(LogLevel level, string m) { lock (_lines) _lines.Add(m); Console.WriteLine($"   {level.Tag(),-8} {(m.Length > 240 ? m[..240] : m)}"); }
}
