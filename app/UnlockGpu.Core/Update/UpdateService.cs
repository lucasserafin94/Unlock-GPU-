using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using UnlockGpu.Core.Infrastructure;

namespace UnlockGpu.Core.Update;

/// <summary>A newer release found on GitHub.</summary>
/// <param name="Version">Release version (from the tag, e.g. semkit-v4.4.0 -> 4.4.0).</param>
/// <param name="Tag">Tag name as published.</param>
/// <param name="Notes">Release notes (may be empty).</param>
/// <param name="PageUrl">Release page in the browser.</param>
/// <param name="InstallerName">Installer asset file name.</param>
/// <param name="InstallerUrl">Installer download URL, or null when it is not on this repository's release path.</param>
/// <param name="InstallerSize">Installer size in bytes (0 = unknown).</param>
/// <param name="InstallerSha256">Lower-case SHA-256 published by GitHub for the asset, or null.</param>
public sealed record UpdateInfo(Version Version, string Tag, string Notes, Uri PageUrl,
    string? InstallerName, Uri? InstallerUrl, long InstallerSize, string? InstallerSha256)
{
    /// <summary>True when the installer can be verified: without a published SHA-256 nothing is run.</summary>
    public bool CanInstall => InstallerUrl != null && InstallerName != null && InstallerSha256 is { Length: 64 };
}

/// <summary>Checks, downloads and installs updates.</summary>
public interface IUpdateService
{
    /// <summary>Version of the running app.</summary>
    Version CurrentVersion { get; }
    /// <summary>True when this exe is the installed copy. A portable copy is only pointed to the release page.</summary>
    bool IsInstalledCopy { get; }
    /// <summary>Asks GitHub for this edition's newest release; returns it when it is newer than <see cref="CurrentVersion"/>.</summary>
    Task<UpdateInfo?> CheckAsync(CancellationToken ct);
    /// <summary>Downloads the installer (size and SHA-256 checked) and returns the local file.</summary>
    Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct);
    /// <summary>Starts the silent installer, which then reopens the app. Call it as the last step before exiting.</summary>
    void LaunchInstaller(string installerPath);
}

/// <summary>
/// Updates from the project's GitHub Releases (public API, no account). The repository also publishes another edition
/// (with the vBIOS kit), so only releases that carry this edition's installer, <c>UnlockGPU-SemKit-Setup-*.exe</c>, are
/// considered. The app runs elevated: the installer is therefore kept in a folder only administrators can write to,
/// and is refused without a matching SHA-256.
/// </summary>
public sealed partial class UpdateService : IUpdateService, IDisposable
{
    /// <summary>GitHub repository (owner/name) the releases come from.</summary>
    public const string Repository = "lucasserafin94/Unlock-GPU-";
    /// <summary>Inno Setup AppId of this edition's installer (registry key of the installation).</summary>
    public const string InstallerAppId = "{6C1B6E0B-6F0E-4C57-9B1E-3A7D52C8F414}";
    /// <summary>A download with no data for this long is abandoned.</summary>
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(60);

    readonly HttpClient _http;
    readonly ILog _log;
    readonly Func<string> _createDownloadDir;
    readonly TimeSpan _stallTimeout;

    /// <summary>Creates the service.</summary>
    /// <param name="log">Log.</param>
    /// <param name="currentVersion">Running version (defaults to the assembly version).</param>
    /// <param name="handler">HTTP handler (tests).</param>
    /// <param name="createDownloadDir">Creates the download folder (tests); defaults to an administrators-only folder.</param>
    /// <param name="stallTimeout">Longest silence during a download (tests).</param>
    public UpdateService(ILog log, Version? currentVersion = null, HttpMessageHandler? handler = null,
        Func<string>? createDownloadDir = null, TimeSpan? stallTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        _createDownloadDir = createDownloadDir ?? CreateProtectedDirectory;
        _stallTimeout = stallTimeout ?? DefaultStallTimeout;
        CurrentVersion = currentVersion ?? Normalize(typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));
        _http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
        // Nome generico de cliente; nenhum dado do usuario vai para o GitHub.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("UnlockGPU-Updater", CurrentVersion.ToString(3)));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    /// <inheritdoc/>
    public Version CurrentVersion { get; }

    /// <inheritdoc/>
    public bool IsInstalledCopy => IsInstalledAt(Environment.ProcessPath, InstallDirectory());

    /// <summary>True when <paramref name="exePath"/> sits in <paramref name="installDir"/> and is safe to relaunch. Pure (tests).</summary>
    public static bool IsInstalledAt(string? exePath, string? installDir) =>
        exePath != null && installDir != null && IsPlainPath(exePath) && IsPlainPath(installDir)
        && string.Equals(Path.GetDirectoryName(exePath), installDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        var url = new Uri($"https://api.github.com/repos/{Repository}/releases?per_page=100");
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _log.Info("UPDATE no published release");
            return null;
        }
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var newest = ParseReleases(json);
        bool newer = newest != null && newest.Version > CurrentVersion;
        _log.Info($"UPDATE newest {newest?.Version.ToString() ?? "none"} (running {CurrentVersion}) -> {(newer ? "newer" : "up to date")}");
        return newer ? newest : null;
    }

    /// <summary>Newest release of this edition in the GitHub "list releases" JSON, or null. Pure (tests).</summary>
    public static UpdateInfo? ParseReleases(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        UpdateInfo? best = null;
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            var info = ParseRelease(release);
            if (info != null && (best == null || info.Version > best.Version)) best = info;
        }
        return best;
    }

    /// <summary>Null for drafts, pre-releases, tags without a version and releases without this edition's installer.</summary>
    static UpdateInfo? ParseRelease(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || IsTrue(root, "draft") || IsTrue(root, "prerelease")) return null;
        string tag = Str(root, "tag_name") ?? "";
        var version = ParseVersion(tag);
        if (version == null || !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var a in assets.EnumerateArray())
        {
            string? name = Str(a, "name");
            if (name == null || !InstallerPattern().IsMatch(name)) continue;
            string? digest = Str(a, "digest");
            string? sha = digest != null && DigestPattern().IsMatch(digest) ? digest["sha256:".Length..].ToLowerInvariant() : null;
            long size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? sz : 0;
            // As paginas saem do tag, nunca de um endereco livre no JSON.
            var page = new Uri($"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}");
            return new UpdateInfo(version, tag, Str(root, "body") ?? "", page, name, DownloadUrl(Str(a, "browser_download_url")), size, sha);
        }
        return null;
    }

    static Uri? DownloadUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith($"/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase) ? uri : null;

    /// <summary>"semkit-v4.4.0" / "v4.2.0" / "4.2" -> three-part version. Null when not a version.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var m = VersionPattern().Match(tag.Trim());
        if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int major)) return null;
        int minor = 0, build = 0;
        if (m.Groups[2].Success && !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out minor)) return null;
        if (m.Groups[3].Success && !int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out build)) return null;
        return new Version(major, minor, build);
    }

    static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    /// <inheritdoc/>
    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!update.CanInstall) throw new InvalidOperationException("The release has no verifiable installer.");
        string dir = _createDownloadDir();
        string file = Path.Combine(dir, Path.GetFileName(update.InstallerName!));
        try
        {
            string hash = await FetchAsync(update, file, progress, ct).ConfigureAwait(false);
            if (!string.Equals(hash, update.InstallerSha256, StringComparison.Ordinal))
                throw new InvalidDataException("The downloaded installer does not match the SHA-256 published on GitHub.");
            _log.Info($"UPDATE downloaded {update.InstallerName} ({hash})");
            return file;
        }
        catch
        {
            try { File.Delete(file); Directory.Delete(dir); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    async Task<string> FetchAsync(UpdateInfo update, string file, IProgress<double>? progress, CancellationToken ct)
    {
        // HttpClient.Timeout nao cobre o corpo da resposta: sem isto, uma conexao morta prenderia o atualizador para sempre.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_stallTimeout);
        try
        {
            using var resp = await _http.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? update.InstallerSize;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            var src = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using (src.ConfigureAwait(false))
            {
                var dst = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await using (dst.ConfigureAwait(false))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await src.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                    {
                        stall.CancelAfter(_stallTimeout);
                        await dst.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                        sha.AppendData(buffer, 0, read);
                        done += read;
                        if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
                    }
                }
            }
            if (update.InstallerSize > 0 && done != update.InstallerSize)
                throw new InvalidDataException($"Download incomplete: {done} of {update.InstallerSize} bytes.");
            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The download stopped receiving data.");
        }
    }

    /// <summary>New random folder that only administrators and SYSTEM can open, so nothing can swap the installer.</summary>
    static string CreateProtectedDirectory()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "UnlockGPU-update-" + Guid.NewGuid().ToString("N"));
        new DirectoryInfo(path).Create(security);
        return path;
    }

    /// <inheritdoc/>
    public void LaunchInstaller(string installerPath)
    {
        ArgumentNullException.ThrowIfNull(installerPath);
        if (!File.Exists(installerPath)) throw new FileNotFoundException("Installer not found.", installerPath);
        if (!IsInstalledCopy) throw new InvalidOperationException("Only the installed copy can update itself.");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), BuildCommand(installerPath, Environment.ProcessPath!))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the installer.");
        _log.Info($"UPDATE installer started: {Path.GetFileName(installerPath)}");
    }

    /// <summary>
    /// cmd.exe arguments: wait for this process to end, install silently in the same folder, reopen the app (the old
    /// version if setup failed, since Inno rolls back) and remove the download. Pure (tests).
    /// </summary>
    public static string BuildCommand(string installerPath, string exePath)
    {
        ArgumentNullException.ThrowIfNull(installerPath);
        ArgumentNullException.ThrowIfNull(exePath);
        if (!IsPlainPath(installerPath) || !IsPlainPath(exePath)) throw new InvalidOperationException("Unsupported characters in the path.");
        return $"/d /c ping.exe -n 3 127.0.0.1 >nul & start \"\" /wait \"{installerPath}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART " +
               $"/CLOSEAPPLICATIONS /DIR=\"{Path.GetDirectoryName(exePath)}\" & start \"\" \"{exePath}\" & rd /s /q \"{Path.GetDirectoryName(installerPath)}\"";
    }

    /// <summary>Absolute path without characters that cmd.exe would interpret.</summary>
    static bool IsPlainPath(string path) => Path.IsPathFullyQualified(path) && path.IndexOfAny(['"', '%', '&', '^', '|', '<', '>', '!', '\r', '\n']) < 0;

    /// <summary>
    /// Folder recorded by the installer, or null when this edition is not installed. HKLM only: the installer needs
    /// administrator rights, and HKCU could be written by any program of the user.
    /// </summary>
    static string? InstallDirectory()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + InstallerAppId + "_is1");
        return k?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc) ? loc.TrimEnd('\\') : null;
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool IsTrue(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    [GeneratedRegex(@"^(?:semkit-)?v?(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^UnlockGPU-SemKit-Setup-[0-9A-Za-z.\-]+\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}$", RegexOptions.IgnoreCase)]
    private static partial Regex DigestPattern();

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();
}
