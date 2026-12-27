package tech.jensk.synclet.core.upload

import java.io.File
import java.time.ZonedDateTime
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import tech.jensk.synclet.core.api.ErrorCodes
import tech.jensk.synclet.core.api.OnConflict
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.api.SyncError
import tech.jensk.synclet.core.api.SyncItem
import tech.jensk.synclet.core.api.sha256Hex
import tech.jensk.synclet.core.tls.refusedCertificate

sealed interface UploadOutcome {
    data class Done(val item: SyncItem, val conflictCopyName: String?) : UploadOutcome
    data class Failed(val failure: UploadFailure, val message: String?) : UploadOutcome
    /** [accountWide]: the server or the network is the problem, so the account's other uploads would fail as well. */
    data class Retry(val message: String?, val accountWide: Boolean = false) : UploadOutcome
    /** The server's certificate is not accepted: nothing was sent; the entry waits for the user, no attempt is counted. */
    data object CertificateRefused : UploadOutcome
    data object Removed : UploadOutcome
}

/** Transfers one queue entry (SYNC_API §6.3, §6.4, §7). Progress and tus state are persisted in the queue. */
class Uploader(
    private val api: SyncApi,
    private val queue: UploadQueue,
    private val deviceName: String,
    private val conflictWord: String,
    private val chunkSize: Long = 16L shl 20,
    private val threshold: Long = 32L shl 20,
    private val now: () -> ZonedDateTime = ZonedDateTime::now,
) {
    private companion object {
        /** Rate limit, restart, or a proxy without its server. */
        val SERVER_BUSY = setOf(429, 502, 503, 504)
    }
    private val tus = TusClient(api)
    private class RemovedSignal : Exception()

    suspend fun upload(entry: UploadEntry, onProgress: (Long) -> Unit = {}): UploadOutcome {
        val copy = queue.copyFile(entry.id)
        if (!copy.exists()) return UploadOutcome.Failed(UploadFailure.SOURCE_MISSING, null)
        // Never push truncated content over the user's file.
        if (copy.length() != entry.size) return UploadOutcome.Failed(UploadFailure.SOURCE_MISSING, "the upload copy is incomplete")
        return try {
            when (entry.kind) {
                UploadKind.CREATE -> UploadOutcome.Done(create(entry, copy, entry.name, entry.parentId, onProgress), null)
                UploadKind.REPLACE -> replace(entry, copy, onProgress)
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: RemovedSignal) {
            UploadOutcome.Removed
        } catch (e: SyncError) {
            map(e)
        }
    }

    private suspend fun create(entry: UploadEntry, copy: File, name: String, parentId: String, onProgress: (Long) -> Unit): SyncItem =
        if (copy.length() <= threshold) api.uploadNew(parentId, name, copy, OnConflict.RENAME, entry.modifiedAt, onProgress)
        else tus(entry, copy, TusTarget.Create(name, parentId), onProgress, restarted = false)

    private suspend fun replace(entry: UploadEntry, copy: File, onProgress: (Long) -> Unit): UploadOutcome {
        // Already decided (an earlier run hit 412): finish the conflict copy, tus resumes its Create upload.
        entry.conflictCopyName?.let { copyName ->
            return UploadOutcome.Done(create(entry, copy, copyName, entry.parentId, onProgress), copyName)
        }
        if (entry.asCopy) return uploadAsCopy(entry, copy, entry.parentId, onProgress)
        if (entry.itemId == null || entry.ifMatch == null) return UploadOutcome.Failed(UploadFailure.OTHER, "replace without base")
        val (itemId, ifMatch) = resolveBase(entry) ?: return UploadOutcome.Retry("waiting for the previous upload of this file")
        return try {
            val item = if (copy.length() <= threshold) api.replaceContent(itemId, copy, ifMatch, entry.modifiedAt, onProgress)
                       else tus(entry, copy, TusTarget.Replace(itemId, ifMatch), onProgress, restarted = false)
            UploadOutcome.Done(item, null)
        } catch (e: SyncError.Http) {
            when {
                // Our own content: an earlier attempt was applied but its response got lost.
                e.status == 412 && e.item?.let { holds(it, itemId, copy) } == true -> UploadOutcome.Done(e.item, null)
                // Changed on the server meanwhile: keep our content as a conflict copy next to it (§6.3).
                e.status == 412 && e.code == ErrorCodes.CONFLICT -> uploadAsCopy(entry, copy, e.item?.parentId ?: entry.parentId, onProgress)
                // The file was deleted meanwhile: the content is not lost, it comes back as a new file (Spec-Klärung 9).
                e.status == 404 && e.code == ErrorCodes.NOT_FOUND -> {
                    val fresh = queue.update(entry.id) { it.copy(tusUrl = null, tusOffset = 0, sent = 0) } ?: throw RemovedSignal()
                    UploadOutcome.Done(create(fresh, copy, entry.name, entry.parentId, onProgress), null)
                }
                else -> throw e
            }
        }
    }

    private suspend fun holds(item: SyncItem, itemId: String, copy: File): Boolean = withContext(Dispatchers.IO) {
        item.id == itemId && item.size == copy.length() && item.sha256.equals(sha256Hex(copy), ignoreCase = true)
    }

    private suspend fun uploadAsCopy(entry: UploadEntry, copy: File, parentId: String, onProgress: (Long) -> Unit): UploadOutcome {
        val copyName = ConflictNaming.name(entry.name, deviceName, conflictWord, now())
        // Persist the decision first: an interrupted copy upload must resume as the conflict copy.
        val fresh = queue.update(entry.id) {
            it.copy(conflictCopyName = copyName, parentId = parentId, tusUrl = null, tusOffset = 0, sent = 0)
        } ?: throw RemovedSignal()
        return UploadOutcome.Done(create(fresh, copy, copyName, parentId, onProgress), copyName)
    }

    /**
     * Target file and `If-Match` of a replace. One chained after an earlier upload of the same file is based on
     * that upload's result: the same file at its new etag, or the file it was recreated as (deleted meanwhile).
     * After a conflict copy or a failure the entry keeps its own base. Null while the earlier upload is pending.
     */
    private suspend fun resolveBase(entry: UploadEntry): Pair<String, String>? {
        val own = entry.itemId!! to entry.ifMatch!!
        val previousId = entry.chainAfter ?: return own
        val previous = queue.entry(previousId) ?: return own
        return when (previous.status) {
            UploadStatus.DONE -> {
                val resultId = previous.resultItemId
                val resultEtag = previous.resultEtag
                if (previous.conflictCopyName == null && resultId != null && resultEtag != null) resultId to resultEtag else own
            }
            UploadStatus.FAILED -> own
            UploadStatus.WAITING, UploadStatus.UPLOADING -> null
        }
    }

    private suspend fun tus(entry: UploadEntry, copy: File, target: TusTarget, onProgress: (Long) -> Unit, restarted: Boolean): SyncItem {
        val length = copy.length()
        var url: HttpUrl? = entry.tusUrl?.toHttpUrlOrNull()?.takeIf { SyncApi.sameOrigin(it, api.origin) }
        var offset = 0L
        if (url != null) {
            offset = try {
                checked(tus.head(url), length)
            } catch (e: SyncError.Http) {
                if (e.status == 404 || e.status == 410) { url = null; 0L } else throw e
            }
        }
        if (url == null) {
            when (val created = tus.create(length, target, entry.modifiedAt)) {
                is TusCreated.Completed -> return created.item
                is TusCreated.Created -> {
                    url = created.url
                    queue.update(entry.id) { it.copy(tusUrl = created.url.toString(), tusOffset = 0, sent = 0) } ?: throw RemovedSignal()
                }
            }
        }
        val uploadUrl = url!!
        onProgress(offset)
        var busy = 0
        while (true) {
            val chunk = minOf(chunkSize, length - offset)      // 0 at the final offset: retries a failed publish (§7.5)
            val base = offset
            val result = try {
                tus.patch(uploadUrl, offset, copy, chunk) { sent -> onProgress(base + sent) }
            } catch (e: SyncError.Http) {
                when (e.status) {
                    404, 410 -> {
                        // Our own fresh upload vanished again: a server problem, not a deleted file (no recreate).
                        if (restarted) throw SyncError.Transport(java.io.IOException("tus upload vanished (HTTP ${e.status})", e))
                        val fresh = queue.update(entry.id) { it.copy(tusUrl = null, tusOffset = 0, sent = 0) } ?: throw RemovedSignal()
                        return tus(fresh, copy, target, onProgress, restarted = true)
                    }
                    409, 423 -> {                                // offset mismatch / being published: re-read the offset
                        if (++busy > 3) throw e
                        delay(1_000)
                        offset = checked(tus.head(uploadUrl), length)
                        continue
                    }
                    else -> throw e
                }
            }
            busy = 0
            when (result) {
                is TusPatchResult.Completed -> return result.item
                is TusPatchResult.Offset -> {
                    if (chunk == 0L || result.offset <= base) throw SyncError.InvalidResponse("tus: no progress at offset $base")
                    offset = checked(result.offset, length)
                    queue.update(entry.id) { it.copy(tusOffset = offset, sent = offset) } ?: throw RemovedSignal()
                }
            }
        }
    }

    private fun checked(offset: Long, length: Long): Long =
        if (offset in 0..length) offset else throw SyncError.InvalidResponse("tus: Upload-Offset $offset outside the file ($length)")

    private fun map(e: SyncError): UploadOutcome = when (e) {
        is SyncError.SignInRequired -> UploadOutcome.Failed(UploadFailure.SIGNED_OUT, null)
        is SyncError.Transport ->
            if (e.refusedCertificate()?.isOf(api.origin) == true) UploadOutcome.CertificateRefused
            else UploadOutcome.Retry(e.message, accountWide = true)
        is SyncError.InvalidResponse -> UploadOutcome.Failed(UploadFailure.OTHER, e.message)
        is SyncError.Http -> when {
            e.status == 401 -> UploadOutcome.Failed(UploadFailure.SIGNED_OUT, e.serverMessage)
            e.status == 403 -> UploadOutcome.Failed(UploadFailure.READ_ONLY, e.serverMessage)
            e.status == 404 -> UploadOutcome.Failed(UploadFailure.TARGET_GONE, e.serverMessage)
            e.status == 413 -> UploadOutcome.Failed(UploadFailure.TOO_LARGE, e.serverMessage)
            e.status == 507 -> UploadOutcome.Failed(UploadFailure.INSUFFICIENT_STORAGE, e.serverMessage)
            e.status == 503 && e.code == ErrorCodes.SPACE_UNAVAILABLE -> UploadOutcome.Failed(UploadFailure.SPACE_UNAVAILABLE, e.serverMessage)
            e.status == 400 && e.code == ErrorCodes.INVALID_NAME -> UploadOutcome.Failed(UploadFailure.INVALID_NAME, e.serverMessage)
            // Nothing was stored: a login page of the network, or the server has a new address. Not this file's fault.
            e.status in 300..399 -> UploadOutcome.Retry("HTTP ${e.status}", accountWide = true)
            e.status in SERVER_BUSY -> UploadOutcome.Retry(e.serverMessage, accountWide = true)
            e.status == 423 || e.status >= 500 -> UploadOutcome.Retry(e.serverMessage)
            else -> UploadOutcome.Failed(UploadFailure.OTHER, e.serverMessage ?: "HTTP ${e.status}")
        }
    }
}
