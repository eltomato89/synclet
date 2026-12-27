package tech.jensk.synclet.core.cache

import java.io.File
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.api.SyncError
import tech.jensk.synclet.core.api.SyncItem
import tech.jensk.synclet.core.api.requireSyncId
import tech.jensk.synclet.core.api.sha256Hex
import tech.jensk.synclet.core.api.shortKey

/**
 * Opened files: <dir>/<shortKey>/<itemId>/<version>/<name>, LRU by the item directory's mtime, version-bound.
 * Ids are validated and versions hashed: nothing the server sends can lead out of the item's directory.
 * Used by the app (preview, "open with", share) and by the provider for reads.
 *
 * Callers get a path and open it a moment later, so an item used within the last [graceMs] is never evicted, and
 * neither is one with a running download. The cache may exceed [maxBytes] by those until the next download.
 */
class FileCache(private val dir: File, private val maxBytes: Long = 1L shl 30, private val graceMs: Long = 60_000) {
    /** A version directory being downloaded into; [users] counts the running download and those waiting for it. */
    private class Flight { val mutex = Mutex(); var users = 0 }

    /** Guards [flights], [sizes] and everything that deletes files or hands out a path. */
    private val lock = Any()
    private val flights = HashMap<File, Flight>()
    /** Bytes per item directory; read from the disk once, then kept up to date. */
    private var sizes: HashMap<File, Long>? = null

    private fun accountDir(accountKey: String) = File(dir, shortKey(accountKey))
    private fun itemDir(accountKey: String, itemId: String): File {
        requireSyncId(itemId)
        return File(accountDir(accountKey), itemId)
    }
    private fun versionDir(accountKey: String, item: SyncItem) = File(itemDir(accountKey, item.id), versionKey(item))
    private fun target(accountKey: String, item: SyncItem) = File(versionDir(accountKey, item), safeName(item.name))

    fun cached(accountKey: String, item: SyncItem): File? = synchronized(lock) {
        target(accountKey, item).takeIf { it.isFile }?.also { itemDir(accountKey, item.id).setLastModified(System.currentTimeMillis()) }
    }

    /** The content of [item]. [verified]: it is known to be the version [item] names, so an edit of it may use the item's etag. */
    class Fetched(val item: SyncItem, val file: File, val verified: Boolean)

    suspend fun fetch(api: SyncApi, accountKey: String, item: SyncItem, onProgress: (Long, Long?) -> Unit = { _, _ -> }): File =
        fetchCurrent(api, accountKey, item, onProgress).file

    /**
     * The file's content and the item it belongs to. The server sends the bytes on its disk, which can be newer than the
     * version it has indexed (SYNC_API §6.1): when they do not match the item's sha256, the item is fetched again. Content
     * the server has not indexed yet is returned unverified and never found as [cached] content of a version.
     */
    suspend fun fetchCurrent(
        api: SyncApi, accountKey: String, item: SyncItem, onProgress: (Long, Long?) -> Unit = { _, _ -> },
    ): Fetched {
        var current = item
        repeat(MAX_CHANGES) {
            withContext(Dispatchers.IO) { cached(accountKey, current) }?.let { return Fetched(current, it, verified = true) }
            val fetched = inFlight(versionDir(accountKey, current)) { download(api, accountKey, current, onProgress) }
            if (fetched.second != null) return fetched.second!!
            current = fetched.first
        }
        throw SyncError.InvalidResponse("${item.id} keeps changing during the download")
    }

    /** One download per version at a time; its item is safe from eviction until [block] is done. */
    private suspend fun <T> inFlight(versionDir: File, block: suspend () -> T): T {
        val flight = synchronized(lock) { flights.getOrPut(versionDir) { Flight() }.also { it.users++ } }
        try {
            return flight.mutex.withLock { block() }
        } finally {
            withContext(NonCancellable + Dispatchers.IO) {
                synchronized(lock) {
                    if (--flight.users == 0) {
                        flights.remove(versionDir)
                        versionDir.delete()             // only when empty: the content was stored under another version
                    }
                    measure(versionDir.parentFile!!)    // an interrupted download leaves its part behind
                }
            }
        }
    }

    /** The content, or (second = null) only the item's new state when that names other content than the one received. */
    private suspend fun download(
        api: SyncApi, accountKey: String, item: SyncItem, onProgress: (Long, Long?) -> Unit,
    ): Pair<SyncItem, Fetched?> {
        withContext(Dispatchers.IO) { cached(accountKey, item) }?.let { return item to Fetched(item, it, verified = true) }
        val versionDir = versionDir(accountKey, item)
        withContext(Dispatchers.IO) { versionDir.mkdirs() }
        val partial = File(versionDir, PARTIAL)
        val length = api.download(item.id, partial, ifRange = item.contentEtag, onProgress = onProgress)
        val stored = withContext(Dispatchers.IO) { partial.length() }
        if (length != item.size || stored != item.size) {
            // Short or overlong body: never serve it as this version (and never resume from it).
            withContext(Dispatchers.IO) { partial.delete() }
            throw SyncError.InvalidResponse("download of ${item.id}: $stored bytes instead of ${item.size}")
        }
        val sha = item.sha256?.let { withContext(Dispatchers.IO) { sha256Hex(partial) } }
        if (sha.equals(item.sha256, ignoreCase = true)) return item to Fetched(item, store(accountKey, item, partial), verified = true)
        val fresh = try {
            api.item(item.id)
        } catch (e: Throwable) {
            withContext(NonCancellable + Dispatchers.IO) { partial.delete() }
            throw e
        }
        return when {
            sha.equals(fresh.sha256, ignoreCase = true) -> fresh to Fetched(fresh, store(accountKey, fresh, partial), verified = true)
            versionKey(fresh) == versionKey(item) ->
                item to Fetched(item, store(accountKey, item.copy(contentEtag = "unindexed $sha"), partial), verified = false)
            else -> { withContext(Dispatchers.IO) { partial.delete() }; fresh to null }
        }
    }

    private suspend fun store(accountKey: String, item: SyncItem, partial: File): File = withContext(Dispatchers.IO) {
        val versionDir = versionDir(accountKey, item)
        val itemDir = itemDir(accountKey, item.id)
        val file = target(accountKey, item)
        synchronized(lock) {
            versionDir.mkdirs()
            if (!partial.renameTo(file)) throw IOException("cannot store ${item.name} in the cache")
            itemDir.listFiles()?.filter { it != versionDir && it !in flights }?.forEach { it.deleteRecursively() }
            itemDir.setLastModified(System.currentTimeMillis())
            measure(itemDir)
            evictOldest()
        }
        file
    }

    /** Newest cached version of the item, whatever its version (offline fallback for reading; never the base of an edit). */
    fun latestAny(accountKey: String, itemId: String): File? = synchronized(lock) {
        val itemDir = itemDir(accountKey, itemId)
        itemDir.listFiles()?.filter { it.isDirectory }?.sortedByDescending { it.lastModified() }
            ?.firstNotNullOfOrNull { version -> version.listFiles()?.firstOrNull { it.isFile && it.name != PARTIAL } }     // skips an unfinished download
            ?.also { itemDir.setLastModified(System.currentTimeMillis()) }
    }

    fun evict(accountKey: String, itemId: String) {
        val itemDir = itemDir(accountKey, itemId)
        synchronized(lock) { itemDir.deleteRecursively(); sizes?.remove(itemDir) }
    }

    /** Sign-out: running downloads of the account go too. */
    suspend fun clearAccount(accountKey: String) = withContext(Dispatchers.IO) {
        synchronized(lock) { accountDir(accountKey).deleteRecursively(); sizes = null }
    }

    /** Everything except running downloads. */
    suspend fun clear() = withContext(Dispatchers.IO) {
        synchronized(lock) { itemDirs().filterNot(::isDownloading).forEach { it.deleteRecursively() }; sizes = null }
    }

    fun sizeBytes(): Long = dir.walkBottomUp().filter { it.isFile }.sumOf { it.length() }

    // The rest is called with [lock] held.

    private fun itemDirs(): List<File> = dir.listFiles().orEmpty().flatMap { account -> account.listFiles().orEmpty().toList() }

    private fun isDownloading(itemDir: File) = flights.keys.any { it.parentFile == itemDir }

    private fun knownSizes() = sizes ?: itemDirs().associateWithTo(HashMap(), ::size).also { sizes = it }

    private fun measure(itemDir: File) {
        if (itemDir.exists()) knownSizes()[itemDir] = size(itemDir) else sizes?.remove(itemDir)
    }

    private fun evictOldest() {
        val known = knownSizes()
        var total = known.values.sum()
        if (total <= maxBytes) return
        val now = System.currentTimeMillis()
        for ((entry, usedAt) in known.keys.map { it to it.lastModified() }.sortedBy { it.second }) {
            if (total <= maxBytes) break
            if (isDownloading(entry) || now - usedAt in 0 until graceMs) continue
            total -= known.remove(entry) ?: 0
            entry.deleteRecursively()
        }
    }

    private fun size(entry: File): Long = entry.walkBottomUp().filter { it.isFile }.sumOf { it.length() }

    companion object {
        private const val MAX_CHANGES = 3
        private const val PARTIAL = ".partial"
        /** Directory name of the version (the etag is an arbitrary string of the server). */
        fun versionKey(item: SyncItem): String = sha256Hex(item.contentEtag ?: item.version?.let { "v$it" } ?: item.etag)
        private fun safeName(name: String): String = name.replace('/', '_').replace('\u0000', '_').ifEmpty { "file" }.let { if (it == "." || it == "..") "file" else it }
    }
}
