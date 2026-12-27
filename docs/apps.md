# Apps

## App login

The native Synclet apps (iPhone/iPad, Android, Mac, Windows) do not ask for your password inside the app. They open the web page `/app-login` of your server in the system browser (OAuth 2.0 authorization code flow with PKCE `S256`, public clients without a secret). There you sign in the way you always do, with your password or, if you are already signed in or use SSO, with the existing session. The server then redirects back to the app with a **one-time code** (valid 60 seconds, stored as a hash only), and the app exchanges it plus its PKCE verifier for an access token and a rotating refresh token. Password login follows the rule from the SSO settings (regular users with password login disabled must use SSO).

Only registered redirect URIs are accepted, matched exactly:

| Client ID | Redirect URI |
| --- | --- |
| `ios`, `android`, `macos` | `synclet://oauth` |
| `windows`, `linux` | `http://127.0.0.1:<any port>/callback` (loopback, per RFC 8252) |

The client ID `linux` is reserved: a Linux client is planned, but there is none yet.

An outer proxy or SSO gate must let `/api/auth/app/*` through (see the forward-auth example). All app-login routes are rate-limited per client IP; this needs a correct client IP, see [Behind another reverse proxy](configuration.md#behind-another-reverse-proxy).

## macOS client

The Mac app (`apps/macos`, macOS 26 or later) is a menu bar app with a File Provider extension:

- **Finder:** each account appears in Finder under **Locations** as "Synclet – `<user>@<host>`". Inside it is "Meine Dateien" with your files. Files download when you open them.
- **Sign-in:** through the browser ([App login](#app-login)), so SSO works. The app keeps only a device token, which you can revoke in the web app under "My devices" (user menu); admins can revoke any user's devices in the admin area.
- **Live updates:** changes made on the web or by other devices appear in Finder within seconds over a live event stream (`GET /api/sync/v1/events`, server-sent events). A reverse proxy in front of Synclet must not buffer that response, and its idle timeout must be above 25 s. Otherwise the app falls back to polling every 60 s. (The web app uses the same stream for the open folder while its tab is visible, with the same fallback.)
- **Large files:** files over 32 MiB upload resumably (tus), new files and replaced ones alike. When the same file changed on the server meanwhile, your version is kept as a "(Conflict …)" copy.
- **Offline folders:** choose folders, or a whole space, under Settings → Offline. They stay downloaded, including new files.
- **Self-signed certificates** (Mac, iPhone and iPad): the apps connect with https only (`http://` is accepted just for the device itself, e.g. `http://localhost:8080`). If the system does not trust the server's certificate (self-signed, own CA, wrong name, expired), the app asks once at sign-in and shows the SHA-256 fingerprint. Compare it with the one on the server (`openssl x509 -noout -fingerprint -sha256 -in cert.pem`) and cancel if they differ. The app then accepts exactly this certificate, for this address (host and port) only. If the certificate changes later, syncing pauses, files and waiting uploads stay, and the account offers "Check Certificate…" with the old and the new fingerprint.
  - **Only in the local network:** macOS and iOS let apps accept such a certificate only for local IP addresses (e.g. `192.168.1.10`), names without dots (`nas`) and names ending in `.local`. For any other name (`files.example.com`, also `nas.fritz.box`) the app says so and does not connect.
  - The browser that opens for signing in checks the certificate itself and shows its own warning.
  - A certificate from Let's Encrypt, or your own CA installed and trusted on the device, works with every name, needs no question and is the better choice.
- **Accounts on `http://` from earlier versions** keep syncing and show "Connection not encrypted". Sign in again with the `https://` address; the account and its files stay.
- **Sign-out:** changes that were not uploaded yet are kept in a separate folder (macOS chooses the place); the app shows where. If the folder cannot be removed, the account stays signed in and the app says so.
- **More:** server thumbnails for files that are not downloaded yet; a status menu with recent problems; several accounts at once.

Build, tests, signing and notarization, plus the manual Finder checklist: [apps/macos/README.md](../apps/macos/README.md). Distribution is a notarized DMG (`apps/macos/build_and_notarize.sh`).

## Android client

The Android app (`apps/android`, Android 10 or later, phone and tablet) is a native Kotlin/Compose app without Google services. Besides browsing, previewing, searching and sharing in the app, Synclet appears in the system file dialog and the Files app, and **Share → Synclet** saves files and links from any app. Sign-in goes through the browser ([App login](#app-login)), so SSO works. Uploads are resumable (tus) and continue in the background.

**Self-signed certificates:** the app uses https only. If Android does not trust the server's certificate (self-signed, private CA, wrong name, expired), the app shows its SHA-256 fingerprint before anything is sent. Compare it with the output of `openssl x509 -noout -fingerprint -sha256 -in cert.pem` on the server and accept it only if both match. The app then accepts exactly this certificate, for this account and this address (host and port) only. When the certificate changes, sync pauses, waiting uploads are kept, and the app asks again under "The certificate of … has changed". CAs you installed on the device yourself do not count as trusted. The sign-in page opens in the browser, which cannot use the app's decision: it shows its own warning, and if it does not let you continue, you cannot sign in with that certificate (there is no password sign-in inside the app). A certificate from Let's Encrypt avoids all of this.

Install it from [Google Play](https://play.google.com/store/apps/details?id=tech.jensk.synclet), or install the signed APK from the [latest release](https://github.com/eltomato89/synclet/releases/latest/download/Synclet.apk) (`Synclet.apk`). The two are signed differently, so one cannot update the other; to switch, uninstall first. Build, tests, the manual device checklist and the release steps: [apps/android/README.md](../apps/android/README.md).

## Windows client (preview)

Status: **Vorschau** (preview). The app is built and tested, but the manual Explorer checks are not finished yet ([checklist](../apps/desktop/docs/windows-checklist.md)), the installer is unsigned and there is no auto-update. The installer is linked on the [website](https://eltomato89.github.io/synclet/). Windows 10 2004 (19041) or later, 64-bit.

- **Explorer:** each account appears in the navigation pane as "Synclet – `<user>@<host>`" (folder `%USERPROFILE%\Synclet – <user>@<host>`). Inside it is one folder per space. Files are placeholders (Cloud Files API, like OneDrive): they download when you open them, and folders load when you first open them. Nothing placed at the account level itself (next to the space folders) is synced.
- **Offline use:** "Always keep on this device" on a file or folder keeps it downloaded (folders including new files); "Free up space" turns it back into a cloud file. Freeing a file inside a kept folder makes an exception for that file only: the folder stays kept, including files added to it later.
- **Sign-in:** through the browser ([App login](#app-login), loopback redirect, client ID `windows`), so SSO works. The device token is stored with DPAPI for the current user only.
- **Self-signed certificates:** the app connects with https only (`http://` is accepted just for the computer itself, e.g. `http://localhost:8080`). If Windows does not trust the server's certificate (self-signed, own CA, wrong name, expired), the app asks once at sign-in and shows the SHA-256 fingerprint. Compare it with the one on the server (`openssl x509 -noout -fingerprint -sha256 -in cert.pem`) and cancel if they differ. The app then accepts exactly this certificate, for this account and this address (host and port) only. If the certificate changes later, syncing pauses, files and waiting uploads stay, and the account shows "Check Certificate…" with the old and the new fingerprint; renewing a self-signed certificate therefore needs a new confirmation on each computer. A certificate from Let's Encrypt, or your own CA installed in Windows, avoids all of this and is the better choice. Limit: the sign-in page opens in your browser, which knows nothing of the app's decision and shows its own warning; check the certificate there too before you type your password. The Windows app has no password form of its own, so if the browser does not let you past its warning, the sign-in needs a trusted certificate.
- **Accounts on `http://` from earlier versions** keep syncing and show "Connection not encrypted". Sign in again with the `https://` address; the sync folder and its files stay where they are.
- **Saving:** Word, Excel and editors that save through temporary files produce one version, not several files. System and lock files (`desktop.ini`, `Thumbs.db`, `~$…`, `.~lock.…#`, `._…` and similar) and files only programs create while saving (`~WR….tmp`, `.goutputstream-…`) are never uploaded. Names that programs use for scratch files but that may be yours too (ending in `~`, exactly 8 hex digits with or without `.tmp`, `lu….tmp`) are uploaded once the file has stayed unchanged for a minute. Names Windows cannot represent are mapped and shown reversibly.
- **Sign-out:** unsynced files (everything except the system and lock files above) are copied to `%USERPROFILE%\Synclet – Saved <date time>` (German Windows: `Synclet – Gesichert …`). If that is not possible, the folder is kept with its files and the app tells you where.
- **More:** tray icon with status and recent problems, several accounts, autostart (`HKCU\...\Run`), German and English by system language, light and dark mode. One instance per user.

Logs are in `%LOCALAPPDATA%\Synclet\logs\` (14 days). Build, tests, installer and live tests: [apps/desktop/README.md](../apps/desktop/README.md).
