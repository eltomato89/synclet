package tech.jensk.synclet

import android.app.Application
import androidx.test.core.app.ApplicationProvider
import androidx.work.testing.WorkManagerTestInitHelper
import java.io.File
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import tech.jensk.synclet.core.account.Account
import tech.jensk.synclet.core.account.AccountStore
import tech.jensk.synclet.core.upload.WorkingCopies
import tech.jensk.synclet.core.upload.WorkingEdit
import tech.jensk.synclet.testing.F1

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], application = Application::class)
class AppGraphStartupTest {
    @Test fun anEditLeftByAKilledProcessIsQueuedAtStartup() = runBlocking {
        val app = ApplicationProvider.getApplicationContext<Application>()
        WorkManagerTestInitHelper.initializeTestWorkManager(app)
        AccountStore(File(app.filesDir, "accounts.json")).upsert(
            Account(key = "srv:u1", serverUrl = "https://synclet.example", userId = "u1", username = "jens", displayName = "Jens"))
        val edit = WorkingEdit(accountKey = "srv:u1", itemId = F1, parentId = "root", name = "a.txt", ifMatch = "v3")
        WorkingCopies(File(app.filesDir, "provider-work")).run { file(edit).writeText("half"); save(edit) }

        val graph = AppGraph(app)
        withTimeout(10_000) { graph.awaitReady() }

        val entry = graph.uploadQueue.entries.value.single()
        assertEquals("a.txt", entry.name)
        assertEquals("half", graph.uploadQueue.copyFile(entry.id).readText())
    }
}
