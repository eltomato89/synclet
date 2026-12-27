package tech.jensk.synclet

import android.app.Application
import androidx.test.core.app.ApplicationProvider
import androidx.work.testing.WorkManagerTestInitHelper
import java.io.File
import java.util.concurrent.CopyOnWriteArrayList
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import tech.jensk.synclet.core.account.Account
import tech.jensk.synclet.core.account.AccountStore
import tech.jensk.synclet.core.api.AppTokens
import tech.jensk.synclet.core.api.PublicUser
import tech.jensk.synclet.core.tls.ServerCertificate
import tech.jensk.synclet.core.upload.UploadFailure
import tech.jensk.synclet.core.upload.UploadOutcome
import tech.jensk.synclet.core.upload.UploadStatus
import tech.jensk.synclet.core.upload.WorkingCopies
import tech.jensk.synclet.core.upload.WorkingEdit
import tech.jensk.synclet.testing.F1
import tech.jensk.synclet.testing.FakeAndroidKeyStore
import tech.jensk.synclet.testing.fileItem
import tech.jensk.synclet.testing.itemJson
import tech.jensk.synclet.ui.accounts.AccountsViewModel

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

    /** From http in the home network to https under a domain name: what waits for the account goes to the new address. */
    @Test fun uploadsSurviveANewAddressOfTheServer() = runBlocking {
        FakeAndroidKeyStore.install()
        val app = ApplicationProvider.getApplicationContext<Application>()
        WorkManagerTestInitHelper.initializeTestWorkManager(app)
        AccountStore(File(app.filesDir, "accounts.json")).upsert(
            Account(key = "srv:u1", serverUrl = "http://192.0.2.1:3000", userId = "u1", username = "jens", displayName = "Jens"))
        val graph = AppGraph(app)
        withTimeout(10_000) { graph.awaitReady() }
        val waiting = graph.uploadQueue.enqueueCreate("srv:u1", "root", "", "a.txt", { "hello".byteInputStream() })
        val signedOut = graph.uploadQueue.enqueueCreate("srv:u1", "root", "", "b.txt", { "world".byteInputStream() })
        graph.uploadQueue.markFailed(signedOut.id, UploadFailure.SIGNED_OUT, null)

        val certificate = HeldCertificate.Builder().commonName("localhost").addSubjectAlternativeName("localhost").build()
        val server = MockWebServer().apply {
            useHttps(HandshakeCertificates.Builder().heldCertificate(certificate).build().sslSocketFactory(), false)
            start()
        }
        try {
            val account = """{"userId":"u1","displayName":"Jens","organizationId":"srv:u1","slug":"jens","spaces":[],"cursor":"1"}"""
            val device = """{"id":"d1","name":"Pixel 9","platform":"android","appVersion":"0.1.5","createdAt":"2026-10-16T08:00:00.000Z"}"""
            val uploads = CopyOnWriteArrayList<String>()
            server.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest): MockResponse = when (request.requestUrl!!.encodedPath) {
                    "/api/sync/v1/devices" -> MockResponse().setResponseCode(201).setBody("""{"device":$device,"token":"syd_new","account":$account}""")
                    "/api/sync/v1/account" -> MockResponse().setBody(account)
                    "/api/sync/v1/items/upload" -> {
                        uploads += "${request.requestUrl!!.queryParameter("name")} ${request.body.readUtf8()} ${request.getHeader("Authorization")}"
                        MockResponse().setResponseCode(201).setBody(itemJson(fileItem(F1, "x")))
                    }
                    else -> MockResponse().setResponseCode(204)
                }
            }
            val origin = server.url("/").newBuilder().host("localhost").build()
            graph.accounts.completeBrowserLogin(origin, AppTokens("jwt", "syr", PublicUser("u1", "jens", "Jens", null, "admin")),
                ServerCertificate.fingerprint(certificate.certificate), signInAgain = "srv:u1")

            assertEquals(setOf(waiting.id, signedOut.id),
                graph.uploadQueue.entries.value.filter { it.status == UploadStatus.WAITING }.map { it.id }.toSet())
            repeat(2) {
                val entry = graph.uploadQueue.claimNext("srv:u1")!!
                val outcome = graph.uploader("srv:u1")!!.upload(entry) as UploadOutcome.Done
                graph.uploadQueue.markDone(entry.id, outcome.item, null)
            }
            assertEquals(setOf("a.txt hello Bearer syd_new", "b.txt world Bearer syd_new"), uploads.toSet())
        } finally {
            server.shutdown()
        }
    }

    @Test fun aSignOutThatCannotBeStoredIsReportedAndCanBeRepeated() = runBlocking {
        val app = ApplicationProvider.getApplicationContext<Application>()
        WorkManagerTestInitHelper.initializeTestWorkManager(app)
        AccountStore(File(app.filesDir, "accounts.json")).upsert(
            Account(key = "srv:u1", serverUrl = "https://synclet.example", userId = "u1", username = "jens", displayName = "Jens", needsSignIn = true))
        val graph = AppGraph(app)
        withTimeout(10_000) { graph.awaitReady() }
        val vm = AccountsViewModel(graph)
        val blocked = File(app.filesDir, "accounts.json.tmp").apply { mkdirs() }        // accounts.json cannot be written
        vm.signOut("srv:u1")
        withTimeout(10_000) { vm.error.first { it != null } }
        assertEquals(1, graph.accounts().size)
        vm.errorShown()
        blocked.delete()
        vm.signOut("srv:u1")
        withTimeout(10_000) { graph.accounts.accounts.first { it.isEmpty() } }
        assertNull(vm.error.value)
    }
}
