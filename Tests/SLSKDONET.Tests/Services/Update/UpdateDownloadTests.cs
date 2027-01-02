using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Services.Update;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.Services.Update;

/// <summary>An update is found in GitHub's real answer, and starts only when it is the published file.</summary>
public sealed class UpdateDownloadTests
{
    private static readonly byte[] Published = { 1, 2, 3, 4, 5 };
    private static readonly string Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Published)).ToLowerInvariant();

    [Fact]
    public async Task Check_ReadsGitHubsFieldNames_AndSaysWhoIsAsking()
    {
        var web = new FakeWeb(Release(Digest), Published);
        var update = await new GitHubUpdateService(new HttpClient(web), new Version(0, 5, 3)).CheckForUpdatesAsync(UpdateChannel.Stable);

        Assert.NotNull(update);
        Assert.Equal("v0.5.4", update!.TagName);
        Assert.Equal("https://github.com/x/releases/tag/v0.5.4", update.HtmlUrl);
        Assert.Equal(Digest, update.Installer!.Digest);
        Assert.Equal("ORBIT", web.UserAgent);
        Assert.Null(await new GitHubUpdateService(new HttpClient(web), new Version(0, 5, 4)).CheckForUpdatesAsync(UpdateChannel.Stable));
        Assert.Null(await new GitHubUpdateService(new HttpClient(web), new Version(0, 5, 3)).CheckForUpdatesAsync(UpdateChannel.Beta));
    }

    /// <summary>The numbers restarted at 0.2.0: August's v0.7.0-beta is older than 0.6.0, and isn't marked as a pre-release on GitHub.</summary>
    [Fact]
    public async Task Check_NeverOffersAReleaseFromBeforeTheNumbersRestarted()
    {
        static string One(string tag, string published, string early = "false") =>
            $$"""{"tag_name":"{{tag}}","name":"{{tag}}","prerelease":{{early}},"published_at":"{{published}}","html_url":"https://github.com/x/releases/tag/{{tag}}","assets":[]}""";
        async Task<string?> Check(UpdateChannel channel, params string[] releases) =>
            (await new GitHubUpdateService(new HttpClient(new FakeWeb($"[{string.Join(',', releases)}]", Published)), new Version(0, 6, 0)).CheckForUpdatesAsync(channel))?.TagName;

        string[] published =
        [
            One("v0.6.0", "2026-12-29T12:00:00Z"), One("models-2026-12-07", "2026-12-07T17:25:22Z"),
            One("v0.10.0-alpha", "2026-10-24T13:23:12Z", "true"), One("v0.7.0-beta", "2026-08-03T16:19:56Z"),
        ];
        foreach (var channel in Enum.GetValues<UpdateChannel>())
            Assert.Null(await Check(channel, published));

        string[] later = [One("v0.6.2-beta.1", "2027-01-20T12:00:00Z"), One("v0.6.1", "2027-01-10T12:00:00Z"), .. published];
        Assert.Equal("v0.6.1", await Check(UpdateChannel.Stable, later));
        Assert.Equal("v0.6.2-beta.1", await Check(UpdateChannel.Beta, later));
        Assert.Equal("v0.6.2-beta.1", await Check(UpdateChannel.Any, later));
    }

    [Fact]
    public async Task TheRightFile_IsStarted()
    {
        var (vm, opened) = await Download(Digest, Published);
        var path = Assert.Single(opened);
        try
        {
            Assert.Equal(Published, File.ReadAllBytes(path));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!)); // a folder of its own
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
        Assert.StartsWith("Checked", vm.StatusText);
    }

    [Fact]
    public async Task AnotherFile_IsDeletedAndNotStarted()
    {
        var (vm, opened) = await Download(Digest, new byte[] { 9, 9, 9 });
        Assert.Empty(opened);
        Assert.Contains("not the one that was published", vm.StatusText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("md5:0011")]
    [InlineData("sha256:nothex")]
    [InlineData("sha256:0011")]
    public async Task WithoutAUsableChecksum_TheReleasePageOpens(string? digest)
    {
        var (_, opened) = await Download(digest, Published);
        Assert.Equal("https://github.com/x/releases/tag/v0.5.4", Assert.Single(opened));
    }

    private static async Task<(UpdateViewModel Vm, List<string> Opened)> Download(string? digest, byte[] served)
    {
        var web = new FakeWeb(Release(digest), served);
        var opened = new List<string>();
        var vm = new UpdateViewModel(new GitHubUpdateService(new HttpClient(web), new Version(0, 5, 3)), web) { Open = opened.Add };
        await vm.CheckForUpdatesCommand.Execute();
        Assert.True(vm.UpdateAvailable, vm.StatusText);
        await vm.DownloadUpdateCommand.Execute();
        return (vm, opened);
    }

    /// <summary>One release as GitHub's API writes it, with a file for every system.</summary>
    private static string Release(string? digest)
    {
        var hash = digest is null ? "null" : $"\"{digest}\"";
        var files = new[] { "ORBIT-Setup-0.5.4-win-x64.exe", "ORBIT-0.5.4-osx-arm64.dmg", "ORBIT-0.5.4-osx-x64.dmg", "ORBIT-0.5.4-linux-x64.AppImage" }
            .Select(f => $$"""{"name":"{{f}}","size":5,"digest":{{hash}},"browser_download_url":"https://github.com/x/releases/download/v0.5.4/{{f}}"}""");
        return $$"""[{"tag_name":"v0.5.4","name":"ORBIT 0.5.4","prerelease":false,"draft":false,"published_at":"2026-12-20T16:56:35Z","html_url":"https://github.com/x/releases/tag/v0.5.4","assets":[{{string.Join(',', files)}}]}]""";
    }

    private sealed class FakeWeb(string releases, byte[] file) : HttpMessageHandler, IHttpClientFactory
    {
        public string? UserAgent { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var api = request.RequestUri!.Host == "api.github.com";
            if (api) UserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = api ? new StringContent(releases, System.Text.Encoding.UTF8, "application/json") : new ByteArrayContent(file),
            });
        }
    }
}
