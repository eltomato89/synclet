#!/usr/bin/env bash
# Runs desktop tasks on the Windows build server against the CURRENT working tree
# (tracked and untracked-but-not-ignored files, so uncommitted work can be tested):
#   apps/desktop/scripts/windows-remote.sh test [dotnet test args]
#   apps/desktop/scripts/windows-remote.sh test --project tests/Synclet.Sync.Core.Tests
#   apps/desktop/scripts/windows-remote.sh integration [dotnet test args]
#       Cloud Files tests (Synclet.Sync.Windows.Tests) in the user's interactive session (build.ps1 -Task integration);
#       the user must be logged on at the server
#   apps/desktop/scripts/windows-remote.sh publish   (self-contained publish, copied to apps/desktop/out/windows/)
#   apps/desktop/scripts/windows-remote.sh setup     (publish + Inno Setup installer, copied to apps/desktop/out/windows/Synclet-Setup-<version>.exe)
# Every dotnet call runs without MSBuild node reuse and is retried once on MSB4166 (build.ps1).
# SYNCLET_FAKE_MSB4166=1 is forwarded and simulates that crash on the first attempt of each dotnet call.
# SYNCLET_LIVE_URL and SYNCLET_LIVE_TOKEN are forwarded to `test` when set (live server tests).
# SKIP_TESTS=1 skips the test run before publish and setup.
# The tree is shipped to C:\src\synclet-build\<worktree folder name> (stable per worktree, so parallel
# worktrees do not collide). WIN_HOST (required) is the SSH destination of the server, "user@host".
# The server's SSH default shell is PowerShell 7; tar.exe is built in.
set -euo pipefail

# macOS tar would add AppleDouble "._*" files (they match *.csproj globs on the server).
export COPYFILE_DISABLE=1

fake=""
if [ "${SYNCLET_FAKE_MSB4166:-}" = 1 ]; then fake="\$env:SYNCLET_FAKE_MSB4166 = '1'; "; fi
cmd="${1:-}"
if [ $# -gt 0 ]; then shift; fi
case "$cmd" in
  test|integration|publish|setup) host="${WIN_HOST:?set WIN_HOST to the SSH destination of the Windows build server (user@host)}" ;;
esac

root="$(git rev-parse --show-toplevel)"
name="$(basename "$root")"
case "$name" in *[!A-Za-z0-9._-]*|"") echo "unsupported worktree folder name: $name" >&2; exit 2 ;; esac
dest="C:\\src\\synclet-build\\$name"

ship() {
  # Delete and re-extract: simplest way to also drop files removed locally. Files that are tracked but
  # deleted in the working tree are left out. The NuGet package cache is global on the server, so
  # restores stay fast; only bin/obj are rebuilt.
  (cd "$root" && git ls-files -z -co --exclude-standard |
    while IFS= read -r -d '' f; do if [ -e "$f" ] || [ -L "$f" ]; then printf '%s\0' "$f"; fi; done |
    tar --null -T - -cf -) |
    ssh "$host" "\$d = '$dest'; if (Test-Path \$d) { Remove-Item -Recurse -Force \$d }; New-Item -ItemType Directory -Force \$d | Out-Null; tar.exe -xf - -C \$d"
}

case "$cmd" in
  test)
    ship
    # The dotnet test arguments travel base64-encoded (newline-joined), see integration.
    b64=""
    if [ $# -gt 0 ]; then
      joined="$(printf '%s\n' "$@")"
      enc="$(printf '%s' "$joined" | base64 | tr -d '\n')"
      if [ -n "$enc" ]; then b64=" -TestArgs64 $enc"; fi
    fi
    # ssh returns the remote exit code; $LASTEXITCODE is propagated explicitly for pwsh.
    # SYNCLET_LIVE_URL / SYNCLET_LIVE_TOKEN (live server tests) are forwarded when set. They go through stdin, one
    # NAME=<base64> per line: a command line can be read by other processes and ends up in logs.
    envs=""
    for v in SYNCLET_LIVE_URL SYNCLET_LIVE_TOKEN; do
      if [ -n "${!v:-}" ]; then envs+="$v=$(printf '%s' "${!v}" | base64 | tr -d '\n')"$'\n'; fi
    done
    read_envs='foreach ($l in @($input)) { $n, $v = $l -split "=", 2; if ($v) { Set-Item "Env:$n" ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($v))) } }; '
    printf '%s' "$envs" |
      ssh "$host" "${read_envs}${fake}Set-Location '$dest\\apps\\desktop'; pwsh -NoProfile -File packaging\\windows\\build.ps1 -Task test$b64; exit \$LASTEXITCODE"
    ;;
  integration)
    ship
    # The dotnet test arguments travel base64-encoded (newline-joined), so no quoting has to survive two shells.
    b64=""
    if [ $# -gt 0 ]; then
      joined="$(printf '%s\n' "$@")"
      enc="$(printf '%s' "$joined" | base64 | tr -d '\n')"
      if [ -n "$enc" ]; then b64=" -TestArgs64 $enc"; fi
    fi
    ssh "$host" "${fake}Set-Location '$dest\\apps\\desktop'; pwsh -NoProfile -File packaging\\windows\\build.ps1 -Task integration$b64; exit \$LASTEXITCODE"
    ;;
  publish)
    ship
    skip=""
    if [ "${SKIP_TESTS:-0}" = 1 ]; then skip=" -SkipTests"; fi
    ssh "$host" "${fake}Set-Location '$dest\\apps\\desktop'; pwsh -NoProfile -File packaging\\windows\\build.ps1 -Task publish$skip; exit \$LASTEXITCODE"
    out="$root/apps/desktop/out/windows"
    # Extract aside and swap in only when complete: a failed copy keeps the previous output.
    mkdir -p "$root/apps/desktop/out"
    tmp="$(mktemp -d "$root/apps/desktop/out/.publish.XXXXXX")"
    trap 'rm -rf "$tmp"' EXIT
    ssh "$host" "tar.exe -cf - -C '$dest\\apps\\desktop\\out\\windows' ." | tar -xf - -C "$tmp"
    if [ ! -f "$tmp/Synclet.exe" ]; then echo "publish: Synclet.exe is missing from the copied output" >&2; exit 1; fi
    chmod 755 "$tmp"; rm -rf "$out"; mv "$tmp" "$out"
    echo "published to $out"
    ;;
  setup)
    ship
    skip=""
    if [ "${SKIP_TESTS:-0}" = 1 ]; then skip=" -SkipTests"; fi
    ssh "$host" "${fake}Set-Location '$dest\\apps\\desktop'; pwsh -NoProfile -File packaging\\windows\\build.ps1 -Task setup$skip; exit \$LASTEXITCODE"
    mkdir -p "$root/apps/desktop/out/windows"
    tmp="$(mktemp -d "$root/apps/desktop/out/.setup.XXXXXX")"
    trap 'rm -rf "$tmp"' EXIT
    ssh "$host" "tar.exe -cf - -C '$dest\\apps\\desktop\\out\\setup' ." | tar -xf - -C "$tmp"
    set -- "$tmp"/Synclet-Setup-*.exe
    if [ ! -f "$1" ]; then echo "setup: no Synclet-Setup-*.exe in the copied output" >&2; exit 1; fi
    # Only the setup exe is swapped in; the published app next to it stays.
    rm -f "$root"/apps/desktop/out/windows/Synclet-Setup-*.exe
    mv "$1" "$root/apps/desktop/out/windows/"
    echo "setup: $root/apps/desktop/out/windows/$(basename "$1")"
    ;;
  *)
    echo "usage: $0 test [dotnet test args] | integration [dotnet test args] | publish | setup" >&2
    exit 2
    ;;
esac
