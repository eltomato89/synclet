# SyncletKit

Portable core of the native Synclet clients: the macOS menu bar app and File Provider
extension (`apps/macos`) and the iOS app with its extensions (`apps/ios`).

Implements the Synclet Sync API (`docs/sync/SYNC_API.md`).

## Layout

```
Sources/SyncletKit/
  API/           SyncAPIClient (Sync API v1 below <origin>/api/sync/v1), SyncAPIError,
                 AuthAPI (PKCE browser login, code exchange, device registration)
  Models/        SyncModels: SyncItem, SyncAccount (+ spaces), SyncSpace, changes, devices, tokens
  FileProvider/  SyncletReplicatedExtension (base class of the extension), FileProviderEnumerator,
                 TopLevelEnumerator, FileProviderItem, SpaceLayout (virtual top level),
                 ItemMapping, ErrorMapping, ConflictNaming, ErrorLog (problems for the app's list)
  Transfer/      TransferEngine (≤ 32 MiB single request – POST upload / PUT replace; above tus,
                 replace with itemId + ifMatch),
                 TusUploader (tus 1.0, 16 MiB chunks sent from a file), UploadStateStore (resume state),
                 RangeDownloader (streamed, resumable downloads)
  Upload/        UploadQueue (app + share extension), BackgroundUploader (background URLSession; after a
                 lost answer it looks for the published file before uploading again)
  Pinning/       PinStore (offline pins per account/space), PinPolicy (content policy decision),
                 ParentMap (folder → parent, first-level ancestor), PinResolver (policy per item,
                 PinWorkQueue: persistent, bounded re-reports), PinningState (flock,
                 PinnedContentLedger, PinnedDownloadQueue for the app)
  Credentials/   CredentialStore (device tokens in the shared keychain), SecureStorage
  Account/       AccountManager (add/remove accounts and domains), PreservedFolder (changes kept at a
                 sign-out), AccountStore (JSON in the app group), InstallationID, ServerURL
  Resources/     en + de strings
Tests/SyncletKitTests/   XCTest suite with a URLProtocol stub (no server needed)
```

Key rules:

- Account key = `SyncAccount.organizationId` (`<serverId>:<userId>`); File Provider domain
  identifier and state directory = the first 16 hex characters of `sha256(accountKey)`.
- App group layout: `accounts/<key16>/account.json`, per-space state in
  `accounts/<key16>/spaces/<spaceId>/`.
- The root container lists one read-only folder per space (`space:<id>`); a space folder shows
  the children of the space's `rootId`. Server ids below stay unchanged.
- Unfinished tus uploads are remembered in `accounts/<key16>/uploads/<sha256(item + content version)>.json`
  (dropped after 24 h, like on the server).
- The extension reads `SyncletAppGroup` and `SyncletKeychainAccessGroup` from its Info.plist.

## Testing

```bash
cd apps/apple/SyncletKit && swift test
```

Live transfer checks (200 MB tus upload and 100 MB tus replace, each interrupted once; skipped without `SYNCLET_LIVE_INTERRUPT`) run against a real server:
`SYNCLET_LIVE_URL=… SYNCLET_LIVE_USER=… SYNCLET_LIVE_PASSWORD=… SYNCLET_LIVE_INTERRUPT='docker kill <container>; (sleep 5; docker start <container>) &' swift test --filter LiveTransferTests`.

The iOS build can be checked with
`xcodebuild -scheme SyncletKit -destination 'generic/platform=iOS Simulator' build`.
