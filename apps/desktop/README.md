# Synclet desktop clients (Linux, Windows)

The Windows client (preview) shows your Synclet files and spaces in Explorer through the Cloud Files API. A Linux client
with an on-demand file system (FUSE) on the same .NET 10 core is planned; so far only its libfuse3 binding and a spike exist.
See [ADR 0003](../../docs/adr/0003-desktop-clients.md).

## Layout

| Path | Contents |
| --- | --- |
| `src/Synclet.Sync.Core` | Platform-neutral sync core (no platform APIs): naming rules, API client (HTTP, tus, event stream), sign-in, accounts, SQLite state, lazy mirror, pins, upload queue and the per-account runtime `SyncAccountRuntime`; the platform plugs in through `ISyncHost` |
| `src/Synclet.Sync.Linux` | libfuse3 low-level binding (P/Invoke): structures, session, dispatcher, `IFuseFileSystem` |
| `src/Synclet.Sync.Placeholders` | Platform-neutral placeholder logic (remote to local, local to remote, save patterns), tested with an in-memory file system |
| `src/Synclet.Sync.Windows` | Cloud Files API binding (Vanara), Windows only |
| `src/Synclet.Desktop.UI` | Avalonia UI of the Windows client, platform-neutral so that a Linux client can share it |
| `src/Synclet.Windows.App` | The Windows process (tray, engine in the same process), WinExe |
| `spike/Synclet.FuseSpike` | Mounts an in-memory tree through that binding; used to prove the approach |
| `tests/Synclet.Sync.Core.Tests` | Unit tests of the core (in-memory fake server) and the live server tests; run on Linux and Windows |
| `tests/Synclet.Sync.Linux.Tests` | Tests the libfuse3 binding and the FUSE spike, not a Linux client (there is none yet): struct layouts against the C headers, in-memory tree, real mounts |
| `tests/Synclet.Sync.Placeholders.Tests`, `tests/Synclet.Desktop.UI.Tests` | Platform-neutral; run on Linux and Windows |
| `tests/Synclet.Sync.Windows.Tests` | Windows only |
| `packaging/windows/build.ps1` | Windows build tasks (`test`, `publish`, `setup`, `integration`); `Synclet.iss`: the Inno Setup 6 installer script |
| `tools/make-ico.py` | Rebuilds `Synclet.Windows.App/Assets/synclet.ico` (16, 32, 48, 64, 128, 256 px) from the macOS icon PNGs |
| `tools/check_skips.py` | CI: fails when a test was skipped that must run |
| `docs/windows-checklist.md` | Manual Explorer checklist for the Windows client (German) |
| `scripts/` | `linux.sh` (build/test container with `/dev/fuse`), `windows-remote.sh` (tests on the Windows build server), `smoke.sh`, `distro-smoke.sh` |

## Using the core

Platforms build one `SyncAccountRuntime` per account with `SyncAccountRuntime.Create(account, deviceToken, db, host,
ui, "Linux" | "Windows")`. It uses `SyncHttp.For(origin, certificate)` (no overall `HttpClient.Timeout`, 30 s connect timeout, 120 s
inactivity limit per request) and keeps the tus resume state in the account's `SyncStateDb`. Building
`SyncApiClient`/`EventStream` by hand needs `SyncHttp.CreateClient()` and `SyncApiClient.Create(..., db, ...)` for the
same reasons. In `ISyncHost.OnRemoteChanged`, changes with `ItemChange.Local` are the client's own writes: update
metadata only, never dehydrate or overwrite the local file.

**Certificates.** Every connection of an account goes through `SyncHttp.For(account.Origin, account.CertificateSha256)`: it
accepts what the system trusts or, for exactly that origin, the leaf certificate with the fingerprint the user accepted
(`accounts.json`). There is no switch that turns validation off, in no build. `SyncHttp.CheckCertificateAsync` is the first
contact without credentials; `LoginFlow.SignInAsync` takes the accepted fingerprint. A refused certificate during syncing sets
`SyncState.CertificateRefused` with a `certificate_refused` problem; polling goes on and resumes by itself once the
certificate is acceptable. Never create an `HttpClient` for a server by hand.

## Build and test

You need Docker; no local .NET is required. Everything runs in `mcr.microsoft.com/dotnet/sdk:10.0` with FUSE:

```bash
apps/desktop/scripts/linux.sh dotnet test                                  # native architecture
SYNCLET_PLATFORM=linux/amd64 apps/desktop/scripts/linux.sh dotnet test     # x64 under emulation
SYNCLET_DISTRO=debian13 apps/desktop/scripts/linux.sh dotnet test          # Debian 13, libfuse 3.17
```

On Windows (or any machine with the .NET 10 SDK), `dotnet build` and `dotnet test` in `apps/desktop` work
directly; tests that need FUSE or the libfuse3 headers are skipped there.

To run the tests on Windows from a Mac or Linux machine, `windows-remote.sh` ships the current working tree
(tracked and untracked files that are not ignored, so uncommitted work counts) over SSH to
`C:\src\synclet-build\<worktree folder>` on the build server, runs `dotnet test` there, streams the output and
exits with its exit code. Extra arguments go to `dotnet test`; set `WIN_HOST` to the server's SSH destination (`user@host`):

```bash
apps/desktop/scripts/windows-remote.sh test --project tests/Synclet.Sync.Core.Tests
SYNCLET_LIVE_URL=... SYNCLET_LIVE_TOKEN=... apps/desktop/scripts/windows-remote.sh test --project tests/Synclet.Sync.Core.Tests --filter-class '*LiveServerTests'
apps/desktop/scripts/windows-remote.sh integration   # Synclet.Sync.Windows.Tests in the logged-on user's desktop session (scheduled task)
apps/desktop/scripts/windows-remote.sh publish   # self-contained win-x64 publish into apps/desktop/out/windows/ (SKIP_TESTS=1 skips the tests)
apps/desktop/scripts/windows-remote.sh setup     # publish + Inno Setup: apps/desktop/out/windows/Synclet-Setup-<version>.exe
```

### Windows installer

`Synclet-Setup-<version>.exe` (version from `Directory.Build.props`) is an Inno Setup 6 per-user setup: no administrator
rights, installs to `%LOCALAPPDATA%\Programs\Synclet`, Start menu entry, optional autostart (`HKCU\...\Run\Synclet`; unchecked by default),
"Start Synclet" at the end. It is not code-signed yet (SmartScreen warns). Building needs Inno Setup 6 on the Windows
machine (`winget install JRSoftware.InnoSetup`; `build.ps1` finds `ISCC.exe` per user, in Program Files or on the PATH).
`build.ps1 -Task setup` writes it to `out/setup/` (CI uploads it from there); `windows-remote.sh setup` copies it to
`out/windows/` on your machine.

Uninstall quits the running app through its own switch (`Synclet.exe --quit`, by the app's per-user mutex, never by process
name), then asks whether to unregister the sync folders from Windows (`Synclet.exe --unregister-roots`: files that were only
online are removed, they stay on the server and come back as online-only files after a reinstall with the sign-in kept; files with local content stay as normal files; `--dry-run` only counts) and whether to remove the sign-in and local state (`%LOCALAPPDATA%\Synclet`). The cleanup never leaves the sync folder
(junctions and symbolic links inside it are not entered).
If the app does not quit, the uninstall aborts before anything is touched. An update over a running app restarts it (also
silently). A silent uninstall keeps both unless `/REMOVEROOTS` and `/REMOVEDATA` are passed:
`unins000.exe /VERYSILENT /REMOVEROOTS /REMOVEDATA`.

**Beta releases.** A Windows beta is a GitHub *pre-release* with the tag `windows-v<version>-beta.<n>` (for example
`windows-v0.1.0-beta.1`) whose only asset is the installer, uploaded as `Synclet-Setup.exe`. Pre-releases never become
the "latest" release, so the Mac and Android download links stay put; the tag does not match `v*`, so no server images
are built, and the DMG/APK release jobs skip it. For a new beta: set `<Version>`, run `scripts/windows-remote.sh setup`,
copy `out/windows/Synclet-Setup-<version>.exe` to `Synclet-Setup.exe` and create the pre-release from `main`
(`gh release create <tag> --prerelease --target main Synclet-Setup.exe`), then point `WINDOWS_SETUP_URL` in
`apps/site/src/config.ts` and the `windows-setup` links in `apps/site/index.html` at the new tag.

The Windows projects (`Sync.Windows`, `Windows.App` and their tests) do not build on Linux: on Linux test the
neutral projects with `--project tests/<name>`; only Windows builds and tests the whole solution.

CI (`.github/workflows/desktop.yml`) runs `dotnet test` on Ubuntu 24.04 (platform-neutral projects and the Linux binding, with libfuse3) and Windows (whole solution, including the real Cloud Files tests). A test that is skipped there without being on the allow-list of `tools/check_skips.py` fails the job.

## Windows client

Build, test and publish go through `packaging/windows/build.ps1` (on Windows) or `scripts/windows-remote.sh` (from a Mac or Linux machine, against the build server):

```bash
apps/desktop/scripts/windows-remote.sh test                # whole solution
apps/desktop/scripts/windows-remote.sh integration         # Cloud Files tests in the logged-on user's session
apps/desktop/scripts/windows-remote.sh publish             # self-contained win-x64 into apps/desktop/out/windows/
```

The build server occasionally loses MSBuild child nodes (`MSB4166`). `build.ps1` therefore runs every `dotnet build/test/publish` without node reuse (`-nodeReuse:false`, for `test` via `MSBUILDDISABLENODEREUSE=1` because Microsoft.Testing.Platform rejects the switch) and with `-p:UseSharedCompilation=false`; if the output still contains an `error MSB4166:` line, the same command is run exactly once more (the second run's exit code counts, and the log says so). `SYNCLET_FAKE_MSB4166=1` simulates the crash on the first attempt of each dotnet call to test that path.

The result of `publish` runs without an installed .NET runtime (`Synclet.exe`). The installer is built from `packaging/windows` (Inno Setup 6); see the `setup` task of `windows-remote.sh`. The installer is unsigned until a code-signing decision is made.

Where things live on a Windows machine:

| What | Where |
| --- | --- |
| Sync folder per account | `%USERPROFILE%\Synclet – <user>@<host>` (Sync-Root-ID `Synclet!<SID>!<Key16>`) |
| Logs (one file per day, 14 days) | `%LOCALAPPDATA%\Synclet\logs\synclet-YYYYMMDD.log` (`%TEMP%\Synclet-logs` if that is not writable) |
| Accounts and state | `%LOCALAPPDATA%\Synclet\` |
| Device tokens (DPAPI, current user) | `%LOCALAPPDATA%\Synclet\tokens\<Key16>.bin` |
| Autostart | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Synclet` |
| Sign-out backup | `%USERPROFILE%\Synclet – Gesichert <date time>` |

Explorer behaviour (icons, context menu, progress bar, Word and Excel) cannot be tested automatically: follow [docs/windows-checklist.md](docs/windows-checklist.md) at a Windows machine. The live server tests also run on the build server: start the throwaway stack on your machine bound to its LAN address, set `SYNCLET_LIVE_URL=http://<LAN IP>:<port>` (the tests do not go through `ServerUrl`, which allows plain `http` only for the machine itself) and `SYNCLET_LIVE_TOKEN`, and pass them to `windows-remote.sh test` as above, which forwards both variables.

Tests use Microsoft.Testing.Platform (`global.json`), so filters look like `dotnet test --filter-class '*MountTests'`.

## Live server tests

`LiveServerTests` in `tests/Synclet.Sync.Core.Tests` run the API client against a real Synclet server (account and
spaces, create/upload/replace/conflict/rename/delete with awkward names, the event stream, a 40 MiB tus upload) and the
account runtime (changes both ways, an edit conflict).
They are skipped unless both variables are set:

| Variable | Meaning |
| --- | --- |
| `SYNCLET_LIVE_URL` | Server origin without `/api`, e.g. `http://localhost:8080` (from the Linux container: `http://host.docker.internal:8080`) |
| `SYNCLET_LIVE_TOKEN` | A device token `syd_...` of the account to test with |

Every test works in its own folder `synclet-core-live-<guid>` of the personal space and deletes it, including its
trash entry, at the end, also when the test fails. Use a throwaway server, not one with data you care about.

`scripts/desktop-live-tests.sh` (repository root) does all of this: it builds a throwaway stack from the checkout, creates
the account and the token, runs the tests and removes everything. CI runs it for changes of the core and every night
(`.github/workflows/desktop-live.yml`).

By hand, a local server from a checkout (Docker; ports and project name are examples):

```bash
mkdir -p /tmp/synclet-live/{data,meta,teams}
cat > /tmp/synclet-live/env <<EOF
SYNCLET_DATA=/tmp/synclet-live/data
SYNCLET_META=/tmp/synclet-live/meta
SYNCLET_TEAMS=/tmp/synclet-live/teams
PUID=$(id -u)
PGID=$(id -g)
POSTGRES_PASSWORD=live
SYNCLET_PORT=18193
SYNCLET_SETUP_TOKEN=live
SYNCLET_TLS_PORT=18194
EOF
docker compose -p synclet-live -f deploy/compose.yml -f deploy/compose.build.yml \
  --env-file /tmp/synclet-live/env up -d --build

# first administrator and a device token (or: web app -> Settings -> Devices)
B=http://localhost:18193/api
AT=$(curl -s -X POST $B/setup -H 'content-type: application/json' \
  -d '{"setupToken":"live","username":"live","displayName":"Live","password":"a-long-password"}' | jq -r .accessToken)
export SYNCLET_LIVE_TOKEN=$(curl -s -X POST $B/sync/v1/devices -H "authorization: Bearer $AT" \
  -H 'content-type: application/json' \
  -d '{"name":"core-live","platform":"linux","appVersion":"0.0.0","installationId":"live-0001"}' | jq -r .token)
export SYNCLET_LIVE_URL=http://host.docker.internal:18193

apps/desktop/scripts/linux.sh dotnet test --project tests/Synclet.Sync.Core.Tests --filter-class '*LiveServerTests'
docker compose -p synclet-live down -v       # tear down
```

`linux.sh` passes both variables into the container. On Windows (or with a local SDK) set them and run the same
`dotnet test` directly. The conformance suite in `packages/sync-contract` obtains a token the same way (see its README).

## Try the spike

```bash
apps/desktop/scripts/linux.sh dotnet publish spike/Synclet.FuseSpike -c Release -r linux-x64 \
  --self-contained -p:PublishSingleFile=true -o out/linux-x64
# on a Linux machine with fuse3 and libicu:
./Synclet.FuseSpike ~/SyncletSpike          # Ctrl+C unmounts
./smoke.sh ~/SyncletSpike                   # in a second terminal
```

The mount shows `Meine Dateien` (writable) and `Team Foto` (read-only). `langsam.bin` answers every read after
2 s (`--read-delay-ms`). Commands on stdin, tab-separated: `add-remote <path> <text>`, `version <path>`, `id <path>`,
`quit`. `SYNCLET_FUSE_TRACE=1` logs every write-side operation to stderr.

`scripts/distro-smoke.sh ubuntu:24.04|fedora:41|debian:trixie` runs the published binary and the smoke test in a
clean container.
