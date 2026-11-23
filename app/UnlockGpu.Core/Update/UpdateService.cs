using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using UnlockGpu.Core.Infrastructure;

namespace UnlockGpu.Core.Update;

/// <summary>A newer release found on GitHub.</summary>
/// <param name="Version">Release version (from the tag, e.g. v4.2.0 -> 4.2.0).</param>
/// <param name="Tag">Tag name as published.</param>
/// <param name="Notes">Release notes (may be empty).</param>
/// <param name="PageUrl">Release page in the browser.</param>
/// <param name="InstallerName">Installer asset file name, or null when the release has no installer.</param>
/// <param name="InstallerUrl">Installer download URL, or null.</param>
/// <param name="InstallerSize">Installer size in bytes (0 = unknown).</param>
/// <param name="InstallerSha256">Lower-case SHA-256 published by GitHub for the asset, or null.</param>
public sealed record UpdateInfo(Version Version, string Tag, string Notes, Uri PageUrl,
    string? InstallerName, Uri? InstallerUrl, long InstallerSize, string? InstallerSha256)
{
    /// <summary>True when the release can be installed automatically.</summary>
    public bool CanInstall => InstallerUrl != null && InstallerName != null;
}

/// <summary>Checks, downloads and installs updates.</summary>
public interface IUpdateService
{
    /// <summary>Version of the running app.</summary>
    Version CurrentVersion { get; }
    /// <summary>Asks GitHub for the latest release; returns it when it is newer than <see cref="CurrentVersion"/>.</summary>
    Task<UpdateInfo?> CheckAsync(CancellationToken ct);
    /// <summary>Downloads the installer (size and SHA-256 checked) and returns the local file.</summary>
    Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct);
    /// <summary>Starts the silent installer and, after it finishes, the new version. The caller must then exit.</summary>
    void LaunchInstaller(string installerPath);
}

/// <summary>
/// Updates from the project's GitHub Releases (public API, no account). Only the "latest" release is considered
/// (drafts and pre-releases are skipped by GitHub). The installer asset is <c>UnlockGPU-Setup-*.exe</c>, built by the
/// release workflow with Inno Setup; it is run silently in the existing install folder and the app is restarted.
/// </summary>
public sealed partial class UpdateService : IUpdateService, IDisposable
{
    /// <summary>GitHub repository (owner/name) the releases come from.</summary>
    public const string Repository = "lucasserafin94/Unlock-GPU-";
    /// <summary>Inno Setup AppId of the installer (registry key of the installation).</summary>
    public const string InstallerAppId = "{B7E3C2A4-9F1D-4E58-A6C0-2D4F8B9E1A35}";
    const string ExeName = "UnlockGPU.exe";

    readonly HttpClient _http;
    readonly ILog _log;
    readonly string _downloadDir;

    /// <summary>Creates the service.</summary>
    /// <param name="paths">App folders (downloads go to DataDir\updates).</param>
    /// <param name="log">Log.</param>
    /// <param name="currentVersion">Running version (defaults to the assembly version).</param>
    /// <param name="handler">HTTP handler (tests).</param>
    public UpdateService(AppPaths paths, ILog log, Version? currentVersion = null, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        _downloadDir = Path.Combine(paths.DataDir, "updates");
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
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        var url = new Uri($"https://api.github.com/repos/{Repository}/releases/latest");
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _log.Info("UPDATE no published release");
            return null;
        }
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var latest = ParseRelease(json);
        if (latest == null)
        {
            _log.Warn("UPDATE latest release has no version tag");
            return null;
        }
        bool newer = latest.Version > CurrentVersion;
        _log.Info($"UPDATE latest {latest.Version} (running {CurrentVersion}) -> {(newer ? "newer" : "up to date")}");
        return newer ? latest : null;
    }

    /// <summary>Parses the GitHub "release" JSON. Pure (tests). Null when the tag is not a version.</summary>
    public static UpdateInfo? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string tag = Str(root, "tag_name") ?? "";
        var version = ParseVersion(tag);
        if (version == null) return null;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;

        string page = Str(root, "html_url") ?? $"https://github.com/{Repository}/releases";
        string notes = Str(root, "body") ?? "";
        string? name = null, sha = null;
        Uri? download = null;
        long size = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string? n = Str(a, "name");
                if (n == null || !InstallerPattern().IsMatch(n)) continue;
                string? u = Str(a, "browser_download_url");
                if (u == null || !Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;
                name = n;
                download = uri;
                size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? sz : 0;
                string? digest = Str(a, "digest");
                if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    sha = digest["sha256:".Length..].ToLowerInvariant();
                break;
            }
        }
        return new UpdateInfo(version, tag, notes, new Uri(page), name, download, size, sha);
    }

    /// <summary>"v4.2.0" / "4.2" / "v4.2.0-beta" -> 4.2.0 (three parts). Null when not a version.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var m = VersionPattern().Match(tag.Trim());
        if (!m.Success) return null;
        int major = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        int minor = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        int build = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        return new Version(major, minor, build);
    }

    static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    /// <inheritdoc/>
    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!update.CanInstall) throw new InvalidOperationException("The release has no installer.");
        Directory.CreateDirectory(_downloadDir);
        foreach (string old in Directory.EnumerateFiles(_downloadDir))
        {
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        string file = Path.Combine(_downloadDir, Path.GetFileName(update.InstallerName!));
        string partial = file + ".partial";

        using (var resp = await _http.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? update.InstallerSize;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (src.ConfigureAwait(false))
            {
                var dst = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await using (dst.ConfigureAwait(false))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        sha.AppendData(buffer, 0, read);
                        done += read;
                        if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
                    }
                    if (update.InstallerSize > 0 && done != update.InstallerSize)
                        throw new InvalidDataException($"Download incomplete: {done} of {update.InstallerSize} bytes.");
                }
            }
            string hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (update.InstallerSha256 != null && !string.Equals(hash, update.InstallerSha256, StringComparison.Ordinal))
            {
                File.Delete(partial);
                throw new InvalidDataException("The downloaded installer does not match the SHA-256 published on GitHub.");
            }
            _log.Info($"UPDATE downloaded {update.InstallerName} ({hash})");
        }
        File.Move(partial, file, overwrite: true);
        return file;
    }

    /// <inheritdoc/>
    public void LaunchInstaller(string installerPath)
    {
        ArgumentNullException.ThrowIfNull(installerPath);
        if (!File.Exists(installerPath)) throw new FileNotFoundException("Installer not found.", installerPath);
        string dir = InstallDirectory();
        string exe = Path.Combine(dir, ExeName);
        // Instala em silencio na mesma pasta e, quando o instalador terminar, abre a versao nova.
        // O app ja roda como administrador, entao o instalador herda a elevacao (sem UAC).
        string script = string.Create(CultureInfo.InvariantCulture,
            $"/c start \"\" /wait \"{installerPath}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /DIR=\"{dir}\" & start \"\" \"{exe}\"");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), script)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the installer.");
        _log.Info($"UPDATE installer started: {Path.GetFileName(installerPath)} -> {dir}");
    }

    /// <summary>
    /// Where the app is installed: the folder recorded by the installer, else the installer's default
    /// (Program Files\Unlock GPU). A portable copy is therefore updated into the installed location.
    /// </summary>
    public static string InstallDirectory()
    {
        string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + InstallerAppId + "_is1";
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var k = root.OpenSubKey(key);
            if (k?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                return loc.TrimEnd('\\');
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unlock GPU");
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^UnlockGPU-Setup-.*\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerPattern();

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();
}
