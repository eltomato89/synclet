package tech.jensk.synclet.core.upload

import java.io.File
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import tech.jensk.synclet.core.api.sha256Hex
import tech.jensk.synclet.core.testing.F1

/** Edits left behind by a killed process. Every test starts a "new process": fresh queue and WorkingCopies on the same directories. */
class WorkingCopiesTest {
    @get:Rule val tmp = TemporaryFolder()
    private val queueDir get() = File(tmp.root, "uploads")
    private val workDir get() = File(tmp.root, "work")
    private fun queue() = UploadQueue(queueDir)
    private fun copies() = WorkingCopies(workDir)
    private fun workFiles() = workDir.walkTopDown().filter { it.isFile }.toList()

    private fun orphan(text: String, baseSha: String? = null, closed: Boolean = false, account: String = "k"): WorkingEdit {
        val edit = WorkingEdit(accountKey = account, itemId = F1, parentId = "root", parentName = "My Files", name = "a.txt",
            ifMatch = "v3", baseSha = baseSha, closed = closed)
        copies().run { file(edit).writeText(text); save(edit) }
        return edit
    }

    private suspend fun restart(accounts: Set<String> = setOf("k")): UploadQueue =
        queue().also { it.load(); copies().recover(it, accounts); it.prune() }

    @Test fun anInterruptedEditIsQueuedAsACopy() = runBlocking {
        orphan("half")
        val q = restart()
        val entry = q.entries.value.single()
        assertEquals(UploadStatus.WAITING, entry.status)
        assertTrue(entry.asCopy)                               // possibly half a file: never over the original
        assertEquals("half", q.copyFile(entry.id).readText())
        assertNull(q.pendingReplace("k", F1))                  // and never served as the file's content
        assertTrue(workFiles().isEmpty())
    }

    @Test fun aClosedEditIsQueuedAsTheReplaceItWas() = runBlocking {
        orphan("done", closed = true)
        val entry = restart().entries.value.single()
        assertFalse(entry.asCopy)
        assertEquals("v3", entry.ifMatch)
        assertEquals(4L, entry.size)
    }

    @Test fun anUnchangedOrEmptyInterruptedEditIsForgotten() = runBlocking {
        orphan("same", baseSha = sha256Hex("same"))
        orphan("")
        assertTrue(restart().entries.value.isEmpty())
        assertTrue(workFiles().isEmpty())
    }

    @Test fun editsOfUnknownAccountsStay() = runBlocking {
        orphan("other", account = "other")
        assertTrue(restart().entries.value.isEmpty())
        assertEquals(2, workFiles().size)
    }

    @Test fun anEditThatCannotBeRecoveredStaysForTheNextStart() = runBlocking {
        orphan("half")
        val blocked = File(queueDir, "queue.json.tmp").apply { mkdirs() }
        assertTrue(restart().entries.value.isEmpty())
        assertEquals(2, workFiles().size)
        blocked.delete()
        assertEquals(1, restart().entries.value.size)
    }

    @Test fun aRecordedEntryWhoseCopyWasNotMovedYetGetsIt() = runBlocking {
        val edit = orphan("done", closed = true)
        // Killed between recording the entry and moving the copy.
        queue().run { enqueueReplace("k", F1, "root", "", "a.txt", "v3", tmp.newFile().apply { writeText("done") }, null, edit.id); copyFile(edit.id).delete() }
        val q = restart()
        assertEquals(edit.id, q.entries.value.single().id)
        assertEquals("done", q.copyFile(edit.id).readText())
    }

    @Test fun aFailedEditWhoseEntryNeverReachedTheDiskIsRecovered() = runBlocking {
        val edit = orphan("done", closed = true)
        val blocked = File(queueDir, "queue.json.tmp").apply { mkdirs() }
        assertFalse(queue().keepFailed(edit, copies().file(edit), UploadFailure.OTHER, null))
        blocked.delete()
        val q = restart()
        assertEquals("done", q.copyFile(q.entries.value.single().id).readText())
        assertEquals(UploadStatus.WAITING, q.entries.value.single().status)
    }

    @Test fun aFailedHandOverLeavesTheWorkingCopyIntact() = runBlocking {
        val q = queue()
        val first = q.enqueueReplace("k", F1, "root", "", "a.txt", "v3", tmp.newFile().apply { writeText("one") }, null)
        val work = tmp.newFile().apply { writeText("newer") }
        File(queueDir, "queue.json.tmp").mkdirs()
        try { q.enqueueReplace("k", F1, "root", "", "a.txt", "v3", work, null); org.junit.Assert.fail() } catch (e: java.io.IOException) { }
        assertEquals("newer", work.readText())
        assertEquals("one", q.copyFile(first.id).readText())   // the queued one is still valid
        assertEquals(3L, q.entry(first.id)!!.size)
    }

    @Test fun retryingAnIncompleteEditTakesItsCurrentSize() = runBlocking {
        val q = queue()
        val edit = orphan("half")
        q.keepFailed(edit, copies().file(edit), UploadFailure.INCOMPLETE, null)
        q.copyFile(edit.id).appendText(" and the rest")        // detachFd(): the other app went on writing
        q.retry(edit.id)
        assertEquals(17L, q.entry(edit.id)!!.size)
    }
}
