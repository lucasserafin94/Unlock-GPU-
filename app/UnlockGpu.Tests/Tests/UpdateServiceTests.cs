using System.Net;
using System.Security.Cryptography;
using System.Text;
using UnlockGpu.Core.Update;

namespace UnlockGpu.Tests;

/// <summary>Release selection, verified download and the relaunch command (fake HTTP, no network, nothing is run).</summary>
public sealed class UpdateServiceTests : TempDirTest
{
    const string Repo = "https://github.com/lucasserafin94/Unlock-GPU-/releases/download/";
    static readonly byte[] Payload = Encoding.ASCII.GetBytes("fake installer bytes");
    static readonly string PayloadSha = Convert.ToHexStringLower(SHA256.HashData(Payload));

    static string Release(string tag, string asset, bool prerelease = false, string? sha = null, string? url = null) =>
        $$"""
        { "tag_name": "{{tag}}", "body": "notes", "draft": false, "prerelease": {{(prerelease ? "true" : "false")}},
          "html_url": "https://evil.test/page",
          "assets": [ { "name": "{{asset}}", "browser_download_url": "{{url ?? Repo + tag + "/" + asset}}", "size": {{Payload.Length}}{{(sha == null ? "" : $", \"digest\": \"sha256:{sha}\"")}} } ] }
        """;

    static string Ours(string version, bool prerelease = false) =>
        Release("semkit-v" + version, $"UnlockGPU-SemKit-Setup-{version}.exe", prerelease, PayloadSha);

    static string List(params string[] releases) => "[" + string.Join(",", releases) + "]";

    sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    /// <summary>Response body that never delivers data.</summary>
    sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    string DownloadDir() => Directory.CreateDirectory(Path.Combine(Root, "dl-" + Guid.NewGuid().ToString("N"))).FullName;

    UpdateService Create(string version, HttpMessageHandler http, TimeSpan? stall = null) =>
        new(Log, Version.Parse(version), http, DownloadDir, stall);

    [Test]
    public void ParseVersion_AcceptsTagsWithAndWithoutPrefix()
    {
        Check.Equal(new Version(4, 4, 0), UpdateService.ParseVersion("semkit-v4.4.0"));
        Check.Equal(new Version(4, 2, 0), UpdateService.ParseVersion("v4.2"));
        Check.Equal((Version?)null, UpdateService.ParseVersion("latest"));
        Check.Equal((Version?)null, UpdateService.ParseVersion("v99999999999999"));
        Check.Equal((Version?)null, UpdateService.ParseVersion(null));
    }

    [Test]
    public void OtherEdition_IsNeverOffered_EvenWithAHigherVersion()
    {
        string kit = Release("v9.9.9", "UnlockGPU-Setup-9.9.9.exe", sha: PayloadSha);
        Check.Equal((UpdateInfo?)null, UpdateService.ParseReleases(List(kit)));
        Check.Equal(new Version(4, 5, 0), UpdateService.ParseReleases(List(kit, Ours("4.4.0"), Ours("4.5.0"), Ours("4.6.0", prerelease: true)))!.Version);
    }

    [Test]
    public void Installer_NeedsDigestAndRepositoryUrl()
    {
        const string asset = "UnlockGPU-SemKit-Setup-4.5.0.exe";
        Check.True(UpdateService.ParseReleases(List(Ours("4.5.0")))!.CanInstall);
        Check.False(UpdateService.ParseReleases(List(Release("semkit-v4.5.0", asset)))!.CanInstall, "no digest");
        Check.False(UpdateService.ParseReleases(List(Release("semkit-v4.5.0", asset, sha: "zz")))!.CanInstall, "bad digest");
        foreach (string url in new[] { "https://evil.test/" + asset, "http://github.com/lucasserafin94/Unlock-GPU-/releases/download/x/" + asset, "https://github.com/other/repo/releases/download/x/" + asset })
            Check.False(UpdateService.ParseReleases(List(Release("semkit-v4.5.0", asset, sha: PayloadSha, url: url)))!.CanInstall, url);
        Check.Equal("github.com", UpdateService.ParseReleases(List(Ours("4.5.0")))!.PageUrl.Host);
    }

    [Test]
    public void Check_ReportsOnlyNewerVersions()
    {
        using var http = new FakeHttp(_ => new(HttpStatusCode.OK) { Content = new StringContent(List(Ours("4.4.0"))) });
        using var older = Create("4.3.0", http);
        using var same = Create("4.4.0", http);
        Check.Equal(new Version(4, 4, 0), older.CheckAsync(CancellationToken.None).GetAwaiter().GetResult()?.Version);
        Check.Equal((UpdateInfo?)null, same.CheckAsync(CancellationToken.None).GetAwaiter().GetResult());
        using var none = new FakeHttp(_ => new(HttpStatusCode.NotFound));
        using var svc = Create("4.3.0", none);
        Check.Equal((UpdateInfo?)null, svc.CheckAsync(CancellationToken.None).GetAwaiter().GetResult());
    }

    [Test]
    public void Download_VerifiesShaAndSize_AndCleansUpOnFailure()
    {
        using var http = new FakeHttp(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) });
        using var svc = Create("4.3.0", http);
        var update = UpdateService.ParseReleases(List(Ours("4.4.0")))!;
        string file = svc.DownloadAsync(update, null, CancellationToken.None).GetAwaiter().GetResult();
        Check.Equal(PayloadSha, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))));
        Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);

        Check.True(Throws<InvalidDataException>(() => svc.DownloadAsync(update with { InstallerSha256 = new string('0', 64) }, null, CancellationToken.None)), "SHA-256");
        Check.True(Throws<InvalidDataException>(() => svc.DownloadAsync(update with { InstallerSize = Payload.Length + 5 }, null, CancellationToken.None)), "size");
        Check.True(Throws<InvalidOperationException>(() => svc.DownloadAsync(update with { InstallerSha256 = null }, null, CancellationToken.None)), "no digest");
        Check.Equal(0, Directory.GetDirectories(Root, "dl-*").Length);
    }

    [Test]
    public void StalledDownload_TimesOut()
    {
        using var body = new StalledStream();
        using var http = new FakeHttp(_ => new(HttpStatusCode.OK) { Content = new StreamContent(body) });
        using var svc = Create("4.3.0", http, TimeSpan.FromMilliseconds(100));
        Check.True(Throws<TimeoutException>(() => svc.DownloadAsync(UpdateService.ParseReleases(List(Ours("4.4.0")))!, null, CancellationToken.None)));
    }

    [Test]
    public void OnlyTheInstalledCopy_CanUpdateItself()
    {
        const string dir = @"C:\Program Files\Unlock GPU SemKit";
        Check.True(UpdateService.IsInstalledAt(dir + @"\UnlockGPU.exe", dir + @"\"));
        Check.False(UpdateService.IsInstalledAt(@"D:\portable\UnlockGPU.exe", dir));
        Check.False(UpdateService.IsInstalledAt(dir + @"\UnlockGPU.exe", null));
        const string odd = @"C:\a & calc\b";
        Check.False(UpdateService.IsInstalledAt(odd + @"\UnlockGPU.exe", odd));
    }

    [Test]
    public void Command_RejectsPathsCmdWouldInterpret()
    {
        string ok = UpdateService.BuildCommand(@"C:\ProgramData\u\setup.exe", @"C:\Program Files\X\UnlockGPU.exe");
        Check.True(ok.Contains(@"/DIR=""C:\Program Files\X""", StringComparison.Ordinal));
        foreach (string bad in new[] { "C:\\x\" & calc & \"\\a.exe", @"C:\%TEMP%\a.exe", @"relative\a.exe" })
        {
            bool threw = false;
            try { UpdateService.BuildCommand(bad, @"C:\X\UnlockGPU.exe"); } catch (InvalidOperationException) { threw = true; }
            Check.True(threw, bad);
        }
    }

    static bool Throws<T>(Func<Task> action) where T : Exception
    {
        try { action().GetAwaiter().GetResult(); return false; }
        catch (T) { return true; }
    }
}
