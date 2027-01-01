using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Headless;
using FitsCalibrator;
using FitsCalibrator.Services;
using FitsCalibrator.ViewModels;

// Issue #34, Update Now: the release list as GitHub sends it (releases.json, captured 2026-12-31), served with the
// release files from a local address. Nothing is installed. The install itself is tested with --selftest-update on
// Linux and macOS (Program.cs).
//   dotnet run <empty scratch folder> [<folder with a real FITSCalibrator-Setup-v3.1.0.exe and its .sig>]
var root = Path.GetFullPath(args[0]); Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable("FITSCALIBRATOR_CONFIG_DIR", Path.Combine(root, "config"));
Environment.SetEnvironmentVariable("ORBIT_DIR", Path.Combine(root, "orbit"));
int failed = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) failed++; }

var real = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "releases.json")))!.AsArray();
var v310 = real.First(r => r!["tag_name"]!.GetValue<string>() == "v3.1.0")!;

// 1. The right file for each system, with its signature
var win = UpdateService.ParseRelease(v310, "3.0.0", v => $"FITSCalibrator-Setup-v{v}.exe")!;
Check(win.DownloadUrl.EndsWith("/v3.1.0/FITSCalibrator-Setup-v3.1.0.exe") && win.SignatureUrl!.EndsWith("FITSCalibrator-Setup-v3.1.0.exe.sig"), "the Windows installer and its signature");
var dmg = UpdateService.ParseRelease(v310, "3.0.0", v => $"FITSCalibrator-v{v}-osx-x64.dmg")!;
Check(dmg.DownloadUrl.EndsWith("osx-x64.dmg") && dmg.SignatureUrl is null, "a DMG released without a signature has none");
var tar = UpdateService.ParseRelease(v310, "3.0.0", v => $"FITSCalibrator-v{v}-linux-x64.tar.gz")!;
Check(tar is { Version: "3.1.0", DownloadUrl: "" }, "a newer release without this system's file is still an update");
Check(UpdateService.ParseRelease(v310, "3.1.0", UpdateService.AssetNameFor) is null, "the same version is no update");

// 2. The signature, and what was signed
if (args.Length > 1)
{
    var setup = Path.Combine(args[1], "FITSCalibrator-Setup-v3.1.0.exe"); var sig = File.ReadAllBytes(setup + ".sig");
    Check(UpdateService.VerifySignature(setup, sig).Ok, "the real 3.1.0 installer matches its signature");
    Check(UpdateService.CheckInstallerIdentity(setup, "3.1.0").Ok, "it is FITS Calibrator 3.1.0");
    Check(UpdateService.CheckInstallerIdentity(setup, "3.2.0") is (false, "the installer is FITS Calibrator 3.1.0, not 3.2.0"), "an older installer under a newer tag is refused");
    var changed = Path.Combine(root, "changed.exe"); var bytes = File.ReadAllBytes(setup); bytes[^1] ^= 1; File.WriteAllBytes(changed, bytes);
    Check(UpdateService.VerifySignature(changed, sig) is (false, "the download does not match its signature"), "one changed bit is refused");
    File.Delete(changed);
}
var dll = typeof(AppVersion).Assembly.Location;
Check(UpdateService.CheckAppIdentity(dll, AppVersion.Version).Ok, "FITSCalibrator.dll is FITS Calibrator at AppVersion.Version: " + UpdateService.CheckAppIdentity(dll, AppVersion.Version).Reason);
Check(UpdateService.CheckAppIdentity(typeof(Application).Assembly.Location, AppVersion.Version) is (false, var other) && other.EndsWith("not FITS Calibrator"), "another program is refused");

// 3. The folder a Linux update replaces
string Folder(params string[] extra)
{
    var d = Path.Combine(root, "app", "FITSCalibrator"); if (Directory.Exists(d)) Directory.Delete(d, true); Directory.CreateDirectory(Path.Combine(d, "Docs"));
    foreach (var f in new[] { "FITSCalibrator", "FITSCalibrator.dll", "libSkiaSharp.so", "FITSCalibrator.deps.json", "FITSCalibrator.runtimeconfig.json", "LICENSE", "createdump", "Docs/FITSCalibrator_User_Guide.pdf" }.Concat(extra))
    { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(d, f))!); File.WriteAllText(Path.Combine(d, f), ""); }
    return d;
}
Check(UpdateInstaller.CheckTarget(Folder()) is null, "a folder with only the app's files can be replaced: " + UpdateInstaller.CheckTarget(Folder()));
foreach (var (file, shown) in new[] { ("M15_V.fits", "M15_V.fits"), ("my_settings.json", "my_settings.json"), ("Docs/notes.txt", "Docs"), ("Calibrated/a_CAL.fits", "Calibrated") })
    Check(UpdateInstaller.CheckTarget(Folder(file))?.EndsWith($"also holds other files ({shown})") == true, $"a folder with {file} in it is refused");
Check(UpdateInstaller.CheckTarget(root) == "FITS Calibrator keeps its settings inside its own folder", "settings inside the folder: refused");
var script = (string)typeof(UpdateInstaller).GetMethod("Script", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [1234, "/opt/it's fc", "/tmp/w/app", "/tmp/w", true, "/usr/bin/flock"])!;
Check(script.StartsWith("#!/bin/bash\n") && !script.Contains('\r') && script.Contains(@"T='/opt/it'\''s fc'"), "the restart script has LF line endings and quotes the path");
Check(!System.Text.RegularExpressions.Regex.IsMatch(script, @"\$T\.(new|old)(?!-[0-9a-f]{8})"), "it only makes and removes folders with names of its own");

// 4. The button, through a release list and files as they arrive over HTTP
using var web = new HttpListener(); int port = 18700 + Environment.ProcessId % 200; web.Prefixes.Add($"http://127.0.0.1:{port}/"); web.Start();
string list = "[]"; var files = new Dictionary<string, byte[]>(); TaskCompletionSource? hold = null;
_ = Task.Run(async () =>
{
    while (web.IsListening)
    {
        HttpListenerContext c; try { c = await web.GetContextAsync(); } catch { return; }
        _ = Task.Run(async () =>
        {
            try
            {
                var name = c.Request.Url!.AbsolutePath.TrimStart('/');
                var body = name == "releases" ? System.Text.Encoding.UTF8.GetBytes(list) : files.GetValueOrDefault(name);
                if (body is null) c.Response.StatusCode = 404;
                else
                {
                    c.Response.ContentLength64 = body.Length;
                    await c.Response.OutputStream.WriteAsync(body.AsMemory(0, body.Length / 2)); await c.Response.OutputStream.FlushAsync();
                    if (hold is not null && name.EndsWith(".exe")) await hold.Task;
                    await c.Response.OutputStream.WriteAsync(body.AsMemory(body.Length / 2));
                }
                c.Response.Close();
            }
            catch { }
        });
    }
});
string Release(string version, params string[] names) => new JsonArray(new JsonObject
{
    ["tag_name"] = "v" + version, ["html_url"] = "https://github.com/ArtTrail/FITS-Calibrator/releases/tag/v" + version, ["published_at"] = "2027-01-01T00:00:00Z",
    ["assets"] = new JsonArray(names.Select(n => (JsonNode)new JsonObject { ["name"] = n, ["browser_download_url"] = $"http://127.0.0.1:{port}/{n}" }).ToArray()),
}).ToJsonString();
UpdateService.ApiUrl = $"http://127.0.0.1:{port}/releases";

using var session = HeadlessUnitTestSession.StartNew(typeof(Headless));
await session.Dispatch(async () =>
{
    var vm = new MainWindowViewModel(); var told = new List<string>(); var opened = new List<string>(); int closes = 0;
    vm.ShowInfoFunc = (t, m) => { told.Add(t + ": " + m); return Task.CompletedTask; }; vm.OpenUrlAction = opened.Add; vm.RequestAppExitAction = () => closes++;
    void Offer(UpdateInfo i) { typeof(MainWindowViewModel).GetField("_pendingInstallerUpdate", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, i); vm.IsUpdateAvailable = true; vm.IsUpdateDone = false; }
    int Left() => Directory.GetDirectories(Path.GetTempPath(), "FITSCalibrator-update-*").Length; int before = Left();
    string asset = UpdateService.AssetNameFor("99.0.0");

    list = Release("99.0.0", "FITSCalibrator-v99.0.0-other.zip");
    await vm.CheckForUpdatesCommand.ExecuteAsync(null);
    Check(vm is { IsUpdateAvailable: true, CanSelfUpdate: false } && told.Count == 0, "a release without this system's file is shown, not 'up to date'");
    await vm.DownloadUpdateCommand.ExecuteAsync(null);
    Check(opened is ["https://github.com/ArtTrail/FITS-Calibrator/releases/tag/v99.0.0"], "Download then opens the release page");

    files[asset] = RandomNumberGenerator.GetBytes(300_000); files[asset + ".sig"] = [1, 2, 3];
    foreach (var (names, why) in new[] { (new[] { asset }, "no signature was published with this release"), (new[] { asset, asset + ".sig" }, "the download does not match its signature") })
    {
        list = Release("99.0.0", names);
        var info = (await UpdateService.CheckInstallerAsync("3.2.0"))!; Offer(info);
        await vm.SelfUpdateNowCommand.ExecuteAsync(null);
        Check(vm is { IsUpdateDone: true, IsUpdateDownloading: false } && vm.UpdateStatusText.Contains(why) && closes == 0, "Update Now refuses: " + vm.UpdateStatusText);
    }
    Check(Left() == before, "a refused download is deleted");

    Offer((await UpdateService.CheckInstallerAsync("3.2.0"))!); vm.Processing.IsMonitoring = true;
    await vm.SelfUpdateNowCommand.ExecuteAsync(null);
    Check(told.Count == 1 && told[0].StartsWith("Still Working") && vm is { IsUpdateAvailable: true, IsUpdateDownloading: false }, "while Monitor runs, Update Now says to stop it first");
    vm.Processing.IsMonitoring = false;

    hold = new(); var run = vm.SelfUpdateNowCommand.ExecuteAsync(null);
    for (int i = 0; i < 100 && Left() == before; i++) await Task.Delay(50);
    bool first = vm.StopUpdateBeforeClosing(), second = vm.StopUpdateBeforeClosing();
    await run.WaitAsync(TimeSpan.FromSeconds(10)); hold.TrySetResult(); hold = null;
    Check(first && !second && closes == 1 && Left() == before && vm is { IsUpdateAvailable: true, IsUpdateDownloading: false }, "closing during the download stops it, cleans up, then closes; a second close isn't held up");

    closes = 0; hold = new(); run = vm.SelfUpdateNowCommand.ExecuteAsync(null);
    for (int i = 0; i < 100 && Left() == before; i++) await Task.Delay(50);
    bool heldUp = vm.StopUpdateBeforeClosing(shuttingDown: true);
    bool stopped = await Task.WhenAny(run, Task.Delay(5000)) == run; hold.TrySetResult(); hold = null; await run;
    Check(!heldUp && stopped && closes == 0, "a shutdown during the download isn't held up, and the download stops");

    var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName; File.Delete(Path.Combine(work, "cancel"));
    typeof(MainWindowViewModel).GetField("_restarting", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, new UpdateOutcome(true, "ok", RestartScript: "x", WorkDir: work));
    vm.KeepRunning();
    Check(File.Exists(Path.Combine(work, "cancel")), "the window stays open after all: the waiting install step is cancelled");

    list = real.ToJsonString();
    var all = await UpdateService.GetAllReleasesAsync();
    Check(all.First(r => r.Version == "3.1.0").HasAsset && all.First(r => r.Version == "2.2.2").HasAsset, "Previous Versions still finds old releases under their old file names");
    vm.Shutdown();
    return 0;
}, default);
web.Stop();
Console.WriteLine(failed == 0 ? "ALL PASS" : $"{failed} FAILED");
return failed == 0 ? 0 : 1;

public class Headless { public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions()); }
