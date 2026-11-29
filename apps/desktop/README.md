# Synclet desktop clients (Linux, Windows)

Work in progress. The Linux client will show your Synclet files and spaces as an on-demand file system
(FUSE), the Windows client through the Cloud Files API. Both share one .NET 10 core.
See [ADR 0003](../../docs/adr/0003-desktop-clients.md).

## Layout

| Path | Contents |
| --- | --- |
| `src/Synclet.Sync.Core` | Platform-neutral sync core (no platform APIs): naming rules, ignore rules, conflict names, space names, Windows name mapping; API client, state and engine follow |
| `src/Synclet.Sync.Linux` | libfuse3 low-level binding (P/Invoke): structures, session, dispatcher, `IFuseFileSystem` |
| `src/Synclet.Sync.Placeholders` | Platform-neutral placeholder logic (remote to local, local to remote, save patterns), tested with an in-memory file system |
| `src/Synclet.Sync.Windows` | Cloud Files API binding (Vanara), Windows only |
| `src/Synclet.Desktop.UI` | Avalonia UI shared by the Linux and Windows clients |
| `src/Synclet.Windows.App` | The Windows process (tray, engine in the same process), WinExe |
| `spike/Synclet.FuseSpike` | Mounts an in-memory tree through that binding; used to prove the approach |
| `tests/Synclet.Sync.Core.Tests` | Unit tests of the core; run on Linux and Windows |
| `tests/Synclet.Sync.Linux.Tests` | Struct layouts against the C headers, in-memory tree, real mounts |
| `tests/Synclet.Sync.Placeholders.Tests`, `tests/Synclet.Desktop.UI.Tests` | Platform-neutral; run on Linux and Windows |
| `tests/Synclet.Sync.Windows.Tests` | Windows only |
| `packaging/windows/build.ps1` | Windows build tasks (`test`, `publish`) |
| `scripts/` | `linux.sh` (build/test container with `/dev/fuse`), `windows-remote.sh` (tests on the Windows build server), `smoke.sh`, `distro-smoke.sh` |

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
exits with its exit code. Extra arguments go to `dotnet test`; `WIN_HOST` (default `jens@172.20.90.23`) selects the server:

```bash
apps/desktop/scripts/windows-remote.sh test --project tests/Synclet.Sync.Core.Tests
apps/desktop/scripts/windows-remote.sh integration   # Synclet.Sync.Windows.Tests in the logged-on user's desktop session (scheduled task)
apps/desktop/scripts/windows-remote.sh publish   # self-contained win-x64 publish into apps/desktop/out/windows/ (SKIP_TESTS=1 skips the tests)
```

The Windows projects (`Sync.Windows`, `Windows.App` and their tests) do not build on Linux: on Linux test the
neutral projects with `--project tests/<name>`; only Windows builds and tests the whole solution.

CI (`.github/workflows/desktop.yml`) runs `dotnet test` on Ubuntu 24.04 (platform-neutral projects and the Linux binding, with libfuse3) and Windows (whole solution).

Tests use Microsoft.Testing.Platform (`global.json`), so filters look like `dotnet test --filter-class '*MountTests'`.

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
