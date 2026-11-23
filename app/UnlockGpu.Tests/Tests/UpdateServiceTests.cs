using System.Net;
using System.Security.Cryptography;
using System.Text;
using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Update;

namespace UnlockGpu.Tests;

/// <summary>GitHub release check, installer selection and verified download (fake HTTP, no network).</summary>
public sealed class UpdateServiceTests
{
    static readonly byte[] Payload = Encoding.ASCII.GetBytes("fake installer bytes");
    static readonly string PayloadSha = Convert.ToHexStringLower(SHA256.HashData(Payload));

    static string ReleaseJson(string tag, bool prerelease = false, string? sha = null, long? size = null, string assetName = "UnlockGPU-Setup-4.2.0.exe") =>
        $$"""
        {
          "tag_name": "{{tag}}",
          "html_url": "https://github.com/lucasserafin94/Unlock-GPU-/releases/tag/{{tag}}",
          "body": "notes",
          "draft": false,
          "prerelease": {{(prerelease ? "true" : "false")}},
          "assets": [
            { "name": "UnlockGPU-4.2.0-portable-win-x64.zip", "browser_download_url": "https://example.test/portable.zip", "size": 10 },
            { "name": "{{assetName}}", "browser_download_url": "https://example.test/setup.exe", "size": {{size ?? Payload.Length}}{{(sha == null ? "" : $", \"digest\": \"sha256:{sha}\"")}} }
          ]
        }
        """;

    sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static AppPaths TempPaths() => new(Path.Combine(Path.GetTempPath(), "ug-upd-" + Guid.NewGuid().ToString("N")));

    [Test]
    public void ParseVersion_AcceptsTagsWithAndWithoutPrefix()
    {
        Check.Equal(new Version(4, 2, 0), UpdateService.ParseVersion("v4.2.0"));
        Check.Equal(new Version(4, 2, 0), UpdateService.ParseVersion("4.2"));
        Check.Equal(new Version(5, 0, 1), UpdateService.ParseVersion("v5.0.1-beta"));
        Check.Equal((Version?)null, UpdateService.ParseVersion("latest"));
        Check.Equal((Version?)null, UpdateService.ParseVersion(""));
    }

    [Test]
    public void ParseRelease_PicksInstallerAndDigest_SkipsPrerelease()
    {
        var r = UpdateService.ParseRelease(ReleaseJson("v4.2.0", sha: PayloadSha))!;
        Check.Equal(new Version(4, 2, 0), r.Version);
        Check.Equal("UnlockGPU-Setup-4.2.0.exe", r.InstallerName);
        Check.Equal(PayloadSha, r.InstallerSha256);
        Check.True(r.CanInstall);
        Check.Equal((UpdateInfo?)null, UpdateService.ParseRelease(ReleaseJson("v4.3.0", prerelease: true)));
        var noInstaller = UpdateService.ParseRelease(ReleaseJson("v4.2.0", assetName: "something-else.exe"))!;
        Check.False(noInstaller.CanInstall);
    }

    [Test]
    public void Check_ReportsOnlyNewerVersions() => Check_ReportsOnlyNewerVersionsAsync().GetAwaiter().GetResult();

    static async Task Check_ReportsOnlyNewerVersionsAsync()
    {
        using var http = new FakeHttp(_ => Json(ReleaseJson("v4.2.0")));
        using var older = new UpdateService(TempPaths(), new MemoryLog(), new Version(4, 1, 0), http);
        using var same = new UpdateService(TempPaths(), new MemoryLog(), new Version(4, 2, 0), http);
        using var newer = new UpdateService(TempPaths(), new MemoryLog(), new Version(4, 3, 0), http);
        Check.Equal(new Version(4, 2, 0), (await older.CheckAsync(CancellationToken.None).ConfigureAwait(false))?.Version);
        Check.Equal((UpdateInfo?)null, await same.CheckAsync(CancellationToken.None).ConfigureAwait(false));
        Check.Equal((UpdateInfo?)null, await newer.CheckAsync(CancellationToken.None).ConfigureAwait(false));
        Check.True(http.Requests.All(u => u.AbsoluteUri == "https://api.github.com/repos/lucasserafin94/Unlock-GPU-/releases/latest"));
    }

    [Test]
    public void Check_NoReleaseYet_IsNotAnError() => Check_NoReleaseYet_IsNotAnErrorAsync().GetAwaiter().GetResult();

    static async Task Check_NoReleaseYet_IsNotAnErrorAsync()
    {
        using var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var svc = new UpdateService(TempPaths(), new MemoryLog(), new Version(4, 1, 0), http);
        Check.Equal((UpdateInfo?)null, await svc.CheckAsync(CancellationToken.None).ConfigureAwait(false));
    }

    [Test]
    public void Download_VerifiesShaAndSize() => Download_VerifiesShaAndSizeAsync().GetAwaiter().GetResult();

    static async Task Download_VerifiesShaAndSizeAsync()
    {
        using var http = new FakeHttp(req => req.RequestUri!.AbsolutePath.EndsWith("setup.exe", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) }
            : Json(ReleaseJson("v4.2.0", sha: PayloadSha)));
        var paths = TempPaths();
        using var svc = new UpdateService(paths, new MemoryLog(), new Version(4, 1, 0), http);
        var update = (await svc.CheckAsync(CancellationToken.None).ConfigureAwait(false))!;
        double last = 0;
        string file = await svc.DownloadAsync(update, new SyncProgress(p => last = p), CancellationToken.None).ConfigureAwait(false);
        Check.True(File.Exists(file));
        Check.Equal(PayloadSha, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))));
        Check.Equal(1.0, last);

        var tampered = update with { InstallerSha256 = new string('0', 64) };
        bool shaRejected = false;
        try { await svc.DownloadAsync(tampered, null, CancellationToken.None).ConfigureAwait(false); }
        catch (InvalidDataException) { shaRejected = true; }
        Check.True(shaRejected, "a SHA-256 mismatch must reject the installer");

        var truncated = update with { InstallerSha256 = null, InstallerSize = Payload.Length + 5 };
        bool sizeRejected = false;
        try { await svc.DownloadAsync(truncated, null, CancellationToken.None).ConfigureAwait(false); }
        catch (InvalidDataException) { sizeRejected = true; }
        Check.True(sizeRejected, "an incomplete download must be rejected");
        Check.False(Directory.EnumerateFiles(Path.Combine(paths.DataDir, "updates"), "*.exe").Any(), "rejected downloads leave no installer behind");
    }

    sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
