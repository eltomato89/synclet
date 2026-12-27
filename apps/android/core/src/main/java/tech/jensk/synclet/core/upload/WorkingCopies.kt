package tech.jensk.synclet.core.upload

import android.util.Log
import java.io.File
import java.io.FileOutputStream
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import tech.jensk.synclet.core.api.SyncJson
import tech.jensk.synclet.core.api.sha256Hex
import tech.jensk.synclet.core.api.shortKey

/** One edit by another app: everything needed to upload its working copy, even after the process died. */
@Serializable
data class WorkingEdit(
    val id: String = UUID.randomUUID().toString(),   // name of the working copy and id of its queue entry
    val accountKey: String,
    val itemId: String,
    val parentId: String,
    val parentName: String = "",
    val name: String,
    val ifMatch: String,                             // content etag when the document was opened
    val chainAfter: String? = null,                  // the pending upload the content is based on
    val baseSha: String? = null,                     // hash of the content the writer started from; null = started empty
    val closed: Boolean = false,                     // the other app closed the file normally: the content is complete
)

/**
 * Files other apps write to through the DocumentsProvider, until the upload queue has them:
 *   <dir>/<shortKey>/<id>        the content
 *   <dir>/<shortKey>/<id>.json   its [WorkingEdit]
 * They hold the user's only copy of an edit, so they live in `filesDir` and go only once the queue owns the content.
 */
class WorkingCopies(private val dir: File) {
    private fun accountDir(accountKey: String) = File(dir, shortKey(accountKey))
    private fun sidecar(edit: WorkingEdit) = File(accountDir(edit.accountKey), "${edit.id}$SIDECAR")

    fun file(edit: WorkingEdit): File = File(accountDir(edit.accountKey).apply { mkdirs() }, edit.id)

    /** Records [edit], durably; must happen before the other app gets the file. */
    fun save(edit: WorkingEdit) {
        val target = sidecar(edit)
        val tmp = File(target.path + ".tmp")
        FileOutputStream(tmp).use { out ->
            out.write(SyncJson.encodeToString(WorkingEdit.serializer(), edit).toByteArray(Charsets.UTF_8))
            out.fd.sync()
        }
        Files.move(tmp.toPath(), target.toPath(), StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
    }

    /** False when [file] holds nothing the user could miss: no change, or a file emptied and never written. */
    fun hasContent(edit: WorkingEdit, file: File = file(edit)): Boolean =
        if (edit.baseSha == null) file.length() > 0 else sha256Hex(file) != edit.baseSha

    /** The queue owns the content now (or there is none): forgets the edit. */
    fun discard(edit: WorkingEdit) {
        file(edit).delete()
        sidecar(edit).delete()
    }

    /** Sign-out: the account's working copies of open writers go too (their close then uploads nothing). */
    fun clearAccount(accountKey: String) { accountDir(accountKey).deleteRecursively() }

    /**
     * Hands edits left behind by a killed process to [queue]. Call once at startup, after [UploadQueue.load] and before
     * [UploadQueue.prune] and before any document is opened. A closed edit is queued as the replace it was; one that
     * was still being written may be incomplete and is uploaded as a copy, never over the original. Edits of accounts
     * outside [accountKeys] and edits that cannot be handed over stay for a later start.
     */
    suspend fun recover(queue: UploadQueue, accountKeys: Set<String>) = withContext(Dispatchers.IO) {
        for (accountDir in dir.listFiles().orEmpty()) {
            val files = accountDir.listFiles().orEmpty()
            val sidecars = files.filter { it.name.endsWith(SIDECAR) }
            // No sidecar: the process died before the other app got the file, so nobody wrote to it.
            files.filter { !it.name.endsWith(SIDECAR) && File(it.path + SIDECAR) !in sidecars }.forEach { it.delete() }
            for (sidecar in sidecars) {
                try {
                    val edit = SyncJson.decodeFromString(WorkingEdit.serializer(), sidecar.readText())
                    if (edit.accountKey in accountKeys) { handOver(edit, queue); discard(edit) }
                } catch (e: CancellationException) {
                    throw e
                } catch (e: Exception) {
                    Log.w("SyncletUploads", "could not recover an edit (${e.javaClass.simpleName})")
                }
            }
        }
    }

    private suspend fun handOver(edit: WorkingEdit, queue: UploadQueue) {
        val work = file(edit)
        val queued = queue.copyFile(edit.id)         // the content may already have been moved there, see UploadQueue.keepFailed
        if (queue.entry(edit.id) != null && queued.exists()) return
        val content = if (work.exists()) work else queued
        if (!content.exists()) return
        when {
            !edit.closed && !hasContent(edit, content) -> content.delete()
            edit.closed -> queue.enqueueReplace(edit.accountKey, edit.itemId, edit.parentId, edit.parentName, edit.name,
                edit.ifMatch, content, edit.chainAfter, id = edit.id)
            else -> queue.enqueueAsCopy(edit, content)
        }
    }

    private companion object { const val SIDECAR = ".json" }
}
