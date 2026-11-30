#!/usr/bin/env bash
# Runs the desktop tests on the Windows build server against the CURRENT working tree
# (tracked and untracked-but-not-ignored files, so uncommitted work can be tested):
#   apps/desktop/scripts/windows-remote.sh test [dotnet test args]
#   apps/desktop/scripts/windows-remote.sh test --project tests/Synclet.Sync.Core.Tests
# The tree is shipped to C:\src\synclet-build\<worktree folder name> (stable per worktree, so parallel
# worktrees do not collide). WIN_HOST overrides the server (default jens@172.20.90.23).
# The server's SSH default shell is PowerShell 7; tar.exe is built in.
set -euo pipefail

# macOS tar would add AppleDouble "._*" files (they match *.csproj globs on the server).
export COPYFILE_DISABLE=1

host="${WIN_HOST:-jens@172.20.90.23}"
cmd="${1:-}"
[ $# -gt 0 ] && shift

root="$(git rev-parse --show-toplevel)"
name="$(basename "$root")"
case "$name" in *[!A-Za-z0-9._-]*|"") echo "unsupported worktree folder name: $name" >&2; exit 2 ;; esac
dest="C:\\src\\synclet-build\\$name"

ship() {
  # Delete and re-extract: simplest way to also drop files removed locally. Files that are tracked but
  # deleted in the working tree are left out. The NuGet package cache is global on the server, so
  # restores stay fast; only bin/obj are rebuilt.
  (cd "$root" && git ls-files -z -co --exclude-standard |
    while IFS= read -r -d '' f; do [ -e "$f" ] && printf '%s\0' "$f"; done |
    tar --null -T - -cf -) |
    ssh "$host" "\$d = '$dest'; if (Test-Path \$d) { Remove-Item -Recurse -Force \$d }; New-Item -ItemType Directory -Force \$d | Out-Null; tar.exe -xf - -C \$d"
}

case "$cmd" in
  test)
    ship
    args=""
    for a in "$@"; do args+=" '${a//\'/\'\'}'"; done
    # ssh returns the remote exit code; $LASTEXITCODE is propagated explicitly for pwsh.
    ssh "$host" "Set-Location '$dest\\apps\\desktop'; dotnet test$args; exit \$LASTEXITCODE"
    ;;
  *)
    echo "usage: $0 test [dotnet test args]" >&2
    exit 2
    ;;
esac
