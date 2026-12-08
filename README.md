# R3d.Updater

A small .NET library that lets any app released on GitHub or a self-hosted Forgejo update itself. It checks the repo's latest release in the background, downloads the package for the current OS/architecture, verifies its SHA256, unpacks it, swaps the files into the app folder (with rollback) and restarts the app. Private repos work over the user's own SSH key (no token).

It is repo-agnostic: you pass `owner/name` and the hosts to look on, nothing is hard-coded to a specific app.

## What it expects from a release

- Tag is a version: `v1.2.3` (pre-release suffixes work; pre-releases are ignored unless you opt in).
- An archive asset per platform whose name contains the runtime id: `MyApp-1.2.3-win-x64.zip`, `MyApp-1.2.3-linux-x64.tar.gz` (`.zip`, `.tar.gz`, `.tgz`). If your names differ, set `AssetPattern`, e.g. `"MyApp-{version}-{rid}.zip"`.
- Optional `SHA256SUMS.txt` (`sha256sum` format). If present the download is verified; `RequireChecksum = true` makes it mandatory.
- The archive may have one top-level folder (`MyApp-1.2.3-win-x64/`); it is flattened into the app folder.
- Release notes: `UpdateInfo.Notes` holds only the "What's new" section (the text after a `What's new` heading, up to the first `---` rule), so the install instructions below the rule are not shown in the app. A body that is only the install instructions gives no notes. The full body is in `UpdateInfo.FullNotes`.

All the R3dcloud apps (TerminalClient, Mqtt, ScpClient and the rest) already release this way.

## Use it

Reference the `R3d.Updater` package. Every release tag publishes it to the NuGet feed on git.r3dcloud.net (no login needed to read). Add a `nuget.config` next to the `.slnx`; the source mapping makes `R3d.*` come only from that feed, so a package with the same name on nuget.org is never used:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="r3dcloud" value="https://git.r3dcloud.net/api/packages/R3dcloud/nuget/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
    <packageSource key="r3dcloud">
      <package pattern="R3d.*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

```bash
dotnet add src/MyApp package R3d.Updater --version 1.1.1
```

To work on the updater and an app together, clone this repo next to the app and swap the `PackageReference` for a `ProjectReference` to `src/R3d.Updater/R3d.Updater.csproj` locally (don't commit that).

```csharp
using R3d.Updater;

static class Program
{
    static readonly UpdaterOptions Updates = new()
    {
        Repository = "R3dcloud/Mqtt",
        // Avalonia: shut down gracefully instead of Environment.Exit
        // ExitAction = () => ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).Shutdown(),
    };

    [STAThread]
    public static void Main(string[] args)
    {
        // 1. First thing: clean up after the last update, and install one that was downloaded but not yet applied.
        if (UpdateManager.OnStartup(Updates)) return;

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }
}
```

Start the background loop once the UI exists (so events arrive on the UI thread):

```csharp
var updater = new UpdateManager(Updates);          // create on the UI thread
updater.UpdateReady += (_, staged) =>
{
    // show "Version X is ready - restart now?" and, on yes:
    updater.ApplyAndRestart();
    // or ignore it: it installs automatically the next time the app starts.
};
updater.Start();                                   // first check after 10 s, then every 6 h
```

Other entry points: `CheckAsync()`, `DownloadAsync(info)`, `Apply()` (no restart), `UpdateNowAsync()` (a "Check for updates" button), `SkipVersion(info)`, events `UpdateAvailable`, `DownloadProgress`, `Error`. Set `AutoDownload = false` to only be notified.

## Where releases come from: Forgejo first, GitHub as the fallback

`UpdaterOptions.Hosts` lists the places releases are published, in the order they are tried. The first host that has a release wins; a host that cannot be reached (server down, repo not moved yet, no SSH key) is skipped. The default is GitHub only, so apps that don't set it behave as before.

```csharp
static readonly UpdaterOptions Updates = new()
{
    Repository = "R3dcloud/Mqtt",
    // The R3dcloud apps publish only on git.r3dcloud.net.
    Hosts = [ReleaseHost.Forgejo("https://git.r3dcloud.net", sshPort: 8722)],
};
```

A host can use a different repository name from the others (for example a mirror under another name): `new ReleaseHost { Kind = ReleaseHostKind.GitHub, Repository = "owner/OtherName" }`.

For each host the transport (below) decides the route: git over SSH (`release-assets` branch), then the host's REST API.

| Host | git URL (default) | API |
| --- | --- | --- |
| `ReleaseHost.Forgejo(url, sshPort)` | `ssh://git@<host>:<sshPort>/owner/name.git` (`git@<host>:owner/name.git` on port 22) | `<url>/api/v1/repos/owner/name/releases/latest`; files from each asset's `browser_download_url` |
| `ReleaseHost.GitHub()` | `UpdaterOptions.GitUrl`, else `git@github.com:owner/name.git` | `UpdaterOptions.ApiBaseUrl` (`https://api.github.com/`) |

A `ReleaseHost` can also set its own `Repository`, `GitUrl`, `ApiBaseUrl` and `Token`.

**A repo that moved** (for example from `mosimo/` to the `R3dcloud` org): Forgejo and GitHub answer the old path with a redirect. The updater follows it and keeps the token while the redirect stays on the same server (before 1.2.0 the token was dropped, so a private repo looked like "no release"), and logs "… moved to …". Set the new path anyway, per host when the hosts differ: `new ReleaseHost { Kind = ReleaseHostKind.Forgejo, Url = "https://git.r3dcloud.net", SshPort = 8722, Repository = "R3dcloud/TerminalClient" }`.

**A host that cannot be asked is not "up to date":** when a host fails (no token for a private repo, server down) and the next host has nothing newer, `CheckAsync` throws an `UpdateException` naming the failed host, instead of returning null. A fallback mirror is often behind, so its answer alone does not prove there is no update.

**Changing the hosts without a rebuild:** put a `hosts.json` in the app's state folder (`<local app data>/R3dUpdater/<AppName>/hosts.json`), or in `<local app data>/R3dUpdater/hosts.json` for every app. It replaces the list compiled into the app:

```json
[
  { "kind": "forgejo", "url": "https://git.r3dcloud.net", "sshPort": 8722 },
  { "kind": "github" }
]
```

Fields: `kind` (`forgejo` or `github`), `url`, `sshPort`, `repository`, `gitUrl`, `apiBaseUrl`, `token`, `sshHostKeys`. A broken file is reported as an update error instead of being ignored.

**First SSH connection to a new host (host keys):** the updater runs ssh with `BatchMode=yes`, so it cannot answer "trust this host key?". So it carries the server's host keys: `ReleaseHost.SshHostKeys` (`"ssh-ed25519 AAAA…"` lines, as `ssh-keyscan` prints them without the host name). Left null, R3dcloud's Forgejo (`git.r3dcloud.net` port 8722) gets the built-in `ReleaseHost.R3dcloudSshHostKeys`; other hosts get none; an empty list turns pinning off. The keys are written to `<state folder>/git-<host>.known_hosts`, and the ssh command the updater builds gets `-o 'UserKnownHostsFile=~/.ssh/known_hosts ~/.ssh/known_hosts2 "<that file>"'`: keys the user already trusts still count, and a key that doesn't match is still refused. A user's own `GIT_SSH_COMMAND`, `GIT_SSH` or `core.sshCommand` is left alone (no pinning then). The updater never uses `StrictHostKeyChecking=accept-new` or `no`, which would trust whatever key a first connection gets. If ssh still rejects the host, the error says so ("Unknown SSH host key for git.r3dcloud.net port 8722: run ssh -p 8722 git@git.r3dcloud.net once …", or "… has changed …") instead of git's "Permission denied".

**If git.r3dcloud.net's SSH host key ever changes:** run `ssh-keyscan -p 8722 git.r3dcloud.net`, check each key's fingerprint (`ssh-keyscan -p 8722 git.r3dcloud.net | ssh-keygen -lf -`) against the server itself (`ssh-keygen -lf` on the host key `.pub` files that serve port 8722), replace the lines in `ReleaseHost.R3dcloudSshHostKeys` (`src/R3d.Updater/ReleaseHost.cs`, fingerprints in its comment), release the updater and bump the apps. Until an app has the new keys, its users get the "has changed" error and can accept the new key once by hand. Keep the server's host keys in a persistent volume so a rebuild doesn't regenerate them.

## Getting releases from a private repo: git over SSH (no token)

SSH access only covers git, not release downloads, so the release workflow also publishes each release to an orphan branch, `release-assets`, which holds `manifest.json` (same shape as a GitHub release: `tag_name`, `body`, `prerelease`, `assets[]`) plus the packages and `SHA256SUMS.txt`. It is force-pushed on every release, so the repo only ever carries the latest one. The updater clones that branch with the user's own `git` and SSH key:

- A check is a blobless shallow clone, so only `manifest.json` is fetched (a few KB).
- The package is fetched only when an update is downloaded.
- Nothing needs configuring beyond what `git clone git@github.com:owner/repo.git` (or the Forgejo SSH URL) already needs: git on PATH and an SSH key (or agent) with access to the repo. Key passphrases can't be prompted for, so use an agent.
- Which ssh runs: the same one as the user's own `git`. An existing `GIT_SSH_COMMAND` / `GIT_SSH` is left alone; a `core.sshCommand` in the git config is kept (with `-o BatchMode=yes` added when it is plain `ssh`; other programs such as plink are left to git). On Windows with neither, the system OpenSSH (`%SystemRoot%\System32\OpenSSH\ssh.exe`) is used when it is installed, so the Windows OpenSSH agent (Windows `ssh-agent`, 1Password, …) answers just as in the user's terminal; git's bundled ssh can't reach that agent (before 1.2.2 it was always used, and the check failed with "Permission denied").

Add the step from [docs/release-assets-step.yml](docs/release-assets-step.yml) to the end of the app's release workflow (it expects `dist/`, `notes.md` and `$TAG` as in the apps' existing workflows). It pushes to the server the workflow runs on, so the same step works in GitHub Actions and Forgejo Actions. When Forgejo push-mirrors the repo to GitHub, the branch reaches GitHub too, so apps that only know GitHub keep finding new releases over git.

`UpdaterOptions.Transport` picks the source:

| Value | Behaviour |
| --- | --- |
| `Auto` (default) | per host: git over SSH; if that fails, the host's REST API |
| `GitSsh` | git over SSH only |
| `GitHubApi` | REST API only (GitHub or Forgejo; the name is kept for compatibility) |

For the API route on a private repo a token is needed. GitHub: `ReleaseHost.Token`, `UpdaterOptions.Token`, env `UPDATER_GITHUB_TOKEN` / `GITHUB_TOKEN` / `GH_TOKEN`, `%LOCALAPPDATA%\R3dUpdater\token`, or `gh auth token`. Forgejo: `ReleaseHost.Token`, env `UPDATER_FORGEJO_TOKEN` / `FORGEJO_TOKEN`, or `%LOCALAPPDATA%\R3dUpdater\forgejo-token` (a Forgejo access token with `read:repository`). Neither is needed when the SSH route works.

## How the install works

Files are copied next to their targets as `*.r3dnew`, then each old file is renamed to `*.r3dold` and the new one renamed into place (Windows lets a running exe be renamed, not overwritten). If anything fails everything is rolled back. `*.r3dold` leftovers are removed by `OnStartup` on the next run. Restart launches the same executable with the same arguments; the new process waits for the old one to exit, so single-instance locks don't collide.

Things to know:

- Files that exist in the app folder but not in the update are left alone; use `PreservePaths` for files the update ships but must not overwrite.
- When the app runs as `dotnet app.dll` / `dotnet run`, installing is refused (the process path is the dotnet host) unless `InstallDirectory` is set.
- The install folder must be writable by the user (not `Program Files`).
- User data should live outside the app folder (as the current apps do).
- State (downloads, staged update) is under `%LOCALAPPDATA%\R3dUpdater\<AppName>`.

## Build and test

```bash
dotnet test
dotnet pack src/R3d.Updater -c Release -o artifacts
```

Pushing a tag `vX.Y.Z` builds the package and attaches the `.nupkg` to a release: `.github/workflows/` on GitHub, `.forgejo/workflows/` on Forgejo (Forgejo reads only `.forgejo/workflows/` when it exists, GitHub never reads it).
