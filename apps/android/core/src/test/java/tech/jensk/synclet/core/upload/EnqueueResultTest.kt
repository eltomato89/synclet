package tech.jensk.synclet.core.upload

import java.io.File
import java.io.IOException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class EnqueueResultTest {
    @get:Rule val tmp = TemporaryFolder()

    @Test fun anUnreadableSourceDoesNotCostTheOthers() = runBlocking {
        val queue = UploadQueue(File(tmp.root, "uploads"))
        val result = enqueueEach(listOf("1", "2", "3", "4", "5")) { name ->
            queue.enqueueCreate("k", "root", "", name, { if (name == "3") throw IOException("gone") else name.byteInputStream() })
        }
        assertEquals(EnqueueResult(4, listOf("3")), result)
        assertEquals(listOf("1", "2", "4", "5"), queue.entries.value.map { it.name })
    }
}
