package tech.jensk.synclet.core.upload

import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.api.SyncItem
import tech.jensk.synclet.core.api.SyncJson

/**
 * Persistent upload queue (one process: app, provider, share and worker share one instance):
 *   <dir>/queue.json   {"v":1,"entries":[…]}, written atomically under a mutex
 *   <dir>/<id>         private copy of the source; <id>.part while copying
 * A broken or newer file is moved to queue.json.corrupt-<time>; its readable entries are listed as FAILED, and copies
 * without an entry stay for [SET_ASIDE_RETENTION_MS]. A file that cannot be read at all is left alone: load() throws.
 */
class UploadQueue(private val dir: File, private val clock: () -> Long = System::currentTimeMillis) {
    @Serializable private data class QueueFile(val v: Int = VERSION, val entries: List<UploadEntry> = emptyList())

    private val mutex = Mutex()
    private val transfers = ConcurrentHashMap<String, Mutex>()
    private val file = File(dir, "queue.json")
    private var loaded = false
    private val state = MutableStateFlow<List<UploadEntry>>(emptyList())
    val entries: StateFlow<List<UploadEntry>> = state.asStateFlow()

    fun copyFile(id: String): File = File(dir, id)

    suspend fun load() = mutex.withLock { ensureLoaded() }

    suspend fun entry(id: String): UploadEntry? = mutex.withLock { ensureLoaded(); state.value.firstOrNull { it.id == id } }

    suspend fun enqueueCreate(
        accountKey: String, parentId: String, parentName: String, name: String, source: UploadSource, modifiedAt: String? = null,
    ): UploadEntry {
        load()
        val id = UUID.randomUUID().toString()
        val part = File(dir, "$id.part")
        val size = withContext(Dispatchers.IO) {
            try {
                source.open().use { input ->
                    FileOutputStream(part).use { out -> input.copyTo(out, 64 * 1024).also { out.fd.sync() } }
                }
            } catch (e: Throwable) {
                part.delete(); throw e
            }
        }
        // Rename and record under the lock: prune() (same lock) must never see the copy without its entry.
        return mutex.withLock {
            if (!part.renameTo(copyFile(id))) { part.delete(); throw IOException("cannot move the upload copy into place") }
            val entry = UploadEntry(id = id, accountKey = accountKey, parentId = parentId, parentName = parentName,
                name = name, size = size, modifiedAt = modifiedAt, createdAt = clock())
            write(state.value + entry)
            entry
        }
    }

    suspend fun enqueueReplace(
        accountKey: String, itemId: String, parentId: String, parentName: String, name: String,
        ifMatch: String, workingCopy: File, chainAfter: String?, id: String = UUID.randomUUID().toString(),
    ): UploadEntry = mutex.withLock {
        ensureLoaded()
        val size = workingCopy.length()
        val waiting = state.value.lastOrNull {
            it.accountKey == accountKey && it.itemId == itemId && it.kind == UploadKind.REPLACE && it.status == UploadStatus.WAITING &&
                !it.asCopy
        } ?: currentEdit(accountKey, itemId)?.takeIf { it.status == UploadStatus.FAILED && it.id == chainAfter }
        if (waiting != null) {
            // Newest content wins; the base (ifMatch / chainAfter) of the waiting upload stays. A failed one is continued
            // like that only by an edit that started from its content.
            val merged = waiting.copy(status = UploadStatus.WAITING, failure = null, finishedAt = null, name = name, size = size, tusUrl = null, tusOffset = 0, sent = 0,
                attempts = 0, nextAttemptAt = null, message = null)
            recordThenMove(state.value.map { if (it.id == waiting.id) merged else it }, workingCopy, copyFile(waiting.id))
            return@withLock merged
        }
        val entry = UploadEntry(id = id, accountKey = accountKey, parentId = parentId, parentName = parentName, name = name,
            size = size, kind = UploadKind.REPLACE, itemId = itemId, ifMatch = ifMatch,
            chainAfter = chainAfter, createdAt = clock())
        recordThenMove(state.value.filterNot { it.id == id } + entry, workingCopy, copyFile(id))
        entry
    }

    /** Queues an edit that may be incomplete: it is uploaded as a new file next to the original. */
    suspend fun enqueueAsCopy(edit: WorkingEdit, workingCopy: File): UploadEntry = mutex.withLock {
        ensureLoaded()
        val entry = entryOf(edit, workingCopy.length()).copy(asCopy = true)
        recordThenMove(state.value.filterNot { it.id == entry.id } + entry, workingCopy, copyFile(entry.id))
        entry
    }

    /**
     * Last resort for an edit that cannot be queued: keeps its content and lists it as FAILED, so the user can retry
     * or remove it. False when the entry could not be written: it is then listed for as long as the process lives
     * (or until the next successful write), and the caller must keep the edit's record for [WorkingCopies.recover].
     */
    suspend fun keepFailed(edit: WorkingEdit, workingCopy: File, failure: UploadFailure, message: String?): Boolean = mutex.withLock {
        ensureLoaded()
        withContext(Dispatchers.IO) { moveInto(workingCopy, copyFile(edit.id)) }
        val entry = entryOf(edit, copyFile(edit.id).length()).copy(asCopy = !edit.closed, status = UploadStatus.FAILED,
            failure = failure, message = message, finishedAt = clock())
        val entries = state.value.filterNot { it.id == entry.id } + entry
        try {
            write(entries)
            true
        } catch (e: IOException) {
            state.value = entries
            false
        }
    }

    private fun entryOf(edit: WorkingEdit, size: Long) = UploadEntry(id = edit.id, accountKey = edit.accountKey,
        parentId = edit.parentId, parentName = edit.parentName, name = edit.name, size = size, kind = UploadKind.REPLACE,
        itemId = edit.itemId, ifMatch = edit.ifMatch, chainAfter = edit.chainAfter, createdAt = clock())

    /**
     * Records [entries] first, then moves [source] into the queue. Until the move is done the working copy is intact:
     * a failure is undone here, a killed process is repaired by [WorkingCopies.recover].
     */
    private suspend fun recordThenMove(entries: List<UploadEntry>, source: File, target: File) {
        val before = state.value
        write(entries)
        try {
            withContext(Dispatchers.IO) { moveInto(source, target) }
        } catch (e: Throwable) {
            withContext(NonCancellable) { write(before) }
            throw e
        }
    }

    /** The local content of a file that is not on the server yet, see [currentEdit]. */
    suspend fun pendingReplace(accountKey: String, itemId: String): UploadEntry? =
        mutex.withLock { ensureLoaded(); currentEdit(accountKey, itemId) }

    /**
     * The latest edit of the file that waits, runs or failed: its copy is the file's current content on this device.
     * For a loaded queue (the provider lists documents with it). Leaves out edits that may be incomplete, failed ones
     * that became a separate copy or whose copy is broken, and failed ones with a later edit on the server.
     */
    fun currentEdit(accountKey: String, itemId: String): UploadEntry? = state.value.lastOrNull {
        it.accountKey == accountKey && it.itemId == itemId && it.kind == UploadKind.REPLACE && !it.asCopy && when (it.status) {
            UploadStatus.WAITING, UploadStatus.UPLOADING -> true
            UploadStatus.FAILED -> it.conflictCopyName == null && !it.superseded && it.failure != UploadFailure.SOURCE_MISSING
            UploadStatus.DONE -> false
        }
    }

    /**
     * Oldest waiting or interrupted (still UPLOADING) entry of the account that is not backing off, now UPLOADING.
     * An edit never overtakes an earlier one of the same file: it is based on that one's result.
     */
    suspend fun claimNext(accountKey: String): UploadEntry? = mutex.withLock {
        ensureLoaded()
        val pending = pendingOf(accountKey)
        val next = pending
            .filterIndexed { i, entry -> backOffLeft(entry) == null && pending.take(i).none { sameFile(it, entry) } }
            .minByOrNull { it.createdAt } ?: return@withLock null
        val claimed = next.copy(status = UploadStatus.UPLOADING, nextAttemptAt = null)
        write(state.value.map { if (it.id == next.id) claimed else it })
        claimed
    }

    /** One worker per account at a time: a replaced worker may still be unwinding while its successor starts. */
    suspend fun <T> transferring(accountKey: String, block: suspend () -> T): T =
        transfers.getOrPut(accountKey) { Mutex() }.withLock { block() }

    /** Milliseconds until the next backed-off entry of the account may be tried again, null when none is waiting for that. */
    suspend fun nextAttemptIn(accountKey: String): Long? = mutex.withLock {
        ensureLoaded()
        pendingOf(accountKey).mapNotNull { backOffLeft(it) }.minOrNull()
    }

    private fun pendingOf(accountKey: String) =
        state.value.filter { it.accountKey == accountKey && (it.status == UploadStatus.WAITING || it.status == UploadStatus.UPLOADING) }

    private fun sameFile(a: UploadEntry, b: UploadEntry) =
        a.kind == UploadKind.REPLACE && b.kind == UploadKind.REPLACE && a.itemId == b.itemId && !a.asCopy && !b.asCopy

    /** Null when the entry may be tried now, also when the clock was set back. */
    private fun backOffLeft(entry: UploadEntry): Long? =
        entry.nextAttemptAt?.minus(clock())?.takeIf { it in 1..MAX_BACK_OFF_MS }

    suspend fun update(id: String, transform: (UploadEntry) -> UploadEntry): UploadEntry? = mutex.withLock {
        ensureLoaded()
        val old = state.value.firstOrNull { it.id == id } ?: return@withLock null
        val new = transform(old)
        write(state.value.map { if (it.id == id) new else it })
        new
    }

    /**
     * Live progress of a running upload, for the Uploads view only. Not written to the disk: that would sync the file
     * every moment, and after a restart an upload goes on from what the server has ([UploadEntry.tusOffset]).
     */
    suspend fun showProgress(id: String, sent: Long) = mutex.withLock {
        state.value = state.value.map { if (it.id == id && it.status == UploadStatus.UPLOADING && sent > it.sent) it.copy(sent = sent) else it }
    }

    suspend fun markDone(id: String, item: SyncItem, conflictCopyName: String?) = mutex.withLock {
        ensureLoaded()
        val index = state.value.indexOfFirst { it.id == id }
        if (index < 0) return@withLock
        val done = state.value[index].let {
            it.copy(status = UploadStatus.DONE, failure = null, message = null, tusUrl = null, sent = it.size,
                resultItemId = item.id, resultEtag = item.contentEtag ?: item.etag,
                conflictCopyName = conflictCopyName, finishedAt = clock())
        }
        write(state.value.mapIndexed { i, entry ->
            when {
                i == index -> done
                i < index && conflictCopyName == null && entry.accountKey == done.accountKey && entry.status == UploadStatus.FAILED &&
                    sameFile(entry, done) -> entry.copy(superseded = true)
                else -> entry
            }
        })
        withContext(Dispatchers.IO) { copyFile(id).delete() }
        Unit
    }

    suspend fun markFailed(id: String, failure: UploadFailure, message: String?) {
        update(id) { it.copy(status = UploadStatus.FAILED, failure = failure, message = message, finishedAt = clock()) }
    }

    /** Transient failure: back to WAITING, with [backOff] not before a growing delay; returns the attempts so far. */
    suspend fun markRetry(id: String, message: String?, backOff: Boolean = false): Int = update(id) {
        val delay = (BACK_OFF_MS shl it.attempts.coerceAtMost(10)).coerceAtMost(MAX_BACK_OFF_MS)
        it.copy(status = UploadStatus.WAITING, attempts = it.attempts + 1, message = message,
            nextAttemptAt = if (backOff) clock() + delay else null)
    }?.attempts ?: 0

    /** Back to WAITING as if it had not been tried. */
    suspend fun release(id: String) {
        update(id) { it.copy(status = UploadStatus.WAITING) }
    }

    suspend fun retry(id: String) {
        update(id) {
            // An app that detached the descriptor may have gone on writing to a kept, possibly incomplete copy.
            val size = if (it.asCopy) copyFile(id).length() else it.size
            it.copy(status = UploadStatus.WAITING, size = size, attempts = 0, nextAttemptAt = null, failure = null, message = null, finishedAt = null)
        }
    }

    suspend fun remove(id: String): UploadEntry? = mutex.withLock {
        ensureLoaded()
        val removed = state.value.firstOrNull { it.id == id } ?: return@withLock null
        write(state.value.filterNot { it.id == id })
        withContext(Dispatchers.IO) { copyFile(id).delete() }
        removed
    }

    /**
     * After an explicit delete of [itemId]: removes its waiting or running replaces (a running upload stops when its
     * entry is gone) and returns them. Replaces that became (or will be) copies stay: they carry the user's edit as a
     * new file, which must not be lost with the deleted one.
     */
    suspend fun dropReplacesOf(accountKey: String, itemId: String): List<UploadEntry> = mutex.withLock {
        ensureLoaded()
        val (doomed, kept) = state.value.partition {
            it.accountKey == accountKey && it.itemId == itemId && it.kind == UploadKind.REPLACE &&
                it.conflictCopyName == null && !it.asCopy && (it.status == UploadStatus.WAITING || it.status == UploadStatus.UPLOADING)
        }
        if (doomed.isEmpty()) return@withLock emptyList()
        write(kept)
        withContext(Dispatchers.IO) { doomed.forEach { copyFile(it.id).delete() } }
        doomed
    }

    suspend fun removeAccount(accountKey: String) = mutex.withLock {
        ensureLoaded()
        val (gone, kept) = state.value.partition { it.accountKey == accountKey }
        write(kept)
        withContext(Dispatchers.IO) { gone.forEach { copyFile(it.id).delete() } }
    }

    suspend fun prune() = mutex.withLock {
        ensureLoaded()
        val cutoff = clock() - DONE_RETENTION_MS
        val kept = state.value.filterNot { it.status == UploadStatus.DONE && (it.finishedAt ?: 0) < cutoff }
        if (kept.size != state.value.size) write(kept)
        val ids = kept.map { it.id }.toSet()
        withContext(Dispatchers.IO) {
            val (expired, setAside) = dir.listFiles().orEmpty().filter { it.name.startsWith(SET_ASIDE) }
                .partition { (it.name.removePrefix(SET_ASIDE).toLongOrNull() ?: 0) < clock() - SET_ASIDE_RETENTION_MS }
            expired.forEach { it.delete() }
            // The copies of a queue file that was set aside look like orphans but are pending uploads.
            if (setAside.isNotEmpty()) return@withContext
            dir.listFiles()?.forEach { f ->
                val name = f.name
                val keep = name.startsWith("queue.json") || name in ids ||
                    (name.endsWith(".part") && f.lastModified() > clock() - DONE_RETENTION_MS)
                if (!keep) f.delete()
            }
        }
    }

    suspend fun hasWork(accountKey: String): Boolean = mutex.withLock {
        ensureLoaded()
        state.value.any { it.accountKey == accountKey && (it.status == UploadStatus.WAITING || it.status == UploadStatus.UPLOADING) }
    }

    private suspend fun ensureLoaded() {
        if (loaded) return
        withContext(Dispatchers.IO) {
            dir.mkdirs()
            if (!file.exists()) return@withContext
            val text = file.readText()                // an IOException says nothing about the content: try again later
            val parsed = try {
                SyncJson.decodeFromString(QueueFile.serializer(), text).takeIf { it.v == VERSION }
            } catch (e: IllegalArgumentException) {   // includes SerializationException
                null
            }
            if (parsed != null) {
                state.value = parsed.entries
            } else {
                val aside = File(dir, "$SET_ASIDE${clock()}")
                if (!file.renameTo(aside)) throw IOException("cannot set the unusable queue file aside")
                state.value = salvage(text)
                try { write(state.value) } catch (e: IOException) { /* listed now, persisted with the next change */ }
            }
        }
        loaded = true
    }

    /** Unfinished uploads of an unusable queue file, one by one; they wait for the user ("Try Again"). */
    private fun salvage(text: String): List<UploadEntry> {
        val entries = try {
            (SyncJson.parseToJsonElement(text) as? JsonObject)?.get("entries") as? JsonArray
        } catch (e: IllegalArgumentException) {
            null
        }
        return entries.orEmpty().mapNotNull { element ->
            try { SyncJson.decodeFromJsonElement(UploadEntry.serializer(), element) } catch (e: IllegalArgumentException) { null }
        }.filter { it.status != UploadStatus.DONE && copyFile(it.id).isFile }
            .map { it.copy(status = UploadStatus.FAILED, failure = it.failure ?: UploadFailure.OTHER, finishedAt = it.finishedAt ?: clock()) }
    }

    private suspend fun write(entries: List<UploadEntry>) {
        withContext(Dispatchers.IO) {
            val tmp = File(dir, "queue.json.tmp")
            FileOutputStream(tmp).use { out ->
                out.write(SyncJson.encodeToString(QueueFile.serializer(), QueueFile(VERSION, entries)).toByteArray(Charsets.UTF_8))
                out.fd.sync()                       // durable before it replaces the old file
            }
            Files.move(tmp.toPath(), file.toPath(), StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
        }
        state.value = entries
    }

    /**
     * Moves [source] onto [target] atomically: a rename, or (other file system) a synced copy to `<target>.part`
     * renamed into place, so a crash never leaves a truncated live copy. When it throws, [source] is intact.
     */
    private fun moveInto(source: File, target: File) {
        FileOutputStream(source, true).use { it.fd.sync() }
        if (source.renameTo(target)) return
        val part = File(target.path + ".part")
        try {
            source.inputStream().use { input -> FileOutputStream(part).use { out -> input.copyTo(out, 64 * 1024); out.fd.sync() } }
            Files.move(part.toPath(), target.toPath(), StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
        } catch (e: Throwable) {
            part.delete(); throw e
        }
        source.delete()
    }

    private companion object {
        const val VERSION = 1
        const val DONE_RETENTION_MS = 24 * 3_600_000L
        const val BACK_OFF_MS = 30_000L
        const val MAX_BACK_OFF_MS = 3_600_000L
        const val SET_ASIDE = "queue.json.corrupt-"
        const val SET_ASIDE_RETENTION_MS = 30 * 24 * 3_600_000L
    }
}

/**
 * [UploadQueue.dropReplacesOf] plus a best-effort terminate of their tus uploads, only on the account's own origin
 * (no token to a foreign host). Shared by the provider and the app's delete.
 */
suspend fun UploadQueue.dropReplacesOf(api: SyncApi, accountKey: String, itemId: String) {
    for (entry in dropReplacesOf(accountKey, itemId)) {
        val tus = entry.tusUrl?.toHttpUrlOrNull()?.takeIf { SyncApi.sameOrigin(it, api.origin) } ?: continue
        try {
            TusClient(api).terminate(tus)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            // The server expires abandoned tus uploads on its own.
        }
    }
}
