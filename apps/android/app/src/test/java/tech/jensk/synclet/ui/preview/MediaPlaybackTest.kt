package tech.jensk.synclet.ui.preview

import android.net.Uri
import androidx.media3.common.C
import androidx.media3.datasource.DataSpec
import androidx.media3.datasource.HttpDataSource
import androidx.media3.datasource.okhttp.OkHttpDataSource
import java.io.File
import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertThrows
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import tech.jensk.synclet.core.account.AccountSession
import tech.jensk.synclet.core.account.AccountTokens
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.api.SyncHttp
import tech.jensk.synclet.core.cache.FileCache
import tech.jensk.synclet.core.cache.ListingCache
import tech.jensk.synclet.core.tls.ServerCertificate
import tech.jensk.synclet.core.tls.ServerClients
import tech.jensk.synclet.core.tls.refusedCertificate
import tech.jensk.synclet.testing.F1
import tech.jensk.synclet.testing.MainDispatcherRule
import tech.jensk.synclet.testing.fileItem

/** What the player loads with: the account's own client, as the player uses it. */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class MediaPlaybackTest {
    @get:Rule val main = MainDispatcherRule()
    @get:Rule val tmp = TemporaryFolder()
    private val certificate = HeldCertificate.Builder().commonName("localhost").addSubjectAlternativeName("localhost").build()
    private val server = MockWebServer()
    private val clients = ServerClients(SyncHttp.client("test"))
    @Volatile private lateinit var client: OkHttpClient

    @Before fun setUp() {
        server.useHttps(HandshakeCertificates.Builder().heldCertificate(certificate).build().sslSocketFactory(), false)
        server.start()
    }
    @After fun tearDown() = server.shutdown()

    private fun url() = server.url("/api/sync/v1/content?dt=token").newBuilder().host("localhost").build()

    private fun source(): OkHttpDataSource {
        val tokens = AccountTokens("k", "syd_test") { _, _ -> }
        val session = AccountSession("k", SyncApi(url().resolve("/")!!, tokens) { client }, tokens) { null }
        // Known already, so the view model does not ask the server and take the answer meant for the player.
        val listing = ListingCache().apply { putItem("k", fileItem(F1, "a.mp4")) }
        val vm = PreviewViewModel(session, "k", null, F1, listing, FileCache(File(tmp.root, "files")))
        return OkHttpDataSource.Factory(vm.mediaCalls).createDataSource()
    }

    private fun read(source: OkHttpDataSource): String {
        source.open(DataSpec(Uri.parse(url().toString())))
        val buffer = ByteArray(16)
        val n = source.read(buffer, 0, buffer.size)
        source.close()
        return if (n == C.RESULT_END_OF_INPUT) "" else String(buffer, 0, n)
    }

    @Test fun onlyAnAcceptedCertificatePlaysAndAtOnce() {
        client = clients.client(url(), null)
        val source = source()
        val refused = assertThrows(HttpDataSource.HttpDataSourceException::class.java) { read(source) }
        assertNotNull(refused.refusedCertificate())
        client = clients.client(url(), ServerCertificate.fingerprint(certificate.certificate))
        server.enqueue(MockResponse().setBody("media"))
        assertEquals("media", read(source))
    }

    @Test fun theDownloadTokenIsNotSentToAnotherAddress() {
        val other = MockWebServer().apply { start() }
        try {
            client = clients.client(url(), ServerCertificate.fingerprint(certificate.certificate))
            server.enqueue(MockResponse().setResponseCode(302).setHeader("Location", other.url("/x?dt=token").toString()))
            val e = assertThrows(HttpDataSource.InvalidResponseCodeException::class.java) { read(source()) }
            assertEquals(302, e.responseCode)
            assertEquals(0, other.requestCount)
            assertEquals(1, server.requestCount)
        } finally {
            other.shutdown()
        }
    }
}
