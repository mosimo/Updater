using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace R3d.Updater;

/// <summary>Where releases come from. Two implementations: a host's REST API (GitHub or Forgejo; needs a token for private repos) and git over SSH.</summary>
internal interface IReleaseSource
{
    Task<GitHubRelease?> GetLatestAsync(bool includePrereleases, CancellationToken ct);
    Task<string> GetAssetTextAsync(GitHubAsset asset, CancellationToken ct);
    Task DownloadAssetAsync(GitHubAsset asset, Stream destination, Action<long, long>? progress, CancellationToken ct);
}

/// <summary>
/// Reads releases from an orphan git branch (default <c>release-assets</c>) that the release workflow force-pushes:
/// a <c>manifest.json</c> shaped like a GitHub release (tag_name, body, prerelease, assets[name,size]) next to the
/// package files. Uses the user's own git and SSH key, so no token is needed. Checking is cheap: a blobless shallow
/// clone fetches only the manifest; a package is fetched only when it is downloaded.
/// </summary>
internal sealed class GitReleaseSource(string url, string branch, string workDir, Action<string>? log) : IReleaseSource
{
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(20);

    public async Task<GitHubRelease?> GetLatestAsync(bool includePrereleases, CancellationToken ct)
    {
        DeleteDirectory(workDir);
        Directory.CreateDirectory(Path.GetDirectoryName(workDir)!);
        await GitAsync(["clone", "--quiet", "--depth", "1", "--filter=blob:none", "--no-checkout", "--single-branch", "--branch", branch, url, workDir],
            null, MetadataTimeout, ct).ConfigureAwait(false);

        var json = await GitAsync(["show", "HEAD:manifest.json"], workDir, MetadataTimeout, ct).ConfigureAwait(false);
        GitHubRelease? release;
        try { release = JsonSerializer.Deserialize<GitHubRelease>(json); }
        catch (JsonException ex) { throw new UpdateException($"The '{branch}' branch has an unreadable manifest.json.", ex); }
        if (release is null || string.IsNullOrEmpty(release.TagName))
            throw new UpdateException($"The '{branch}' branch has no release in its manifest.json.");
        if (release.Draft || (release.Prerelease && !includePrereleases)) return null;
        return release;
    }

    public Task<string> GetAssetTextAsync(GitHubAsset asset, CancellationToken ct) =>
        GitAsync(["show", "HEAD:" + asset.Name], workDir, MetadataTimeout, ct);

    public async Task DownloadAssetAsync(GitHubAsset asset, Stream destination, Action<long, long>? progress, CancellationToken ct)
    {
        // "git show" streams the blob's raw bytes and fetches it from the remote on demand.
        await GitAsync(["show", "HEAD:" + asset.Name], workDir, DownloadTimeout, ct, destination,
            done => progress?.Invoke(done, asset.Size)).ConfigureAwait(false);
    }

    private Lazy<Task<string?>>? _sshCommand;

    private async Task<string?> ResolveSshCommandAsync()
    {
        var configured = await ReadGitConfigAsync("core.sshCommand").ConfigureAwait(false);
        var command = ChooseSshCommand(Environment.GetEnvironmentVariable("GIT_SSH_COMMAND"), Environment.GetEnvironmentVariable("GIT_SSH"),
            configured, OperatingSystem.IsWindows(), WindowsOpenSshPath(), File.Exists);
        log?.Invoke(command is null ? "ssh: the user's own GIT_SSH_COMMAND / GIT_SSH" : "ssh: " + command);
        return command;
    }

    private static string? WindowsOpenSshPath()
    {
        var root = Environment.GetEnvironmentVariable("SystemRoot");
        return string.IsNullOrEmpty(root) ? null : Path.Combine(root, "System32", "OpenSSH", "ssh.exe");
    }

    /// <summary>
    /// The GIT_SSH_COMMAND to run git with, or null to leave git's own choice alone. GIT_SSH_COMMAND beats the user's
    /// <c>core.sshCommand</c>, so it must never replace one: a set environment variable is left as it is, a configured
    /// sshCommand is kept (with <c>-o BatchMode=yes</c> added when it is plain ssh). On Windows with neither, git's bundled
    /// ssh can't reach the Windows OpenSSH agent pipe (Windows ssh-agent, 1Password, …), so the system OpenSSH that the
    /// user's terminal runs is used when it is there.
    /// </summary>
    internal static string? ChooseSshCommand(string? envSshCommand, string? envSsh, string? configuredSshCommand,
        bool isWindows, string? windowsOpenSsh, Func<string, bool> fileExists)
    {
        const string batch = " -o BatchMode=yes";
        if (!string.IsNullOrEmpty(envSshCommand) || !string.IsNullOrEmpty(envSsh)) return null;
        if (!string.IsNullOrWhiteSpace(configuredSshCommand))
            return IsPlainSsh(configuredSshCommand) ? configuredSshCommand.Trim() + batch : null;
        if (isWindows && windowsOpenSsh is not null && fileExists(windowsOpenSsh))
            return "\"" + windowsOpenSsh.Replace('\\', '/') + "\"" + batch;
        return "ssh" + batch;
    }

    /// <summary>True when the command's program is OpenSSH's ssh (so it understands <c>-o</c>); plink, wrappers etc. are left alone.</summary>
    internal static bool IsPlainSsh(string command)
    {
        command = command.Trim();
        string program;
        if (command.Length > 0 && command[0] is '"' or '\'')
        {
            var end = command.IndexOf(command[0], 1);
            program = end < 0 ? command[1..] : command[1..end];
        }
        else
        {
            var space = command.IndexOf(' ');
            program = space < 0 ? command : command[..space];
        }
        var name = program.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        return name.Equals("ssh", StringComparison.OrdinalIgnoreCase) || name.Equals("ssh.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The value of a git config key as git sees it (system, global and, for a repo, local), or null when unset or git fails.</summary>
    private static async Task<string?> ReadGitConfigAsync(string key)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("config");
        psi.ArgumentList.Add("--get");
        psi.ArgumentList.Add(key);
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            try { await process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            var value = (await stdout.ConfigureAwait(false)).Trim();
            await stderr.ConfigureAwait(false);
            return process.ExitCode == 0 && value.Length > 0 ? value : null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or OperationCanceledException) { return null; }
    }

    private async Task<string> GitAsync(IReadOnlyList<string> args, string? cwd, TimeSpan timeout, CancellationToken ct,
        Stream? stdoutTo = null, Action<long>? copied = null)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0"; // never wait for a password nobody can type
        // Never block on a passphrase prompt either; the user's ssh-agent / unencrypted key is used as for any git command.
        _sshCommand ??= new Lazy<Task<string?>>(ResolveSshCommandAsync);
        if (await _sshCommand.Value.ConfigureAwait(false) is { } sshCommand)
            psi.Environment["GIT_SSH_COMMAND"] = sshCommand;

        log?.Invoke("git " + string.Join(' ', args.Select(a => a.Contains(url) ? "<repo>" : a)));
        Process process;
        try { process = Process.Start(psi) ?? throw new UpdateException("Could not start git."); }
        catch (Win32Exception ex) { throw new UpdateException("git is not installed (or not on PATH).", ex); }

        using (process)
        {
            var stdout = stdoutTo is null ? process.StandardOutput.ReadToEndAsync(ct) : CopyAsync(process.StandardOutput.BaseStream, stdoutTo, copied, ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested) throw;
                throw new UpdateException($"git timed out after {timeout.TotalSeconds:0}s.");
            }
            var output = await stdout.ConfigureAwait(false);
            var error = (await stderr.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0)
                throw new UpdateException($"git {args[0]} failed: {(error.Length > 0 ? error : "exit code " + process.ExitCode)}");
            return output;
        }
    }

    private static async Task<string> CopyAsync(Stream from, Stream to, Action<long>? copied, CancellationToken ct)
    {
        var buf = new byte[81920];
        long total = 0;
        int n;
        while ((n = await from.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
            copied?.Invoke(total);
        }
        return "";
    }

    /// <summary>Git marks pack files read-only, which makes a plain recursive delete fail on Windows.</summary>
    internal static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
