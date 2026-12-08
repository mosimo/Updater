using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace R3d.Updater.Tests;

public class SemVerTests
{
    [Theory]
    [InlineData("1.2.3", "1.2.4")]
    [InlineData("v0.6.6", "0.6.10")]
    [InlineData("1.0.0-beta.1", "1.0.0")]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.10")]
    [InlineData("1.0.0-alpha", "1.0.0-beta")]
    [InlineData("1.1.2+abc123", "1.2.0")]
    public void Orders(string lower, string higher) => Assert.True(SemVer.Parse(lower) < SemVer.Parse(higher));

    [Fact] public void BuildMetadataIgnored() => Assert.Equal(SemVer.Parse("1.2.3+aaa"), SemVer.Parse("v1.2.3+bbb"));
    [Fact] public void ThreeAndFourPartsEqual() => Assert.Equal(SemVer.Parse("1.2.3"), SemVer.Parse("1.2.3.0"));
    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1.x")]
    [InlineData("1.2.3-")]
    public void Rejects(string s) => Assert.False(SemVer.TryParse(s, out _));
}

public class AssetSelectorTests
{
    private static GitHubAsset A(string n) => new() { Name = n };

    [Fact]
    public void PicksPlatformArchive()
    {
        var assets = new[] { A("SHA256SUMS.txt"), A("App-1.0.0-linux-x64.tar.gz"), A("App-1.0.0-win-x64.zip") };
        Assert.Equal("App-1.0.0-win-x64.zip", AssetSelector.PickArchive(assets, "1.0.0", "win-x64", null)!.Name);
        Assert.Equal("App-1.0.0-linux-x64.tar.gz", AssetSelector.PickArchive(assets, "1.0.0", "linux-x64", null)!.Name);
        Assert.Null(AssetSelector.PickArchive(assets, "1.0.0", "osx-arm64", null));
    }

    [Fact]
    public void PatternOverrides()
    {
        var assets = new[] { A("a.zip"), A("Special-1.0.0-win-x64.zip") };
        Assert.Equal("Special-1.0.0-win-x64.zip", AssetSelector.PickArchive(assets, "1.0.0", "win-x64", "Special-{version}-{rid}.zip")!.Name);
    }

    [Fact]
    public void SingleUnnamedArchiveAccepted() =>
        Assert.Equal("app.zip", AssetSelector.PickArchive([A("app.zip"), A("notes.txt")], "1.0.0", "win-x64", null)!.Name);

    [Fact]
    public void ChecksumLookup()
    {
        var hash = new string('a', 64);
        var sums = $"{hash}  App-1.0.0-win-x64.zip\n{new string('b', 64)} *other.zip\n";
        Assert.Equal(hash, AssetSelector.FindChecksum(sums, "App-1.0.0-win-x64.zip"));
        Assert.Equal(new string('b', 64), AssetSelector.FindChecksum(sums, "other.zip"));
        Assert.Null(AssetSelector.FindChecksum(sums, "missing.zip"));
    }
}

public class InstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "r3dupd-" + Guid.NewGuid().ToString("N"));
    public InstallerTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void SwapsFilesPreservesAndCleansUp()
    {
        var payload = Path.Combine(_root, "payload");
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(Path.Combine(payload, "Fonts"));
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(payload, "app.exe"), "new");
        File.WriteAllText(Path.Combine(payload, "Fonts", "f.ttf"), "font");
        File.WriteAllText(Path.Combine(payload, "settings.json"), "default");
        File.WriteAllText(Path.Combine(install, "app.exe"), "old");
        File.WriteAllText(Path.Combine(install, "settings.json"), "mine");

        Installer.Install(payload, install, ["settings.json"], null);

        Assert.Equal("new", File.ReadAllText(Path.Combine(install, "app.exe")));
        Assert.Equal("font", File.ReadAllText(Path.Combine(install, "Fonts", "f.ttf")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(install, "settings.json")));
        Assert.True(File.Exists(Path.Combine(install, "app.exe" + Installer.OldSuffix)));

        Installer.Cleanup(install);
        Assert.False(File.Exists(Path.Combine(install, "app.exe" + Installer.OldSuffix)));
    }

    [Fact]
    public void RollsBackWhenASwapFails()
    {
        var payload = Path.Combine(_root, "payload");
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(payload);
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(payload, "a.dll"), "new-a");
        File.WriteAllText(Path.Combine(payload, "b.dll"), "new-b");
        File.WriteAllText(Path.Combine(install, "a.dll"), "old-a");
        File.WriteAllText(Path.Combine(install, "b.dll"), "old-b");
        // A directory squatting on b's .r3dold name makes that rename fail after a.dll was already swapped.
        Directory.CreateDirectory(Path.Combine(install, "b.dll" + Installer.OldSuffix));
        File.WriteAllText(Path.Combine(install, "b.dll" + Installer.OldSuffix, "x"), "x");

        Assert.ThrowsAny<Exception>(() => Installer.Install(payload, install, [], null));

        Assert.Equal("old-a", File.ReadAllText(Path.Combine(install, "a.dll")));
        Assert.Equal("old-b", File.ReadAllText(Path.Combine(install, "b.dll")));
        Assert.False(File.Exists(Path.Combine(install, "a.dll" + Installer.NewSuffix)));
    }

    [Fact]
    public void FlattensSingleRootFolder()
    {
        var inner = Path.Combine(_root, "x", "App-1.0-win-x64");
        Directory.CreateDirectory(inner);
        File.WriteAllText(Path.Combine(inner, "app.exe"), "x");
        Assert.Equal(inner, Installer.PayloadRoot(Path.Combine(_root, "x")));
    }
}

/// <summary>Drives the whole flow against a fake GitHub API.</summary>
public class UpdateManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "r3dupd-" + Guid.NewGuid().ToString("N"));
    private readonly string _install;
    private readonly string _state;

    public UpdateManagerTests()
    {
        _install = Path.Combine(_root, "install");
        _state = Path.Combine(_root, "state");
        Directory.CreateDirectory(_install);
        File.WriteAllText(Path.Combine(_install, "app.exe"), "v1");
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static string Rid => AssetSelector.CurrentRid();

    internal static byte[] MakeZip(string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(text);
            }
            Add($"App-{version}-{Rid}/app.exe", "v" + version);
            Add($"App-{version}-{Rid}/Fonts/a.ttf", "font");
        }
        return ms.ToArray();
    }

    internal sealed class FakeGitHub(string tag, byte[] zip, bool badChecksum = false, bool withChecksum = true) : HttpMessageHandler
    {
        public string? LastAuth;
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            LastAuth = request.Headers.Authorization?.ToString();
            var path = request.RequestUri!.AbsolutePath;
            var version = tag.TrimStart('v');
            var zipName = $"App-{version}-{Rid}.zip";
            var hash = badChecksum ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
            var sums = $"{hash}  {zipName}\n";

            if (path.EndsWith("/releases/latest"))
            {
                var assets = new List<object> { new { id = 1, name = zipName, size = zip.Length } };
                if (withChecksum) assets.Add(new { id = 2, name = "SHA256SUMS.txt", size = sums.Length });
                var json = JsonSerializer.Serialize(new { tag_name = tag, body = "notes", draft = false, prerelease = false, assets });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            if (path.EndsWith("/assets/1")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
            if (path.EndsWith("/assets/2")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private UpdateManager Manager(FakeGitHub fake, string current = "1.0.0", bool requireChecksum = false) =>
        new(new UpdaterOptions
        {
            Repository = "me/App", Transport = UpdateTransport.GitHubApi,
            AppName = "App",
            CurrentVersion = current,
            Token = "tkn",
            InstallDirectory = _install,
            StateDirectory = _state,
            RequireChecksum = requireChecksum,
        }, new HttpClient(fake));

    [Fact]
    public async Task FindsDownloadsAndInstallsNewRelease()
    {
        var fake = new FakeGitHub("v1.1.0", MakeZip("1.1.0"));
        using var m = Manager(fake);
        // Events are posted to the test's synchronization context, so they may arrive after the awaited call returns.
        var seen = new TaskCompletionSource<UpdateInfo>();
        var ready = new TaskCompletionSource<StagedUpdate>();
        m.UpdateAvailable += (_, u) => seen.TrySetResult(u);
        m.UpdateReady += (_, s) => ready.TrySetResult(s);

        var info = await m.CheckAsync();
        Assert.NotNull(info);
        Assert.Equal("1.1.0", info!.Version.ToString());
        Assert.Equal("notes", info.Notes);
        Assert.Equal("Bearer tkn", fake.LastAuth);
        Assert.Same(info, await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        var staged = await m.DownloadAsync(info);
        Assert.Same(staged, await ready.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        m.Apply();
        Assert.Equal("v1.1.0", File.ReadAllText(Path.Combine(_install, "app.exe")));
        Assert.Equal("font", File.ReadAllText(Path.Combine(_install, "Fonts", "a.ttf")));
        Assert.Null(m.Staged);
        Assert.Empty(Directory.GetFiles(Path.Combine(_state, "downloads")));
    }

    [Fact]
    public async Task NoUpdateWhenCurrent()
    {
        using var m = Manager(new FakeGitHub("v1.0.0", MakeZip("1.0.0")));
        Assert.Null(await m.CheckAsync());
    }

    [Fact]
    public async Task NoUpdateWhenAheadOfRelease()
    {
        using var m = Manager(new FakeGitHub("v1.0.0", MakeZip("1.0.0")), current: "1.2.0+abc");
        Assert.Null(await m.CheckAsync());
    }

    [Fact]
    public async Task ChecksumMismatchIsRejectedAndNothingInstalled()
    {
        using var m = Manager(new FakeGitHub("v1.1.0", MakeZip("1.1.0"), badChecksum: true));
        var info = (await m.CheckAsync())!;
        var ex = await Assert.ThrowsAsync<UpdateException>(() => m.DownloadAsync(info));
        Assert.Contains("Checksum mismatch", ex.Message);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(_install, "app.exe")));
        Assert.Null(m.Staged);
    }

    [Fact]
    public async Task RequireChecksumRejectsReleaseWithoutOne()
    {
        using var m = Manager(new FakeGitHub("v1.1.0", MakeZip("1.1.0"), withChecksum: false), requireChecksum: true);
        var info = (await m.CheckAsync())!;
        await Assert.ThrowsAsync<UpdateException>(() => m.DownloadAsync(info));
    }

    [Fact]
    public async Task StagedUpdateSurvivesRestartAndInstallsOnStartup()
    {
        var fake = new FakeGitHub("v1.1.0", MakeZip("1.1.0"));
        using (var m = Manager(fake))
            await m.DownloadAsync((await m.CheckAsync())!);

        // A later run: OnStartup picks up the staged update. (It would then relaunch the app, so only test the loader via Start.)
        using var next = Manager(fake);
        var ready = new TaskCompletionSource<StagedUpdate>();
        next.UpdateReady += (_, s) => ready.TrySetResult(s);
        next.Start();
        await next.StopAsync();
        Assert.Equal("1.1.0", (await ready.Task.WaitAsync(TimeSpan.FromSeconds(10))).Version.ToString());
    }

    [Fact]
    public async Task BackgroundLoopDownloadsAutomatically()
    {
        var fake = new FakeGitHub("v2.0.0", MakeZip("2.0.0"));
        var tcs = new TaskCompletionSource<StagedUpdate>();
        using var m = new UpdateManager(new UpdaterOptions
        {
            Repository = "me/App", Transport = UpdateTransport.GitHubApi, AppName = "App", CurrentVersion = "1.0.0", Token = "t",
            InstallDirectory = _install, StateDirectory = _state, InitialDelay = TimeSpan.FromMilliseconds(10),
        }, new HttpClient(fake));
        m.UpdateReady += (_, s) => tcs.TrySetResult(s);
        m.Start();
        var staged = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await m.StopAsync();
        Assert.Equal("2.0.0", staged.Version.ToString());
    }

    [Fact]
    public async Task ApplyRefusedUnderDotnetHost()
    {
        // The test host is "dotnet testhost" so, without an explicit InstallDirectory, installing must be refused.
        var fake = new FakeGitHub("v1.1.0", MakeZip("1.1.0"));
        using var m = new UpdateManager(new UpdaterOptions
        {
            Repository = "me/App", Transport = UpdateTransport.GitHubApi, AppName = "App", CurrentVersion = "1.0.0", Token = "t", StateDirectory = _state,
        }, new HttpClient(fake));
        await m.DownloadAsync((await m.CheckAsync())!);
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            Assert.Throws<InvalidOperationException>(() => m.Apply());
    }
}

/// <summary>Runs the real git transport against a local repository standing in for GitHub.</summary>
public class GitTransportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "r3dgit-" + Guid.NewGuid().ToString("N"));
    private readonly string _install;
    private readonly string _state;
    private readonly string _origin;

    public GitTransportTests()
    {
        _install = Path.Combine(_root, "install");
        _state = Path.Combine(_root, "state");
        _origin = Path.Combine(_root, "origin");
        Directory.CreateDirectory(_install);
        File.WriteAllText(Path.Combine(_install, "app.exe"), "v1");
    }

    public void Dispose() => GitReleaseSource.DeleteDirectory(_root);

    private static bool Git(string cwd, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Builds the repo the release workflow would publish: an orphan branch with manifest.json, the package and its checksums.</summary>
    private bool PublishBranch(string tag, byte[]? zipOverride = null)
    {
        var version = tag.TrimStart('v');
        var zip = zipOverride ?? ZipFor(version);
        var zipName = $"App-{version}-{AssetSelector.CurrentRid()}.zip";
        Directory.CreateDirectory(_origin);
        File.WriteAllBytes(Path.Combine(_origin, zipName), zip);
        File.WriteAllText(Path.Combine(_origin, "SHA256SUMS.txt"), $"{Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant()}  {zipName}\n");
        File.WriteAllText(Path.Combine(_origin, "manifest.json"), JsonSerializer.Serialize(new
        {
            tag_name = tag, body = "git notes", draft = false, prerelease = false,
            assets = new object[] { new { name = zipName, size = zip.Length }, new { name = "SHA256SUMS.txt", size = 10 } },
        }));
        return Git(_origin, "init", "-q", "-b", "release-assets")
            && Git(_origin, "config", "uploadpack.allowFilter", "true")
            && Git(_origin, "config", "uploadpack.allowAnySHA1InWant", "true")
            && Git(_origin, "add", "-A")
            && Git(_origin, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "release");
    }

    private static byte[] ZipFor(string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using var w = new StreamWriter(zip.CreateEntry($"App-{version}/app.exe").Open());
            w.Write("v" + version);
        }
        return ms.ToArray();
    }

    private UpdateManager Manager(UpdateTransport transport = UpdateTransport.GitSsh, string? gitUrl = null) => new(new UpdaterOptions
    {
        Repository = "me/App", AppName = "App", CurrentVersion = "1.0.0", InstallDirectory = _install, StateDirectory = _state,
        Transport = transport, GitUrl = gitUrl ?? new Uri(_origin).AbsoluteUri,
        Token = "unused",
    }, new HttpClient(new FailingHandler()));

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task ChecksDownloadsAndInstallsOverGit()
    {
        if (!PublishBranch("v1.2.0")) return; // no git on this machine: nothing to test
        using var m = Manager();
        var info = await m.CheckAsync();
        Assert.Equal("1.2.0", info?.Version.ToString());
        Assert.Equal("git notes", info!.Notes);

        await m.DownloadAsync(info);
        m.Apply();
        Assert.Equal("v1.2.0", File.ReadAllText(Path.Combine(_install, "app.exe")));
    }

    [Fact]
    public async Task UpToDateOverGit()
    {
        if (!PublishBranch("v1.0.0")) return;
        using var m = Manager();
        Assert.Null(await m.CheckAsync());
    }

    [Fact]
    public async Task CorruptPackageOverGitIsRejected()
    {
        if (!PublishBranch("v1.2.0")) return;
        // Tamper with the package after the checksum was written.
        var zipName = $"App-1.2.0-{AssetSelector.CurrentRid()}.zip";
        File.WriteAllText(Path.Combine(_origin, zipName), "garbage");
        Assert.True(Git(_origin, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qam", "tamper"));
        using var m = Manager();
        var info = (await m.CheckAsync())!;
        await Assert.ThrowsAsync<UpdateException>(() => m.DownloadAsync(info));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(_install, "app.exe")));
    }

    [Fact]
    public async Task GitOnlyReportsUnreachableRepo()
    {
        using var m = Manager(gitUrl: new Uri(Path.Combine(_root, "nope")).AbsoluteUri);
        var ex = await Assert.ThrowsAsync<UpdateException>(() => m.CheckAsync());
        Assert.Contains("git", ex.Message);
    }

    [Fact]
    public async Task SecondHostOverGitWhenFirstIsUnreachable()
    {
        if (!PublishBranch("v1.2.0")) return;
        using var m = new UpdateManager(new UpdaterOptions
        {
            Repository = "me/App", AppName = "App", CurrentVersion = "1.0.0", InstallDirectory = _install, StateDirectory = _state,
            Transport = UpdateTransport.GitSsh,
            Hosts =
            [
                new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = "https://forge.test", GitUrl = new Uri(Path.Combine(_root, "nope")).AbsoluteUri },
                new ReleaseHost { Kind = ReleaseHostKind.GitHub, GitUrl = new Uri(_origin).AbsoluteUri },
            ],
        }, new HttpClient(new FailingHandler()));
        var info = await m.CheckAsync();
        Assert.Equal("1.2.0", info?.Version.ToString());
        await m.DownloadAsync(info!);
        m.Apply();
        Assert.Equal("v1.2.0", File.ReadAllText(Path.Combine(_install, "app.exe")));
    }

    [Fact]
    public async Task AutoFallsBackToApiWhenGitFails()
    {
        var fake = new UpdateManagerTests.FakeGitHub("v1.1.0", UpdateManagerTests.MakeZip("1.1.0"));
        using var m = new UpdateManager(new UpdaterOptions
        {
            Repository = "me/App", AppName = "App", CurrentVersion = "1.0.0", InstallDirectory = _install, StateDirectory = _state,
            Transport = UpdateTransport.Auto, GitUrl = new Uri(Path.Combine(_root, "nope")).AbsoluteUri, Token = "tkn",
        }, new HttpClient(fake));
        Assert.Equal("1.1.0", (await m.CheckAsync())?.Version.ToString());
    }
}

public class ReleaseNotesTests
{
    private static readonly string Install = """
        Self-contained builds: no .NET install needed.

        * **Windows (x64)**: unzip `TerminalClient-0.9.1-win-x64.zip` and run `TerminalClient.exe`.
        * **Linux (x64)**: `tar -xzf TerminalClient-0.9.1-linux-x64.tar.gz`, then run `./TerminalClient` in the extracted folder.

        The builds are not code-signed, so Windows SmartScreen may warn on first run.
        """.ReplaceLineEndings("\n");

    private static readonly string News = """
        * A long command that wraps over several rows now copies and pastes as one line.
        * After the window grows, the terminal keeps following new output instead of staying scrolled up.
        """.ReplaceLineEndings("\n");

    [Fact]
    public void HouseTemplateKeepsOnlyWhatsNew() =>
        Assert.Equal(News, ReleaseNotes.WhatsNew($"## What's new\n\n{News}\n\n---\n\n{Install}\n"));

    [Fact]
    public void PlainHeadingAndStarRuleWithCrLf() =>
        Assert.Equal(News, ReleaseNotes.WhatsNew($"What's new\r\n\r\n{News.Replace("\n", "\r\n")}\r\n\r\n***\r\n\r\n{Install}"));

    [Fact]
    public void EndsAtNextHeading() =>
        Assert.Equal(News, ReleaseNotes.WhatsNew($"# 1.2.0\n\n## What’s new\n{News}\n## Install\n{Install}"));

    [Fact] public void InstallTextOnlyGivesNull() => Assert.Null(ReleaseNotes.WhatsNew(Install));
    [Fact] public void EmptySectionGivesNull() => Assert.Null(ReleaseNotes.WhatsNew($"## What's new\n\n---\n{Install}"));
    [Fact] public void NoHeadingKeepsTextBeforeRule() => Assert.Equal(News, ReleaseNotes.WhatsNew($"{News}\n---\n{Install}"));
    [Fact] public void HandWrittenNotesKept() => Assert.Equal("Fixes a crash.", ReleaseNotes.WhatsNew("Fixes a crash.\n"));
    [Fact] public void NullBody() => Assert.Null(ReleaseNotes.WhatsNew(null));
}

/// <summary>Which ssh the git route runs (HIVE-3525: the user's core.sshCommand and Windows OpenSSH agent must be kept).</summary>
public class SshCommandTests
{
    private const string WinSsh = @"C:\Windows\System32\OpenSSH\ssh.exe";
    private static bool Exists(string _) => true;
    private static bool Missing(string _) => false;

    [Fact] public void LeavesUserGitSshCommandAlone() =>
        Assert.Null(GitReleaseSource.ChooseSshCommand("my-ssh", null, "ssh -i k", true, WinSsh, Exists));

    [Fact] public void LeavesUserGitSshAlone() =>
        Assert.Null(GitReleaseSource.ChooseSshCommand(null, "plink.exe", null, true, WinSsh, Exists));

    [Theory]
    [InlineData("ssh", "ssh -o BatchMode=yes")]
    [InlineData("C:/Windows/System32/OpenSSH/ssh.exe", "C:/Windows/System32/OpenSSH/ssh.exe -o BatchMode=yes")]
    [InlineData("\"C:\\Program Files\\OpenSSH\\ssh.exe\" -i key", "\"C:\\Program Files\\OpenSSH\\ssh.exe\" -i key -o BatchMode=yes")]
    [InlineData("  /usr/bin/ssh -F ~/.ssh/other  ", "/usr/bin/ssh -F ~/.ssh/other -o BatchMode=yes")]
    public void KeepsConfiguredSshAndAddsBatchMode(string configured, string expected) =>
        Assert.Equal(expected, GitReleaseSource.ChooseSshCommand(null, null, configured, true, WinSsh, Exists));

    [Theory]
    [InlineData("plink -batch")]
    [InlineData("\"C:\\Program Files\\PuTTY\\plink.exe\"")]
    [InlineData("/opt/wrap-ssh.sh")]
    public void LeavesOtherConfiguredProgramsToGit(string configured) =>
        Assert.Null(GitReleaseSource.ChooseSshCommand(null, null, configured, false, null, Exists));

    [Fact] public void WindowsUsesSystemOpenSsh() =>
        Assert.Equal("\"C:/Windows/System32/OpenSSH/ssh.exe\" -o BatchMode=yes",
            GitReleaseSource.ChooseSshCommand(null, null, null, true, WinSsh, Exists));

    [Fact] public void WindowsWithoutOpenSshFallsBackToGitsSsh() =>
        Assert.Equal("ssh -o BatchMode=yes", GitReleaseSource.ChooseSshCommand(null, null, null, true, WinSsh, Missing));

    [Fact] public void LinuxUsesSsh() =>
        Assert.Equal("ssh -o BatchMode=yes", GitReleaseSource.ChooseSshCommand(null, null, "", false, null, Exists));
}

/// <summary>Pinned SSH host keys (HIVE-3531): a new machine's first check must not need a manual "trust this host?".</summary>
public class SshHostKeyTests
{
    private const string WinSsh = @"C:\Windows\System32\OpenSSH\ssh.exe";
    private static bool Exists(string _) => true;

    [Fact] public void R3dcloudForgejoGetsBuiltInKeys()
    {
        var o = new UpdaterOptions { Repository = "R3dcloud/TerminalClient" };
        var host = ResolvedHost.From(ReleaseHost.Forgejo("https://git.r3dcloud.net", sshPort: 8722), o);
        Assert.NotNull(host.KnownHosts);
        Assert.Equal(ReleaseHost.R3dcloudSshHostKeys.Count, host.KnownHosts!.Count);
        Assert.All(host.KnownHosts, l => Assert.StartsWith("[git.r3dcloud.net]:8722 ", l));
        Assert.Contains(host.KnownHosts, l => l.Contains("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIDIqt8FdM82BSAkZOD3B7HVJAW7rhuulGHdKV75gLbFB"));
    }

    [Fact] public void ExplicitHostObjectGetsBuiltInKeysToo()
    {
        var h = new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = "https://git.r3dcloud.net", SshPort = 8722, Repository = "R3dcloud/TerminalClient" };
        Assert.NotNull(ResolvedHost.From(h, new UpdaterOptions { Repository = "x/y" }).KnownHosts);
    }

    [Fact] public void OtherHostsGetNoKeys()
    {
        var o = new UpdaterOptions { Repository = "a/b" };
        Assert.Null(ResolvedHost.From(ReleaseHost.Forgejo("https://git.example.com", sshPort: 8722), o).KnownHosts);
        Assert.Null(ResolvedHost.From(ReleaseHost.Forgejo("https://git.r3dcloud.net"), o).KnownHosts); // port 22 is another server
        Assert.Null(ResolvedHost.From(ReleaseHost.GitHub(), o).KnownHosts);
    }

    [Fact] public void OwnKeysAndOptOut()
    {
        var o = new UpdaterOptions { Repository = "a/b" };
        var own = ResolvedHost.From(new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = "https://git.example.com", SshHostKeys = ["ssh-ed25519 AAAAk", " ", "# note"] }, o);
        Assert.Equal(["git.example.com ssh-ed25519 AAAAk"], own.KnownHosts!);
        var off = new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = "https://git.r3dcloud.net", SshPort = 8722, SshHostKeys = [] };
        Assert.Null(ResolvedHost.From(off, o).KnownHosts);
    }

    [Theory]
    [InlineData("ssh://git@git.r3dcloud.net:8722/R3dcloud/X.git", "git.r3dcloud.net", 8722)]
    [InlineData("ssh://git@Git.Example.com/x/y.git", "git.example.com", 22)]
    [InlineData("git@github.com:owner/repo.git", "github.com", 22)]
    public void ParsesSshUrls(string url, string host, int port)
    {
        var ep = SshEndpoint.Parse(url);
        Assert.NotNull(ep);
        Assert.Equal(host, ep!.Host, ignoreCase: true);
        Assert.Equal(port, ep.Port);
    }

    [Theory]
    [InlineData("https://git.r3dcloud.net/R3dcloud/X.git")]
    [InlineData("/tmp/repo")]
    public void NonSshUrlsHaveNoEndpoint(string url) => Assert.Null(SshEndpoint.Parse(url));

    [Fact] public void BuiltCommandTrustsPinnedFileNextToUsersKnownHosts() =>
        Assert.Equal("ssh -o BatchMode=yes -o 'UserKnownHostsFile=~/.ssh/known_hosts ~/.ssh/known_hosts2 \"/home/u/.local/share/App/git-x.known_hosts\"'",
            GitReleaseSource.ChooseSshCommand(null, null, null, false, null, Exists, () => "/home/u/.local/share/App/git-x.known_hosts"));

    [Fact] public void WindowsPathIsQuotedForShAndSsh() =>
        Assert.Equal("\"C:/Windows/System32/OpenSSH/ssh.exe\" -o BatchMode=yes -o 'UserKnownHostsFile=~/.ssh/known_hosts ~/.ssh/known_hosts2 \"C:/Users/Jo O'\\''Neil/AppData/Local/App/git-x.known_hosts\"'",
            GitReleaseSource.ChooseSshCommand(null, null, null, true, WinSsh, Exists, () => @"C:\Users\Jo O'Neil\AppData\Local\App\git-x.known_hosts"));

    [Fact] public void UsersOwnSshSettingsAreNotTouched()
    {
        var called = false;
        string? Pin() { called = true; return "/p"; }
        Assert.Null(GitReleaseSource.ChooseSshCommand("my-ssh", null, null, false, null, Exists, Pin));
        Assert.Equal("ssh -i k -o BatchMode=yes", GitReleaseSource.ChooseSshCommand(null, null, "ssh -i k", false, null, Exists, Pin));
        Assert.False(called);
    }

    [Fact] public void NoPinnedFileNoOption() =>
        Assert.Equal("ssh -o BatchMode=yes", GitReleaseSource.ChooseSshCommand(null, null, null, false, null, Exists, () => null));

    [Fact] public void NeverTrustsAnyFirstKey() =>
        Assert.DoesNotContain("StrictHostKeyChecking", GitReleaseSource.ChooseSshCommand(null, null, null, true, WinSsh, Exists, () => "/p"));

    [Fact] public void UnknownHostKeySaysWhatToDo()
    {
        var msg = GitReleaseSource.DescribeFailure("clone", "Host key verification failed.\nfatal: Could not read from remote repository.", 128,
            "ssh://git@git.r3dcloud.net:8722/R3dcloud/X.git");
        Assert.StartsWith("Unknown SSH host key for git.r3dcloud.net port 8722: run ssh -p 8722 git@git.r3dcloud.net once", msg);
    }

    [Fact] public void ChangedHostKeyIsNamed() =>
        Assert.Contains("has changed", GitReleaseSource.DescribeFailure("clone",
            "@@@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @@@\nHost key verification failed.", 128, "git@github.com:a/b.git"));

    [Fact] public void OtherErrorsStayAsTheyWere() =>
        Assert.Equal("git clone failed: Permission denied (publickey).",
            GitReleaseSource.DescribeFailure("clone", "Permission denied (publickey).", 128, "git@github.com:a/b.git"));

    [Fact] public void PinnedFileIsWrittenNextToTheCloneFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "r3dupd-" + Guid.NewGuid().ToString("N"));
        try
        {
            var src = new GitReleaseSource("ssh://git@git.r3dcloud.net:8722/a/b.git", "release-assets", Path.Combine(dir, "git-x"), null, ["[h]:1 ssh-ed25519 AAAA"]);
            Assert.Equal(Path.Combine(dir, "git-x.known_hosts"), src.WritePinnedKnownHosts());
            Assert.Equal("[h]:1 ssh-ed25519 AAAA\n", File.ReadAllText(src.KnownHostsPath));
            Assert.Null(new GitReleaseSource("git@github.com:a/b.git", "release-assets", Path.Combine(dir, "git-y"), null).WritePinnedKnownHosts());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
