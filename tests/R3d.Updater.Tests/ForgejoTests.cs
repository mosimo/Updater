using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace R3d.Updater.Tests;

/// <summary>Forgejo releases, and several hosts tried in order (Forgejo first, GitHub as the fallback).</summary>
public class ForgejoTests : IDisposable
{
    private const string Forge = "https://forge.test";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "r3dforge-" + Guid.NewGuid().ToString("N"));
    private readonly string _install;
    private readonly string _state;

    public ForgejoTests()
    {
        _install = Path.Combine(_root, "install");
        _state = Path.Combine(_root, "state");
        Directory.CreateDirectory(_install);
        File.WriteAllText(Path.Combine(_install, "app.exe"), "v1");
    }

    public void Dispose() => GitReleaseSource.DeleteDirectory(_root);

    /// <summary>A Forgejo server: Gitea's release JSON under /api/v1, files served from each asset's browser_download_url.</summary>
    private sealed class FakeForgejo(string tag, byte[] zip) : HttpMessageHandler
    {
        public readonly List<string> Auth = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Auth.Add(request.Headers.Authorization?.ToString() ?? "");
            var path = request.RequestUri!.AbsolutePath;
            var zipName = $"App-{tag.TrimStart('v')}-{AssetSelector.CurrentRid()}.zip";
            var sums = $"{Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant()}  {zipName}\n";

            if (path == "/api/v1/repos/me/App/releases/latest")
            {
                var json = JsonSerializer.Serialize(new
                {
                    tag_name = tag, body = "forge notes", draft = false, prerelease = false,
                    assets = new object[]
                    {
                        new { id = 7, name = zipName, size = zip.Length, browser_download_url = $"{Forge}/me/App/releases/download/{tag}/{zipName}" },
                        new { id = 8, name = "SHA256SUMS.txt", size = sums.Length, browser_download_url = $"{Forge}/me/App/releases/download/{tag}/SHA256SUMS.txt" },
                    },
                });
                return Ok(new StringContent(json, Encoding.UTF8, "application/json"));
            }
            if (path == $"/me/App/releases/download/{tag}/{zipName}") return Ok(new ByteArrayContent(zip));
            if (path == $"/me/App/releases/download/{tag}/SHA256SUMS.txt") return Ok(new StringContent(sums));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Ok(HttpContent content) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    /// <summary>Sends each request to the fake for its host; a missing fake means the host cannot be reached.</summary>
    private sealed class Router(HttpMessageHandler? forge, HttpMessageHandler? github) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var target = request.RequestUri!.Host == "forge.test" ? forge : github;
            if (target is null) throw new HttpRequestException("No such host");
            return new HttpMessageInvoker(target).SendAsync(request, ct);
        }
    }

    private UpdateManager Manager(HttpMessageHandler router, IReadOnlyList<ReleaseHost>? hosts = null) => new(new UpdaterOptions
    {
        Repository = "me/App", AppName = "App", CurrentVersion = "1.0.0", InstallDirectory = _install, StateDirectory = _state,
        Transport = UpdateTransport.GitHubApi, Token = "gh",
        Hosts = hosts ?? [new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = Forge, Token = "fj" }, ReleaseHost.GitHub()],
    }, new HttpClient(router));

    [Fact]
    public async Task InstallsFromForgejo()
    {
        var forge = new FakeForgejo("v1.3.0", UpdateManagerTests.MakeZip("1.3.0"));
        using var m = Manager(new Router(forge, null));
        var info = await m.CheckAsync();
        Assert.Equal("1.3.0", info?.Version.ToString());
        Assert.Equal("forge notes", info!.Notes);

        await m.DownloadAsync(info);
        m.Apply();
        Assert.Equal("v1.3.0", File.ReadAllText(Path.Combine(_install, "app.exe")));
        Assert.All(forge.Auth, a => Assert.Equal("token fj", a));
    }

    [Fact]
    public async Task ForgejoIsAskedFirst()
    {
        var forge = new FakeForgejo("v1.3.0", UpdateManagerTests.MakeZip("1.3.0"));
        var github = new UpdateManagerTests.FakeGitHub("v1.9.0", UpdateManagerTests.MakeZip("1.9.0"));
        using var m = Manager(new Router(forge, github));
        Assert.Equal("1.3.0", (await m.CheckAsync())?.Version.ToString());
        Assert.Equal(0, github.Requests);
    }

    [Fact]
    public async Task FallsBackToGitHubWhenForgejoIsDown()
    {
        var github = new UpdateManagerTests.FakeGitHub("v1.1.0", UpdateManagerTests.MakeZip("1.1.0"));
        using var m = Manager(new Router(null, github));
        var info = await m.CheckAsync();
        Assert.Equal("1.1.0", info?.Version.ToString());
        await m.DownloadAsync(info!);
        Assert.Equal("Bearer gh", github.LastAuth);
    }

    [Fact]
    public async Task FallsBackToGitHubWhenRepoIsNotOnForgejoYet()
    {
        var github = new UpdateManagerTests.FakeGitHub("v1.1.0", UpdateManagerTests.MakeZip("1.1.0"));
        var forgeWithoutRepo = new FakeForgejo("v9.9.9", []);
        using var m = Manager(new Router(forgeWithoutRepo, github),
            [new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = Forge, Repository = "me/Missing", Token = "fj" }, ReleaseHost.GitHub()]);
        Assert.Equal("1.1.0", (await m.CheckAsync())?.Version.ToString());
    }

    [Fact]
    public async Task AllHostsDownNamesEach()
    {
        using var m = Manager(new Router(null, null));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => m.CheckAsync());
        Assert.Contains("forge.test (API)", ex.Message);
        Assert.Contains("GitHub (API)", ex.Message);
    }

    [Fact]
    public async Task HostsFileReplacesTheBuiltInList()
    {
        var forge = new FakeForgejo("v1.3.0", UpdateManagerTests.MakeZip("1.3.0"));
        var github = new UpdateManagerTests.FakeGitHub("v1.9.0", UpdateManagerTests.MakeZip("1.9.0"));
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, ReleaseHost.OverrideFileName), """
            // GitHub only, e.g. while the Forgejo server is down
            [ { "kind": "github" } ]
            """);
        using var m = Manager(new Router(forge, github));
        Assert.Equal("1.9.0", (await m.CheckAsync())?.Version.ToString());
        Assert.Empty(forge.Auth);
    }

    [Fact]
    public async Task BrokenHostsFileIsReported()
    {
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, ReleaseHost.OverrideFileName), """[ { "kind": "forgejo" } ]""");
        using var m = Manager(new Router(null, null));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => m.CheckAsync());
        Assert.Contains("url", ex.Message);
    }

    /// <summary>Answers each request with a function; records the Authorization header of each.</summary>
    private sealed class Lambda(Func<HttpRequestMessage, HttpResponseMessage?> answer, HttpMessageHandler? next = null) : HttpMessageHandler
    {
        public readonly List<(string Path, string Auth)> Seen = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString() ?? ""));
            var resp = answer(request);
            if (resp is not null || next is null) return Task.FromResult(resp ?? new HttpResponseMessage(HttpStatusCode.NotFound));
            return new HttpMessageInvoker(next).SendAsync(request, ct);
        }
    }

    private static HttpResponseMessage Redirect(string location, HttpStatusCode code = HttpStatusCode.MovedPermanently)
    {
        var r = new HttpResponseMessage(code);
        r.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return r;
    }

    /// <summary>A private repo moved from old/App to me/App: Forgejo answers 301, and without the token the new path is 404.</summary>
    private static Lambda MovedPrivateRepo(FakeForgejo forge) => new(req =>
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path.StartsWith("/api/v1/repos/old/App", StringComparison.Ordinal))
            return Redirect(path.Replace("/old/App", "/me/App") + req.RequestUri.Query);
        if (req.Headers.Authorization?.ToString() != "token fj") return new HttpResponseMessage(HttpStatusCode.NotFound);
        return null;
    }, forge);

    private static ReleaseHost MovedHost => new() { Kind = ReleaseHostKind.Forgejo, Url = Forge, Repository = "old/App", Token = "fj" };

    [Fact]
    public async Task MovedPrivateRepoKeepsTheTokenOnTheRedirect()
    {
        // The Terminal Client 0.9.7 fault: Repository "mosimo/TerminalClient" after the move to R3dcloud. HttpClient
        // dropped the token on Forgejo's 301, the private repo then answered 404 and that read as "no release".
        var forge = new FakeForgejo("v1.3.0", UpdateManagerTests.MakeZip("1.3.0"));
        var moved = MovedPrivateRepo(forge);
        var github = new UpdateManagerTests.FakeGitHub("v0.9.0", UpdateManagerTests.MakeZip("0.9.0"));
        var log = new List<string>();
        using var m = new UpdateManager(new UpdaterOptions
        {
            Repository = "me/App", AppName = "App", CurrentVersion = "1.0.0", InstallDirectory = _install, StateDirectory = _state,
            Transport = UpdateTransport.GitHubApi, Token = "gh", Hosts = [MovedHost, ReleaseHost.GitHub()], Log = log.Add,
        }, new HttpClient(new Router(moved, github)));

        var info = await m.CheckAsync();
        Assert.Equal("1.3.0", info?.Version.ToString());
        await m.DownloadAsync(info!);
        Assert.All(moved.Seen, s => Assert.Equal("token fj", s.Auth));
        Assert.Equal(0, github.Requests);
        Assert.Contains(log, l => l.Contains("/repos/old/App/releases/latest moved to /api/v1/repos/me/App/releases/latest"));
    }

    [Fact]
    public async Task RedirectToAnotherServerGetsNoToken()
    {
        var zip = UpdateManagerTests.MakeZip("1.3.0");
        var forge = new FakeForgejo("v1.3.0", zip);
        var withStorage = new Lambda(req => req.RequestUri!.AbsolutePath.EndsWith(".zip")
            ? Redirect("https://storage.test/blob/app.zip", HttpStatusCode.Found) : null, forge);
        var storage = new Lambda(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
        using var m = Manager(new Router(withStorage, storage));

        var info = await m.CheckAsync();
        await m.DownloadAsync(info!);
        Assert.Equal([("/blob/app.zip", "")], storage.Seen);
        Assert.All(withStorage.Seen, s => Assert.Equal("token fj", s.Auth));
    }

    [Fact]
    public async Task UnreadableForgejoIsNotReportedAsUpToDate()
    {
        // No Forgejo token for a private repo, and the GitHub mirror's releases are behind: an error, not "up to date".
        var forge = new FakeForgejo("v1.3.0", UpdateManagerTests.MakeZip("1.3.0"));
        var github = new UpdateManagerTests.FakeGitHub("v0.9.0", UpdateManagerTests.MakeZip("0.9.0"));
        using var m = Manager(new Router(MovedPrivateRepo(forge), github),
            [new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = Forge, Repository = "old/App", Token = "wrong" }, ReleaseHost.GitHub()]);

        var ex = await Assert.ThrowsAsync<UpdateException>(() => m.CheckAsync());
        Assert.Contains("Could not check forge.test", ex.Message);
        Assert.Contains("returned 404", ex.Message);
        Assert.Contains("0.9.0", ex.Message);
    }

    [Fact]
    public async Task ForgejoRepoWithoutReleasesFallsBackQuietly()
    {
        var empty = new Lambda(req => req.RequestUri!.AbsolutePath == "/api/v1/repos/me/App"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var github = new UpdateManagerTests.FakeGitHub("v1.0.0", UpdateManagerTests.MakeZip("1.0.0"));
        using var m = Manager(new Router(empty, github));
        Assert.Null(await m.CheckAsync()); // up to date with GitHub, and Forgejo answered: no error
        Assert.Equal(1, github.Requests);
    }

    [Fact]
    public void ForgejoDefaults()
    {
        var options = new UpdaterOptions { Repository = "mosimo/ScpClient" };
        var host = ResolvedHost.From(ReleaseHost.Forgejo("https://git.r3dcloud.net", sshPort: 8722), options);
        Assert.Equal("git.r3dcloud.net", host.Name);
        Assert.Equal("https://git.r3dcloud.net/api/v1/", host.ApiBaseUrl);
        Assert.Equal("ssh://git@git.r3dcloud.net:8722/mosimo/ScpClient.git", host.GitUrl);
        Assert.Equal("git@git.r3dcloud.net:mosimo/ScpClient.git", ResolvedHost.From(ReleaseHost.Forgejo("https://git.r3dcloud.net"), options).GitUrl);
    }

    [Fact]
    public void GitHubKeepsTheOldOptions()
    {
        var options = new UpdaterOptions { Repository = "mosimo/ScpClient", GitUrl = "git@example:x.git", Token = "t" };
        var host = ResolvedHost.From(Assert.Single(options.Hosts), options);
        Assert.Equal(ReleaseHostKind.GitHub, host.Kind);
        Assert.Equal("git@example:x.git", host.GitUrl);
        Assert.Equal("https://api.github.com/", host.ApiBaseUrl);
        Assert.Equal("t", host.Token);
        Assert.Equal("git@github.com:mosimo/ScpClient.git", ResolvedHost.From(ReleaseHost.GitHub(), new UpdaterOptions { Repository = "mosimo/ScpClient" }).GitUrl);
    }

    [Fact]
    public void EachHostCanUseItsOwnRepository()
    {
        // The apps' setup after the move: Forgejo has R3dcloud/Mqtt, the GitHub push mirror kept mosimo/R3dMqtt.
        var options = new UpdaterOptions
        {
            Repository = "R3dcloud/Mqtt",
            Hosts = [ReleaseHost.Forgejo("https://git.r3dcloud.net", sshPort: 8722), new ReleaseHost { Kind = ReleaseHostKind.GitHub, Repository = "mosimo/R3dMqtt" }],
        };
        var forgejo = ResolvedHost.From(options.Hosts[0], options);
        var github = ResolvedHost.From(options.Hosts[1], options);
        Assert.Equal("R3dcloud/Mqtt", forgejo.Repository);
        Assert.Equal("ssh://git@git.r3dcloud.net:8722/R3dcloud/Mqtt.git", forgejo.GitUrl);
        Assert.Equal("mosimo/R3dMqtt", github.Repository);
        Assert.Equal("git@github.com:mosimo/R3dMqtt.git", github.GitUrl);
    }
}
