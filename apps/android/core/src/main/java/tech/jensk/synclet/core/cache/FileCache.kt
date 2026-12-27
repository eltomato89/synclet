package tech.jensk.synclet.core.cache

import java.io.File
import java.io.IOException
import java.util.concurrent.ConcurrentHashMap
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
 */
class FileCache(private val dir: File, private val maxBytes: Long = 1L shl 30) {
    private val locks = ConcurrentHashMap<String, Mutex>()

    private fun accountDir(accountKey: String) = File(dir, shortKey(accountKey))
    private fun itemDir(accountKey: String, itemId: String): File {
        requireSyncId(itemId)
        return File(accountDir(accountKey), itemId)
    }
    private fun versionDir(accountKey: String, item: SyncItem) = File(itemDir(accountKey, item.id), versionKey(item))
    private fun target(accountKey: String, item: SyncItem) = File(versionDir(accountKey, item), safeName(item.name))

    fun cached(accountKey: String, item: SyncItem): File? =
        target(accountKey, item).takeIf { it.isFile }?.also { itemDir(accountKey, item.id).setLastModified(System.currentTimeMillis()) }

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
            cached(accountKey, current)?.let { return Fetched(current, it, verified = true) }
            val lockKey = "${shortKey(accountKey)}/${current.id}/${versionKey(current)}"
            val fetched = locks.getOrPut(lockKey) { Mutex() }.withLock { download(api, accountKey, current, onProgress) }
            if (fetched.second != null) return fetched.second!!
            current = fetched.first
        }
        throw SyncError.InvalidResponse("${item.id} keeps changing during the download")
    }

    /** The content, or (second = null) only the item's new state when that names other content than the one received. */
    private suspend fun download(
        api: SyncApi, accountKey: String, item: SyncItem, onProgress: (Long, Long?) -> Unit,
    ): Pair<SyncItem, Fetched?> {
        cached(accountKey, item)?.let { return item to Fetched(item, it, verified = true) }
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
        val versionDir = versionDir(accountKey, item).apply { mkdirs() }
        val file = target(accountKey, item)
        if (!partial.renameTo(file)) throw IOException("cannot store ${item.name} in the cache")
        itemDir(accountKey, item.id).listFiles()?.filter { it.name != versionDir.name }?.forEach { it.deleteRecursively() }
        itemDir(accountKey, item.id).setLastModified(System.currentTimeMillis())
        evict(keep = itemDir(accountKey, item.id))
        file
    }

    /** Newest cached version of the item, whatever its version (offline fallback for reading; never the base of an edit). */
    fun latestAny(accountKey: String, itemId: String): File? =
        itemDir(accountKey, itemId).listFiles()?.filter { it.isDirectory }?.sortedByDescending { it.lastModified() }
            ?.firstNotNullOfOrNull { version -> version.listFiles()?.firstOrNull { it.isFile && it.name != PARTIAL } }     // skips an unfinished download

    fun evict(accountKey: String, itemId: String) { itemDir(accountKey, itemId).deleteRecursively() }

    suspend fun clearAccount(accountKey: String) = withContext(Dispatchers.IO) { accountDir(accountKey).deleteRecursively(); Unit }

    suspend fun clear() = withContext(Dispatchers.IO) { dir.listFiles()?.forEach { it.deleteRecursively() }; Unit }

    fun sizeBytes(): Long = dir.walkBottomUp().filter { it.isFile }.sumOf { it.length() }

    private fun evict(keep: File) {
        val entries = dir.listFiles()?.flatMap { account -> account.listFiles()?.toList() ?: emptyList() } ?: return
        var total = entries.sumOf { size(it) }
        for (entry in entries.sortedBy { it.lastModified() }) {
            if (total <= maxBytes) break
            if (entry == keep) continue
            total -= size(entry)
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
