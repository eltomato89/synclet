# ADR 0003: Desktop clients for Linux and Windows

- Status: accepted (2026-11-03)
- Implemented: the core and the Windows client (preview). **The Linux client is planned, not implemented:** only the
  libfuse3 binding (`Synclet.Sync.Linux`) and the spike that proved it exist. The daemon, its D-Bus interface, the
  connection between FUSE and the core, and the packages described below do not.

## Context
Synclet has a Mac client (File Provider), iOS and Android. Linux and Windows users should see their files and every
space they can access in the file manager, on demand like on the Mac: everything is listed, content loads when a
file is opened, folders can be kept offline. Linux has no placeholder API like File Provider or Cloud Files.

## Decision
- One shared core in C# on **.NET 10 (LTS)** for both platforms: API client, state database, transfers, conflicts.
- **Linux (planned):** a virtual file system through **libfuse3's low-level API**, bound with our own thin P/Invoke layer
  (no third-party binding). Inodes map to server items; requests are answered asynchronously so a slow download
  never blocks the file system. A `systemd --user` daemon owns the mounts; the UI talks to it over D-Bus.
- **Windows:** the Cloud Files API (placeholders, hydration on open, "Always keep on this device").
- **UI:** one Avalonia app for both platforms.
- The binding supports libfuse 3.14 to 3.18: it loads `libfuse3.so.4` (3.17+) or `libfuse3.so.3` and resolves
  `fuse_session_new@FUSE_3.0`; `struct stat` is written per architecture (x64 and arm64 differ).

## Consequences
- A spike (`apps/desktop/spike`) proved the binding on Ubuntu 24.04, Fedora 41, Debian 13 and a CachyOS/GNOME
  desktop (x64, arm64), including editor save patterns, read-only spaces, invalidation and clean unmounts.
- Saving through a temp file and rename changes the inode, as on any local file system. Server identity is
  tracked separately from inodes.
- GNOME treats a FUSE mount as local (`filesystem::remote` is false): Nautilus would download images to build
  thumbnails unless the client provides them.
- Nautilus gets no inotify events from FUSE: an open folder shows remote changes after a reload.
- Moving to the trash is not possible inside the mount; deletes go to the Synclet trash on the server.
- The Linux packages (planned) will depend on `fuse3` and ICU; no Flatpak/Snap.

## Core (`Synclet.Sync.Core`)
The platform-neutral core (`apps/desktop/src/Synclet.Sync.Core`) depends only on `Microsoft.Data.Sqlite`. The platforms
(FUSE, Cloud Files) plug in through `ISyncHost` and `ITokenVault`; per account `SyncAccountRuntime` ties the API client,
event stream, mirror, pins and upload queue together.

- **Lazy mirror.** Folders are loaded on first access (`/children`, 500 per page); only pinned subtrees are enumerated
  completely. External storage (NAS) can hold very many files; a full enumeration at sign-in would be too expensive.
  Changes follow the space cursor (`/changes`); `410 cursor_expired` re-lists the loaded folders.
- **No refresh token.** The device token never expires, so the core does not rotate tokens (the spec's token refresh is
  dropped, as in SyncletKit). After the device is registered the sign-in's refresh token is discarded and its session ended
  with `POST /api/auth/logout`. A `TokenRefresher` could be added later without changing an interface.
- **401.** A `401` without `device_revoked` sets the state to "sign-in required": data stays, work pauses (as on macOS).
  `401 device_revoked` signs the account out: the platform removes the mount or sync root, the token and the cache.
- **Write generation.** `MirrorSync` keeps a generation per item id for local writes (`ApplyAsync`). A drain whose data
  was fetched before such a write skips those ids instead of overwriting the local state, then refetches them with
  `GET /items/:id` after its commit (persistent pending set; dropped when the space is removed or on a permanent 4xx,
  transient errors are capped at 5 drains and reported as a problem).
- **Outbox delivery.** Host callbacks (`ISyncHost`) are queued while the state lock is held and delivered in order by a
  single consumer after it is released. Callbacks may re-enter the mirror (Cloud Files calls back on other threads). A
  callback that throws is reported as a `SyncProblem` and does not stop delivery. Remote changes are remembered in the
  transaction that stores the cursor (`pending_changes`) until the callback returned; what is left over is reported again
  at the next start. Platform handlers must never block on `StopAsync`.
- **Uploads.** Files up to 32 MiB go as one request, larger ones through tus in 16 MiB blocks. Failures back off
  (`min(2 s * 2^n, 300 s)`, 2 parallel). A missing connection, `5xx`, `408`, `423`, `429` and an unreadable local file are
  retried without limit, so a local edit is never dropped; after 10 attempts they are shown as a problem (a missing
  connection is not). When the event stream reconnects, waiting uploads are retried at once. `503 space_unavailable` and
  `507` are deferred every 300 s without limit and shown as a problem. Only a refusal of the upload itself is given up:
  at once for a permanent `4xx`, after 10 answers for a leftover `404`, `409` or `412`. A
  `412` keeps the local content as a conflict copy (`<name> (Konflikt <Gerät> <yyyy-MM-dd HH-mm>).<ext>`) and asks the
  platform to reload the server version (`UploadResult.ServerVersionOf`). Saving a file again during its upload supersedes
  the queue row: the old upload still completes and is applied to the mirror (its row stays until the `completed`
  callback ran), and the newer row is rebased onto the uploaded version. After a conflict it is not rebased and no reload
  is asked for (that would overwrite the newer save); the newer row conflicts with the server version on its own and
  gets its own conflict copy. Before a new file is sent, a name already taken in a listed folder is resolved from the
  mirror (same content: the existing item; other content: `onConflict: rename` at once), so a large file is not sent
  twice. Running uploads appear in `SyncStatus.Transfers` like downloads.
- **Own writes.** Changes the client applies from its own requests (`MirrorSync.ApplyAsync`: created folders, moves,
  deletes, finished uploads, conflict copies) reach `ISyncHost` with `ItemChange.Local = true`. The platform updates only
  metadata for them and never dehydrates or overwrites the local file; pins request no content for them. The server
  version after an upload conflict is the exception (`Local = false`): the platform fetches it, but before reloading it
  (`ServerVersionOf` or that non-local change) checks that the local file is unchanged (mtime and size against what it
  uploaded), so a save made meanwhile is not overwritten. A local move of a file into a pinned folder still requests
  its content (it may be dehydrated).
- **Structure changes with If-Match.** `MoveAsync` and `DeleteAsync` send the stored etag as `If-Match`. On `412` the
  server's current item is applied to the mirror (a remote change) and the error is rethrown. The Windows client then
  keeps a rename or move and sends it again on that state; a delete is given up and the item restored, as it is when the
  mirror already has a version that was never on this device.
- **HTTP.** `HttpClient.Timeout` (100 s) would kill 16–32 MiB bodies on a slow uplink. `SyncHttp.CreateClient()` (or
  `SyncHttp.Shared`) has no overall timeout, a 30 s connect timeout, pooled connections renewed every 5 min and an
  inactivity limit of 120 s per request (no header, no byte sent or received; progress restarts it). Platforms compose
  an account with `SyncAccountRuntime.Create` (or `SyncApiClient.Create`), which keeps the tus resume state in the
  account's `SyncStateDb` so interrupted large uploads resume after a restart.
- **Pins.** `PinManager` stores pins per item. `PinAsync` lists the pinned subtree once; the runtime calls
  `ExpandPinsAsync` after each drain (it lists newly appeared pinned folders and returns the files that need content, no
  fixpoint) and `CompletePinsAsync` at start to finish interrupted pins. Unpinning evicts nothing and never touches server data.
  Exclusions (`PinManager.Exclude`, "free up space" inside a pinned folder) cut a subtree out of a pin while the folder
  stays pinned for new files; the nearest pin or exclusion on the way up decides, and pinning lifts exclusions again.
- **Tests.** The unit tests run against an in-memory fake server on Linux and Windows. `LiveServerTests` run the client
  against a real server when `SYNCLET_LIVE_URL` and `SYNCLET_LIVE_TOKEN` are set (see `apps/desktop/README.md`).
