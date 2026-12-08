using System.Text.Json;
using System.Text.Json.Serialization;

namespace R3d.Updater;

public enum ReleaseHostKind
{
    /// <summary>github.com (or GitHub Enterprise through <see cref="ReleaseHost.ApiBaseUrl"/>).</summary>
    GitHub,
    /// <summary>A Forgejo or Gitea server (Gitea-compatible API under <c>/api/v1</c>).</summary>
    Forgejo,
}

/// <summary>
/// One place releases are published. <see cref="UpdaterOptions.Hosts"/> lists them in the order they are tried, e.g.
/// the self-hosted Forgejo first and GitHub (a push mirror) as the fallback.
/// </summary>
public sealed class ReleaseHost
{
    public ReleaseHostKind Kind { get; init; }

    /// <summary>Web address of a Forgejo server, e.g. "https://git.r3dcloud.net". Not used for GitHub.</summary>
    public string? Url { get; init; }

    /// <summary>"owner/name" on this host. Defaults to <see cref="UpdaterOptions.Repository"/>.</summary>
    public string? Repository { get; init; }

    /// <summary>REST API root. Defaults to <see cref="UpdaterOptions.ApiBaseUrl"/> for GitHub and <c>{Url}/api/v1/</c> for Forgejo.</summary>
    public string? ApiBaseUrl { get; init; }

    /// <summary>Git URL for the SSH transport. Defaults to <c>git@github.com:owner/name.git</c>, or <c>ssh://git@{host}:{SshPort}/owner/name.git</c> for Forgejo.</summary>
    public string? GitUrl { get; init; }

    /// <summary>SSH port of a Forgejo server's git service. Default 22.</summary>
    public int SshPort { get; init; } = 22;

    /// <summary>
    /// API token with read access to the repo. When null: <see cref="UpdaterOptions.Token"/> and <see cref="TokenResolver"/> for GitHub,
    /// <see cref="TokenResolver.ResolveForgejo"/> for Forgejo.
    /// </summary>
    public string? Token { get; init; }

    /// <summary>
    /// The SSH server's host keys (<c>"ssh-ed25519 AAAA…"</c>, one per key type, as <c>ssh-keyscan</c> prints them without
    /// the host name), so the git route trusts the server on a machine whose <c>known_hosts</c> doesn't know it yet: ssh runs
    /// with BatchMode and can't ask "trust this host?". Null = the built-in keys for R3dcloud's Forgejo
    /// (<see cref="R3dcloudSshHostKeys"/>, git.r3dcloud.net port 8722) when <see cref="GitUrl"/> points there, otherwise none.
    /// An empty list turns pinning off. Used only when the updater builds the ssh command itself (not with the user's own
    /// GIT_SSH_COMMAND, GIT_SSH or core.sshCommand).
    /// </summary>
    public IReadOnlyList<string>? SshHostKeys { get; init; }

    /// <summary>Host name and SSH port of R3dcloud's Forgejo git service, whose keys are built in.</summary>
    public const string R3dcloudSshHost = "git.r3dcloud.net";
    public const int R3dcloudSshPort = 8722;

    /// <summary>
    /// Host keys of git.r3dcloud.net port 8722 (<c>ssh-keyscan -p 8722 git.r3dcloud.net</c>, checked against the server's
    /// fingerprints, HIVE-3531). ED25519 SHA256:MDb+Dpi8n+L0sKvWFJu0+zh+0XBA+TgWlOh8By6tQRY,
    /// ECDSA SHA256:XmkFr6eE5363ljWYCnSMMhx+KSXMg86DN7g2W5+piIY, RSA SHA256:nQ46QQTTHtTZW/xA+54iASEJtDa8o7ZpGJTEOkq5yPw.
    /// If the server's keys ever change, update these (README, "Host keys").
    /// </summary>
    public static readonly IReadOnlyList<string> R3dcloudSshHostKeys =
    [
        "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIDIqt8FdM82BSAkZOD3B7HVJAW7rhuulGHdKV75gLbFB",
        "ecdsa-sha2-nistp256 AAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlzdHAyNTYAAABBBJCRYGdwmmC3SRt56t+CLc82nAx0L40ba0ONsBi3pDEH46lLetp/euHZ88OIWMcojPKOUImrBrl8oFim4b/k8yY=",
        "ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABgQCNmxQnKNw0FGnHBTxO4bKtNV/SvOOV8ksHqsZfNPl3eizUd8OSUXNInspSFCmutr8vT5qh104YOTiIHxyaaWesCvfitol2s97k8quPQakCeNgC424M8QvIujlWGnn4kSVPrePdKHYmFYhS69FejZMMeGA0kewZiiNjTvswUCCJujURvwJZMd0Tc+xHCIZGIbawbMBwX/jyi9NDp1HsFjQEIt+o8lo8iZPeBEykPz1Sz61Zh4lySd/zLD1zH/D3FR/hsKe96j7o7Y1Xzu0Vp21G8i5N7fBMPoxMDd+JbpKlTuQaUP/fTw0B492htJmGsZiE4PC1LxYABh4ftu7gDQe7G4vpif56+A6I4+lmVLHaWTROmQv0fMkMtV00Y6N5FrCV67ESio1AvNCsZguDrRa/yllGQHbG5iE4T08eP3lM51ObL7texi3UhlEEyTKKaTCSeqTLJtbJOZxnjsI/zwwfH7GeOtZVTlocBxjzh+wbcaO1PKpLnaO8gyXowBKvNGU=",
    ];

    /// <summary>github.com, using the options' <see cref="UpdaterOptions.Repository"/>, <see cref="UpdaterOptions.GitUrl"/> and <see cref="UpdaterOptions.Token"/>.</summary>
    public static ReleaseHost GitHub() => new() { Kind = ReleaseHostKind.GitHub };

    /// <summary>A Forgejo server, e.g. <c>ReleaseHost.Forgejo("https://git.r3dcloud.net", sshPort: 8722)</c>.</summary>
    public static ReleaseHost Forgejo(string url, int sshPort = 22) => new() { Kind = ReleaseHostKind.Forgejo, Url = url, SshPort = sshPort };

    /// <summary>File name of the optional override, looked up in the app's state folder and then in the shared R3dUpdater folder.</summary>
    public const string OverrideFileName = "hosts.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Reads a host list such as <c>[{"kind":"forgejo","url":"https://git.r3dcloud.net","sshPort":8722},{"kind":"github"}]</c>.
    /// Returns null when the file is missing; throws <see cref="UpdateException"/> when it is unreadable.
    /// </summary>
    internal static IReadOnlyList<ReleaseHost>? LoadOverride(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var hosts = JsonSerializer.Deserialize<List<ReleaseHost>>(File.ReadAllText(path), Json);
            if (hosts is null || hosts.Count == 0) throw new UpdateException($"{path} lists no release hosts.");
            if (hosts.Any(h => h.Kind == ReleaseHostKind.Forgejo && string.IsNullOrWhiteSpace(h.Url) && string.IsNullOrWhiteSpace(h.ApiBaseUrl)))
                throw new UpdateException($"{path}: every Forgejo host needs a \"url\".");
            return hosts;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"Could not read {path}: {ex.Message}", ex);
        }
    }
}

/// <summary>A <see cref="ReleaseHost"/> with every default filled in. <paramref name="KnownHosts"/>: pinned <c>known_hosts</c> lines for the git URL's server.</summary>
internal sealed record ResolvedHost(string Name, ReleaseHostKind Kind, string Repository, string ApiBaseUrl, string GitUrl, string? Token,
    IReadOnlyList<string>? KnownHosts = null)
{
    public static ResolvedHost From(ReleaseHost h, UpdaterOptions o)
    {
        var repo = h.Repository ?? o.Repository;
        if (h.Kind == ReleaseHostKind.GitHub)
        {
            var ghGit = h.GitUrl ?? o.GitUrl ?? $"git@github.com:{repo}.git";
            return new("GitHub", h.Kind, repo, h.ApiBaseUrl ?? o.ApiBaseUrl, ghGit, h.Token ?? o.Token, KnownHostsFor(ghGit, h.SshHostKeys));
        }

        var web = h.Url ?? new Uri(new Uri(h.ApiBaseUrl!), "/").ToString();
        var uri = new Uri(web.EndsWith('/') ? web : web + "/");
        var git = h.GitUrl ?? (h.SshPort == 22 ? $"git@{uri.Host}:{repo}.git" : $"ssh://git@{uri.Host}:{h.SshPort}/{repo}.git");
        return new(uri.Host, h.Kind, repo, h.ApiBaseUrl ?? new Uri(uri, "api/v1/").ToString(), git, h.Token, KnownHostsFor(git, h.SshHostKeys));
    }

    /// <summary>
    /// <c>known_hosts</c> lines (<c>[host]:port keytype key</c>) pinning <paramref name="keys"/> for the git URL's server, or
    /// the built-in R3dcloud keys when <paramref name="keys"/> is null and the URL points at git.r3dcloud.net:8722.
    /// </summary>
    internal static IReadOnlyList<string>? KnownHostsFor(string gitUrl, IReadOnlyList<string>? keys)
    {
        if (SshEndpoint.Parse(gitUrl) is not { } ep) return null;
        keys ??= ep.Host.Equals(ReleaseHost.R3dcloudSshHost, StringComparison.OrdinalIgnoreCase) && ep.Port == ReleaseHost.R3dcloudSshPort
            ? ReleaseHost.R3dcloudSshHostKeys : null;
        var lines = keys?.Select(k => k.Trim()).Where(k => k.Length > 0 && !k.StartsWith('#')).Select(k => ep.KnownHostsPattern + " " + k).ToList();
        return lines is { Count: > 0 } ? lines : null;
    }
}

/// <summary>Host and port of an SSH git URL: <c>ssh://[user@]host[:port]/path</c> or scp-like <c>[user@]host:path</c>.</summary>
internal sealed record SshEndpoint(string Host, int Port)
{
    /// <summary>How <c>known_hosts</c> names this server: <c>host</c> on port 22, <c>[host]:port</c> otherwise.</summary>
    public string KnownHostsPattern => Port == 22 ? Host.ToLowerInvariant() : $"[{Host.ToLowerInvariant()}]:{Port}";

    public static SshEndpoint? Parse(string gitUrl)
    {
        if (gitUrl.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(gitUrl, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host)) return null;
            return new(u.Host, u.Port > 0 ? u.Port : 22);
        }
        if (gitUrl.Contains("://")) return null; // https:// etc.: no ssh
        var colon = gitUrl.IndexOf(':');
        if (colon <= 0) return null; // a local path
        var host = gitUrl[..colon];
        host = host[(host.LastIndexOf('@') + 1)..];
        return host.Length == 0 || host.Contains('/') ? null : new(host, 22);
    }
}
