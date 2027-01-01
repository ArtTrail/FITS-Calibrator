using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FitsCalibrator.Services;

/// <summary>A newer release: the file this system installs or downloads (DownloadUrl empty when the release has
/// none for it), its detached signature ("&lt;file&gt;.sig", null when the release has none) and the release's page.</summary>
public record UpdateInfo(string Version, string AssetName, string DownloadUrl, string? SignatureUrl = null,
                         string? ReleasePageUrl = null);
public record ReleaseInfo(string Version, string Released, string AssetName, string DownloadUrl, bool HasAsset);

/// <summary>Finds FITS Calibrator releases on GitHub, and checks an update before it is installed (#34).
/// Windows installs from the signed Inno Setup installer; macOS from the DMG for this Mac's processor; Linux
/// from the tar.gz. UpdateInstaller does the installing.</summary>
public static class UpdateService
{
    private const string AllApiUrl   = "https://api.github.com/repos/ArtTrail/FITS-Calibrator/releases";
    private const string ReleasesUrl = "https://github.com/ArtTrail/FITS-Calibrator/releases/latest";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "FITSCalibrator-UpdateChecker" } },
    };

    /// <summary>The release list's address; tests point it at a local server.</summary>
    public static string ApiUrl { get; set; } = AllApiUrl;

    /// <summary>A newer release, with the file Download Update saves for this system (the zip on Windows, the
    /// DMG on a Mac, the tar.gz on Linux). A newer release without one still counts: DownloadUrl is then empty,
    /// and the release page is opened instead.</summary>
    public static async Task<UpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            var root = await FindLatestAppReleaseAsync(ct);
            return root is null ? null : ParseRelease(root, currentVersion, DownloadNameFor);
        }
        catch (Exception ex) { SessionLogService.Write($"[Update] Check failed: {ex.Message}"); }
        return null;
    }

    public static async Task<List<ReleaseInfo>> GetAllReleasesAsync(CancellationToken ct = default)
    {
        var result = new List<ReleaseInfo>();
        try
        {
            var json  = await Http.GetStringAsync(ApiUrl, ct);
            var array = JsonNode.Parse(json)?.AsArray();
            if (array is null) return result;

            foreach (var release in array)
            {
                var tag = release?["tag_name"]?.GetValue<string>();
                if (tag is null) continue;

                if (!AppVersionTagPattern.IsMatch(tag)) continue;

                var version = tag.TrimStart('v');

                var rawDate  = release?["published_at"]?.GetValue<string>() ?? "";
                var released = DateTime.TryParse(rawDate, out var dt)
                    ? dt.ToString("yyyy-MM-dd")
                    : rawDate;

                var (name, url, _) = FindAsset(release!, DownloadNameFor(version));
                // Older releases named their files differently: a Linux zip until 3.1.0, and the Python version's
                // "FITS.Calibrator.v2.2.2.Windows.zip".
                if (url.Length == 0 && OldNameFor(version) is { } old) (name, url, _) = FindAsset(release!, old);
                result.Add(new ReleaseInfo(version, released, url.Length > 0 ? name : "", url, url.Length > 0));
            }
        }
        catch { }
        return result;
    }

    // Fixed AppId GUID from installer\FITSCalibrator.iss — identifies the Inno-managed install's
    // uninstall registry entry regardless of what folder the user chose during setup.
    private const string InstallerAppId = "{FF5D2E02-8D3F-4837-AA6E-A8EAAC7F0986}_is1";

    /// <summary>A newer release, with the file Update Now installs from on this system (AssetNameFor) and its
    /// signature. DownloadUrl is empty when the release has no such file; SignatureUrl is null when it has no
    /// signature, and the update is then refused.</summary>
    public static async Task<UpdateInfo?> CheckInstallerAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            var root = await FindLatestAppReleaseAsync(ct);
            return root is null ? null : ParseRelease(root, currentVersion, AssetNameFor);
        }
        catch (Exception ex) { SessionLogService.Write($"[Update] Check failed: {ex.Message}"); }
        return null;
    }

    /// <summary>The release file Update Now installs from: the Windows installer, the macOS DMG for this Mac's
    /// processor, or the Linux tar.gz (a tar keeps the program's execute permission; a zip doesn't).</summary>
    public static string AssetNameFor(string version)
    {
        if (OperatingSystem.IsWindows()) return $"FITSCalibrator-Setup-v{version}.exe";
        if (OperatingSystem.IsMacOS())   return $"FITSCalibrator-v{version}-{GetPlatformId()}.dmg";
        return $"FITSCalibrator-v{version}-linux-x64.tar.gz";
    }

    /// <summary>The release file Download Update saves: the Windows zip, else the same file as Update Now.</summary>
    public static string DownloadNameFor(string version) =>
        OperatingSystem.IsWindows() ? $"FITSCalibrator-v{version}-win-x64.zip" : AssetNameFor(version);

    private static string? OldNameFor(string version) =>
        OperatingSystem.IsWindows() ? $"FITS.Calibrator.v{version}.Windows.zip"
        : OperatingSystem.IsMacOS() ? null : $"FITSCalibrator-v{version}-linux-x64.zip";

    /// <summary>Reads one release of GitHub's release list ("tag_name", "html_url", and "assets" each with "name"
    /// and "browser_download_url"). Null unless it is newer than currentVersion; otherwise the file assetName
    /// names for its version, paired with "&lt;file&gt;.sig" when the release has one.</summary>
    public static UpdateInfo? ParseRelease(JsonNode release, string currentVersion, Func<string, string> assetName)
    {
        var tag = release["tag_name"]?.GetValue<string>();
        if (tag is null) return null;
        var latestVersion = tag.TrimStart('v');
        if (!IsNewer(latestVersion, currentVersion)) return null;

        var (wanted, url, sigUrl) = FindAsset(release, assetName(latestVersion));
        var page = release["html_url"]?.GetValue<string>() ?? ReleasesUrl;
        return new UpdateInfo(latestVersion, wanted, url, url.Length == 0 || sigUrl.Length == 0 ? null : sigUrl, page);
    }

    private static (string Name, string Url, string SigUrl) FindAsset(JsonNode release, string wanted)
    {
        string url = "", sigUrl = "";
        foreach (var asset in release["assets"]?.AsArray() ?? [])
        {
            var name = asset?["name"]?.GetValue<string>() ?? "";
            var u    = asset?["browser_download_url"]?.GetValue<string>() ?? "";
            if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) url = u;
            else if (string.Equals(name, wanted + ".sig", StringComparison.OrdinalIgnoreCase)) sigUrl = u;
        }
        return (wanted, url, sigUrl);
    }

    /// <summary>
    /// Whether Update Now can install over this copy. Windows: only an Inno-managed install (installer\FITSCalibrator.iss),
    /// found via its fixed-AppId uninstall registry entry with the entry's InstallLocation matching where this
    /// process runs from; a portable copy from the win-x64 zip can't be reinstalled over silently. macOS: a copy
    /// running from its FITS Calibrator.app. Linux: always; UpdateInstaller.CheckTarget says why a folder can't be updated.
    /// </summary>
    public static bool IsSelfUpdateCapable()
    {
        if (OperatingSystem.IsMacOS()) return UpdateInstaller.MacBundlePath() is not null;
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var installLocation = GetInstallerInstallLocation();
            if (string.IsNullOrWhiteSpace(installLocation)) return false;

            var runningDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            return string.Equals(runningDir, installLocation.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static string? GetInstallerInstallLocation()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{InstallerAppId}");
        return key?.GetValue("InstallLocation") as string;
    }

    // Public half of the FITS Calibrator release-signing keypair (ECDSA P-256, SPKI base64). The private key is held
    // offline by the maintainer and is never in this repo. A download is installed only if its SHA-256 was signed
    // by that key, so a tampered or replaced release file, even one uploaded by someone with GitHub write access,
    // is refused and never run. Each platform also checks that the signed file is FITS Calibrator at the announced
    // version, so an older signed build under a newer tag is refused too. Rotating this key needs a build carrying the new key,
    // installed by hand.
    private const string SigningPublicKeyB64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE/qXJQeuf4qb586jDlEijhysgTTUNYkDe31pGXHMtG4g96Mw+yJavhQ9AbcKvLveylcF8Z+d6XuCzr8uCf1VL7A==";

    /// <summary>Windows: the signature, then the installer's own product name and version.</summary>
    public static async Task<(bool Ok, string Reason)> VerifyInstallerAsync(
        string installerPath, string? signatureUrl, string expectedVersion, CancellationToken ct = default)
    {
        var signed = await VerifySignatureAsync(installerPath, signatureUrl, ct);
        return signed.Ok ? CheckInstallerIdentity(installerPath, expectedVersion) : signed;
    }

    /// <summary>Downloads the release's detached signature and checks the file against it. A missing signature
    /// (an unsigned release) is a failure: that is the case this defends against.</summary>
    public static async Task<(bool Ok, string Reason)> VerifySignatureAsync(
        string filePath, string? signatureUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(signatureUrl))
            return (false, "no signature was published with this release");
        try
        {
            byte[] sig = await Http.GetByteArrayAsync(signatureUrl, ct);
            return VerifySignature(filePath, sig);
        }
        catch (Exception ex)
        {
            return (false, $"the signature could not be checked: {ex.Message}");
        }
    }

    /// <summary>ECDSA-P256 over the file's SHA-256, DER (Rfc3279DerSequence) signature: the format the
    /// SignRelease tool writes ("sign &lt;priv.pem&gt; &lt;file&gt;" → &lt;file&gt;.sig).</summary>
    public static (bool Ok, string Reason) VerifySignature(string filePath, byte[] signature)
    {
        try
        {
            byte[] hash;
            using (var fs = File.OpenRead(filePath))
                hash = System.Security.Cryptography.SHA256.HashData(fs);
            using var ec = System.Security.Cryptography.ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(SigningPublicKeyB64), out _);
            bool ok = ec.VerifyHash(hash, signature, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
            return ok ? (true, "ok") : (false, "the download does not match its signature");
        }
        catch (Exception ex)
        {
            return (false, $"the signature could not be checked: {ex.Message}");
        }
    }

    /// <summary>The Windows installer's own product name and version. Inno Setup writes AppName and AppVersion
    /// (installer\FITSCalibrator.iss) into the setup .exe's version resource as ProductName and ProductVersion; they are
    /// part of the signed bytes.</summary>
    public static (bool Ok, string Reason) CheckInstallerIdentity(string installerPath, string expectedVersion) =>
        CheckProductVersion(installerPath, expectedVersion, "installer");

    /// <summary>macOS/Linux: the unpacked app's FITSCalibrator.dll. Its ProductName is the assembly's product
    /// ("FITS Calibrator") and its ProductVersion the csproj &lt;Version&gt; ("3.0.0", or "3.0.0+&lt;commit&gt;" with
    /// source-link information, which is left out).</summary>
    public static (bool Ok, string Reason) CheckAppIdentity(string dllPath, string expectedVersion) =>
        CheckProductVersion(dllPath, expectedVersion, "update");

    private static (bool Ok, string Reason) CheckProductVersion(string path, string expectedVersion, string what)
    {
        try
        {
            if (!File.Exists(path)) return (false, $"the {what} has no FITS Calibrator program in it");
            var vi = FileVersionInfo.GetVersionInfo(path);
            var product = vi.ProductName?.Trim() ?? "";
            var version = (vi.ProductVersion ?? "").Split('+')[0].Trim();
            if (!string.Equals(product, "FITS Calibrator", StringComparison.Ordinal))
                return (false, product.Length == 0 ? $"the download is not a FITS Calibrator {what}"
                                                   : $"the download is a {product} {what}, not FITS Calibrator");
            if (!Version.TryParse(version, out var v) || !Version.TryParse(expectedVersion, out var e) || v != e)
                return (false, $"the {what} is FITS Calibrator {version}, not {expectedVersion}");
            return (true, "ok");
        }
        catch (Exception ex)
        {
            return (false, $"the {what} could not be checked: {ex.Message}");
        }
    }

    /// <summary>
    /// Launches the downloaded Setup .exe silently. Inno's Restart Manager-based
    /// CloseApplications detects the file lock this running instance holds on FITSCalibrator.exe
    /// (one of the files being overwritten) and closes it — /CLOSEAPPLICATIONS answers that
    /// silently; verified locally to work reliably. The installer's own [Run] section (not
    /// RestartApplications — confirmed unreliable by testing) then reopens FITS Calibrator once the
    /// install finishes.
    /// </summary>
    public static void LaunchSilentInstall(string installerPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName        = installerPath,
            Arguments       = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
            UseShellExecute = true,
        });
    }

    // Matches a real FITS Calibrator version tag ("v1.5.1" or "1.5.1") — guards against this repo ever
    // hosting a non-app release tag the way TransitLab's repo does for unrelated data.
    private static readonly Regex AppVersionTagPattern = new(@"^v?\d+\.\d+\.\d+$", RegexOptions.Compiled);

    /// <summary>Fetches the releases list and returns the first (most recent) one that is an actual FITS Calibrator version release.</summary>
    private static async Task<JsonNode?> FindLatestAppReleaseAsync(CancellationToken ct)
    {
        var json  = await Http.GetStringAsync(ApiUrl, ct);
        var array = JsonNode.Parse(json)?.AsArray();
        if (array is null) return null;

        foreach (var release in array)
        {
            var tag = release?["tag_name"]?.GetValue<string>();
            if (tag is not null && AppVersionTagPattern.IsMatch(tag))
                return release;
        }
        return null;
    }

    /// <summary>This system's name in the release files: win-x64, osx-arm64 or osx-x64 (by this Mac's processor), linux-x64.</summary>
    public static string GetPlatformId()
    {
        if (OperatingSystem.IsWindows()) return "win-x64";
        if (OperatingSystem.IsMacOS())   return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        return "linux-x64";
    }

    public static async Task DownloadFileAsync(
        string url, string dest, IProgress<(long done, long total)>? progress, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? -1L;
        await using var src  = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(dest, FileMode.Create, FileAccess.Write);
        var buf = new byte[81920];
        long done = 0;
        int  read;
        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            await file.WriteAsync(buf.AsMemory(0, read), ct);
            done += read;
            progress?.Report((done, total));
        }
    }

    private static bool IsNewer(string latest, string current)
    {
        if (!Version.TryParse(latest,  out var l)) return false;
        if (!Version.TryParse(current, out var c)) return false;
        return l > c;
    }
}
