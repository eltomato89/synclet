package tech.jensk.synclet

import android.app.Application
import android.net.Uri
import android.provider.OpenableColumns
import android.webkit.MimeTypeMap
import coil3.ImageLoader
import java.io.File
import java.io.FileNotFoundException
import java.time.ZonedDateTime
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import tech.jensk.synclet.core.account.Account
import tech.jensk.synclet.core.account.AccountCalls
import tech.jensk.synclet.core.account.AccountRepository
import tech.jensk.synclet.core.account.AccountSession
import tech.jensk.synclet.core.account.AccountStore
import tech.jensk.synclet.core.account.AppSettings
import tech.jensk.synclet.core.account.TokenVault
import tech.jensk.synclet.core.api.SyncHttp
import tech.jensk.synclet.core.api.SyncItem
import tech.jensk.synclet.core.auth.BrowserLogin
import tech.jensk.synclet.core.auth.DeviceRegistrar
import tech.jensk.synclet.core.cache.FileCache
import tech.jensk.synclet.core.cache.ListingCache
import tech.jensk.synclet.core.cache.ThumbnailCache
import tech.jensk.synclet.core.events.FolderChange
import tech.jensk.synclet.core.tls.ServerClients
import tech.jensk.synclet.core.upload.EnqueueResult
import tech.jensk.synclet.core.upload.UploadEntry
import tech.jensk.synclet.core.upload.UploadEnvironment
import tech.jensk.synclet.core.upload.UploadFailure
import tech.jensk.synclet.core.upload.UploadNames
import tech.jensk.synclet.core.upload.UploadNotifications
import tech.jensk.synclet.core.upload.UploadQueue
import tech.jensk.synclet.core.upload.UploadScheduler
import tech.jensk.synclet.core.upload.UploadStatus
import tech.jensk.synclet.core.upload.Uploader
import tech.jensk.synclet.core.upload.WorkingCopies
import tech.jensk.synclet.core.upload.enqueueEach
import tech.jensk.synclet.provider.ContentResolverNotifier
import tech.jensk.synclet.provider.ProviderEnvironment
import tech.jensk.synclet.share.ShareIntentParser
import tech.jensk.synclet.provider.ProviderNotifier
import tech.jensk.synclet.sync.ForegroundSync
import tech.jensk.synclet.sync.RevokeWorker
import tech.jensk.synclet.core.R as CoreR

/**
 * One per process (SyncletApp.graph, lazy – the provider may need it before Application.onCreate).
 * The [clients] keep OkHttp's default redirect handling, which drops `Authorization` on a
 * cross-host redirect; SyncApi additionally refuses to sign requests for any other origin.
 */
class AppGraph(private val app: Application) : UploadEnvironment, ProviderEnvironment {
    val appVersion: String = BuildConfig.VERSION_NAME
    /** The only way to an HTTP client, so every connection validates certificates by the same rules. */
    val clients = ServerClients(SyncHttp.client(appVersion))
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    val accountStore = AccountStore(File(app.filesDir, "accounts.json"))
    val tokenVault = TokenVault.create(app)
    val settings = AppSettings.create(app)
    override val uploadQueue = UploadQueue(File(app.filesDir, "uploads"))
    override val workingCopies = WorkingCopies(File(app.filesDir, "provider-work"))
    override val fileCache = FileCache(File(app.cacheDir, "files"))
    override val listingCache = ListingCache()
    val imageLoader: ImageLoader = ThumbnailCache.newImageLoader(app,
        AccountCalls(clients) { accounts().mapNotNull { session(it.key) } }, File(app.cacheDir, "thumbnails"))
    override val notifier: ProviderNotifier = ContentResolverNotifier(app.contentResolver)
    override val deviceName: String = DeviceInfo.name(app)

    val accounts: AccountRepository = AccountRepository(
        store = accountStore, vault = tokenVault, clients = clients, browserLogin = BrowserLogin(clients),
        registrar = DeviceRegistrar(clients), deviceName = deviceName,
        installationId = DeviceRegistrar.installationId(DeviceInfo.androidId(app)), appVersion = appVersion, scope = scope,
        onAccountsChanged = { notifier.rootsChanged() },
        onSignedIn = { key -> resumeAfterSignIn(key); foregroundSync.restart(key) },
        onSignedOut = { key -> forgetAccount(key) },
        onRevokePending = { RevokeWorker.schedule(app) },
        onCertificateRefused = { _, certificate ->
            // In the app the banner says it; a worker or the Files app has no screen to ask on.
            if (!foregroundSync.isForeground) UploadNotifications.certificateRefused(app, certificate.host)
        },
        onCertificateResolved = { key, accepted -> resumeAfterCertificate(key, accepted) },
    )
    val foregroundSync: ForegroundSync = ForegroundSync(scope, accounts, listingCache, notifier, ready = { awaitReady() })
    val folderChanges: SharedFlow<FolderChange> get() = foregroundSync.changes
    val selectedAccountKey: StateFlow<String?> = combine(settings.selectedAccount, accounts.accounts) { selected, list ->
        list.firstOrNull { it.key == selected }?.key ?: list.firstOrNull()?.key
    }.stateIn(scope, SharingStarted.Eagerly, null)

    private val ready = CompletableDeferred<Unit>()

    init {
        scope.launch {
            try {
                accounts.load()
                uploadQueue.load()
                // Before the ready gate opens (no document is open yet) and before prune() sweeps unknown copies.
                workingCopies.recover(uploadQueue, accounts.accounts.value.map { it.key }.toSet())
                uploadQueue.prune()          // finished entries leave the list after 24 h even without new uploads
                ready.complete(Unit)
            } catch (e: Throwable) {
                ready.completeExceptionally(e)
                return@launch
            }
            // Normally scheduled already; not when the process died during the sign-out.
            launch { if (runCatching { accounts.hasPendingRevokes() }.getOrDefault(false)) RevokeWorker.schedule(app) }
            // Only now: sessions exist for every stored account.
            launch { accounts.accounts.collect { foregroundSync.onAccountsChanged(it) } }
            accounts.accounts.value.forEach { if (uploadQueue.hasWork(it.key)) UploadScheduler.schedule(app, it.key) }
        }
    }

    /** Ready gate shared by the provider, the upload worker (cold start by WorkManager) and the activities. */
    override suspend fun awaitReady() = ready.await()
    override fun accounts(): List<Account> = accounts.accounts.value
    override fun session(accountKey: String): AccountSession? = accounts.session(accountKey)
    override fun scheduleUploads(accountKey: String) = UploadScheduler.schedule(app, accountKey)
    override suspend fun thumbnailFile(accountKey: String, item: SyncItem, size: Int): File? =
        session(accountKey)?.let { ThumbnailCache.file(app, imageLoader, it.api, accountKey, item, size) }
    override fun personalSpaceName(): String = app.getString(R.string.space_personal)
    override fun signInRequiredSummary(): String = app.getString(R.string.account_sign_in_required)
    override fun certificateSummary(): String = app.getString(R.string.account_check_certificate)

    // UploadEnvironment: null only when the account is gone (a signed-out-but-known account fails with SIGNED_OUT).
    override fun uploader(accountKey: String): Uploader? = session(accountKey)?.let {
        Uploader(it.api, uploadQueue, deviceName, app.getString(CoreR.string.upload_conflict_word))
    }

    override fun onUploadFinished(entry: UploadEntry, item: SyncItem) {
        listingCache.putItem(entry.accountKey, item)
        notifier.documentChanged(entry.accountKey, item.id)
        publishLocalChange(FolderChange.Folders(entry.accountKey, setOf(item.parentId ?: entry.parentId)))
    }

    override fun onUploadFailed(entry: UploadEntry) = editChanged(entry)

    /** A local edit failed or was discarded: what the provider shows for the file changes. */
    fun editChanged(entry: UploadEntry) {
        val itemId = entry.itemId ?: return
        notifier.documentChanged(entry.accountKey, itemId)
        notifier.childrenChanged(entry.accountKey, entry.parentId)
    }

    /** A change the app made itself: listings stale, provider notified, open views refreshed. */
    fun publishLocalChange(change: FolderChange) = foregroundSync.publish(change)

    /** Queues every source it can; the result names the ones that could not be read or stored. */
    suspend fun enqueueUploads(accountKey: String, parentId: String, parentName: String, uris: List<Uri>): EnqueueResult<Uri> {
        var queued = false
        try {
            return enqueueEach(uris) { uri ->
                if (!isSafeSource(uri)) throw SecurityException("refused source")
                val (display, mime) = withContext(Dispatchers.IO) { nameAndType(uri) }
                val name = UploadNames.forShared(display, mime, ZonedDateTime.now(), app.getString(CoreR.string.upload_fallback_name)) {
                    MimeTypeMap.getSingleton().getExtensionFromMimeType(it)
                }
                uploadQueue.enqueueCreate(accountKey, parentId, parentName, name, {
                    app.contentResolver.openInputStream(uri) ?: throw FileNotFoundException(uri.toString())
                })
                queued = true
            }
        } finally {
            if (queued) UploadScheduler.schedule(app, accountKey)       // also when cancelled half-way
        }
    }

    /** Name to show for a source that could not be queued. */
    suspend fun displayName(uri: Uri): String = withContext(Dispatchers.IO) {
        runCatching { nameAndType(uri).first }.getOrNull() ?: app.getString(CoreR.string.upload_fallback_name)
    }

    /** Foreign `content://` sources only; nothing of this app's own data (defence in depth behind ShareIntentParser). */
    private fun isSafeSource(uri: Uri): Boolean {
        if (!ShareIntentParser.isAcceptable(uri, app.packageName)) return false
        val path = uri.path ?: return true
        val roots = listOfNotNull(app.filesDir, app.cacheDir, app.dataDir).map { it.canonicalPath }
        val canonical = runCatching { File(path).canonicalPath }.getOrNull() ?: return true
        return roots.none { canonical == it || canonical.startsWith(it + File.separator) }
    }

    suspend fun enqueueText(accountKey: String, parentId: String, parentName: String, text: String, subject: String?) {
        val name = UploadNames.forShared(subject?.let { "$it.txt" }, "text/plain", ZonedDateTime.now(),
            app.getString(R.string.shared_text_name)) { "txt" }
        uploadQueue.enqueueCreate(accountKey, parentId, parentName, name, { text.byteInputStream(Charsets.UTF_8) })
        UploadScheduler.schedule(app, accountKey)
    }

    suspend fun clearCaches() {
        fileCache.clear()
        withContext(Dispatchers.IO) {
            imageLoader.diskCache?.clear()
            imageLoader.memoryCache?.clear()
        }
    }

    private fun nameAndType(uri: Uri): Pair<String?, String?> {
        val mime = app.contentResolver.getType(uri)
        val name = runCatching {
            app.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
                if (c.moveToFirst()) c.getString(0) else null
            }
        }.getOrNull() ?: uri.lastPathSegment
        return name to mime
    }

    /** After a (re-)sign-in: entries stopped by SIGNED_OUT and entries left waiting resume. */
    private suspend fun resumeAfterSignIn(key: String) {
        uploadQueue.entries.value.filter { it.accountKey == key && it.failure == UploadFailure.SIGNED_OUT }.forEach { uploadQueue.retry(it.id) }
        // Replaces a worker that still transfers with the old token (or to the old address) or waits in a backoff.
        if (uploadQueue.hasWork(key)) UploadScheduler.schedule(app, key, restart = true)
    }

    /** Uploads waiting for the certificate go on at once instead of after their backoff; a running one is left alone. */
    private suspend fun resumeAfterCertificate(key: String, accepted: Boolean) {
        accounts().firstOrNull { it.key == key }?.let { UploadNotifications.certificateResolved(app, it.origin.host) }
        val running = uploadQueue.entries.value.any { it.accountKey == key && it.status == UploadStatus.UPLOADING }
        if (!running && uploadQueue.hasWork(key)) UploadScheduler.schedule(app, key, restart = true)
        if (accepted) {
            foregroundSync.restart(key)
            publishLocalChange(FolderChange.Everything(key))
        }
    }

    private suspend fun forgetAccount(key: String) {
        UploadScheduler.cancel(app, key)
        uploadQueue.removeAccount(key)
        fileCache.clearAccount(key)
        withContext(Dispatchers.IO) { workingCopies.clearAccount(key) }
        listingCache.clear(key)
        withContext(Dispatchers.IO) {
            imageLoader.diskCache?.clear()
            imageLoader.memoryCache?.clear()
        }
        if (settings.selectedAccount.first() == key) settings.setSelectedAccount(null)
    }
}
