package tech.jensk.synclet.core.tls

import java.io.IOException
import javax.net.ssl.SSLException
import kotlinx.coroutines.runBlocking
import okhttp3.HttpUrl
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HeldCertificate
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.api.SyncError
import tech.jensk.synclet.core.testing.RecordingTokens
import tech.jensk.synclet.core.testing.TestCertificates
import tech.jensk.synclet.core.testing.origin
import tech.jensk.synclet.core.testing.sha256
import tech.jensk.synclet.core.testing.testClients
import tech.jensk.synclet.core.testing.tlsServer

/** Also run with Android's TLS provider: [ServerClientsConscryptTest]. */
open class ServerClientsTest {
    private val servers = ArrayList<MockWebServer>()
    private val clients = testClients()
    @After fun tearDown() = servers.forEach { it.shutdown() }

    private fun server(certificate: HeldCertificate, port: Int = 0) = tlsServer(certificate, port).also { servers += it }

    private fun get(client: OkHttpClient, url: HttpUrl): Int = client.newCall(Request.Builder().url(url).build()).execute().use { it.code }

    private fun refused(client: OkHttpClient, server: MockWebServer, host: String = "localhost"): ServerCertificate {
        val before = server.requestCount
        val e = assertThrows(IOException::class.java) { get(client, server.origin(host)) }
        assertEquals("nothing may be sent", before, server.requestCount)
        assertNotNull("no refusal in $e", e.refusedCertificate())
        return e.refusedCertificate()!!
    }

    @Test fun aTrustedCertificateNeedsNoPin() {
        val server = server(TestCertificates.issued())
        server.enqueue(MockResponse())
        assertEquals(200, get(clients.client(server.origin(), null), server.origin()))
    }

    @Test fun aTrustedCertificateAlsoPassesBesideAPin() {
        val server = server(TestCertificates.issued())
        server.enqueue(MockResponse())
        assertEquals(200, get(clients.client(server.origin(), TestCertificates.selfSigned().sha256), server.origin()))
    }

    @Test fun aSelfSignedCertificateIsRefusedAndDescribed() {
        val certificate = TestCertificates.selfSigned()
        val server = server(certificate)
        val refused = refused(clients.client(server.origin(), null), server)
        assertEquals(ServerCertificate("localhost", server.port, certificate.sha256, certificate.certificate.notAfter.time,
            listOf(CertificateProblem.SELF_SIGNED)), refused)
        assertTrue(refused.isOf(server.origin()))
    }

    @Test fun theAcceptedCertificatePasses() {
        val certificate = TestCertificates.selfSigned()
        val server = server(certificate)
        server.enqueue(MockResponse())
        assertEquals(200, get(clients.client(server.origin(), certificate.sha256), server.origin()))
    }

    @Test fun anotherCertificateOnTheSameServerIsRefused() {
        val server = server(TestCertificates.selfSigned())
        refused(clients.client(server.origin(), TestCertificates.selfSigned().sha256), server)
    }

    @Test fun aPrivateAuthorityIsAnUnknownIssuer() {
        val authority = HeldCertificate.Builder().certificateAuthority(0).commonName("Private CA").build()
        val certificate = HeldCertificate.Builder().commonName("localhost").addSubjectAlternativeName("localhost").signedBy(authority).build()
        val server = server(certificate)
        assertEquals(listOf(CertificateProblem.UNKNOWN_ISSUER), refused(clients.client(server.origin(), null), server).problems)
        // Accepting the leaf does not accept its issuer.
        val sibling = HeldCertificate.Builder().commonName("localhost").addSubjectAlternativeName("localhost").signedBy(authority).build()
        refused(clients.client(server.origin(), sibling.sha256), server)
    }

    @Test fun thePinIsNotGoodForAnotherPort() {
        val certificate = TestCertificates.selfSigned()
        val accepted = server(certificate)
        val other = server(certificate)
        refused(clients.client(accepted.origin(), certificate.sha256), other)
    }

    @Test fun thePinIsNotGoodForAnotherHost() {
        val certificate = TestCertificates.selfSigned("localhost", "127.0.0.1")
        val server = server(certificate)
        val client = clients.client(server.origin(), certificate.sha256)
        server.enqueue(MockResponse())
        assertEquals(200, get(client, server.origin()))
        refused(client, server, "127.0.0.1")
    }

    @Test fun aRedirectToAnotherServerIsValidatedNormally() {
        val certificate = TestCertificates.selfSigned()
        val server = server(certificate)
        val other = server(certificate)
        server.enqueue(MockResponse().setResponseCode(302).setHeader("Location", other.origin().toString()))
        val e = assertThrows(IOException::class.java) { get(clients.client(server.origin(), certificate.sha256), server.origin()) }
        assertEquals(other.port, e.refusedCertificate()!!.port)
        assertEquals(0, other.requestCount)
    }

    @Test fun anExpiredCertificateIsRefusedUntilAccepted() {
        val certificate = TestCertificates.expired()
        val server = server(certificate)
        assertTrue(CertificateProblem.EXPIRED in refused(clients.client(server.origin(), null), server).problems)
        server.enqueue(MockResponse())
        assertEquals(200, get(clients.client(server.origin(), certificate.sha256), server.origin()))
    }

    @Test fun aWrongNameIsRefusedUntilAccepted() {
        for (certificate in listOf(TestCertificates.selfSigned("other.example"), TestCertificates.issued("other.example"))) {
            val server = server(certificate)
            assertTrue(CertificateProblem.WRONG_NAME in refused(clients.client(server.origin(), null), server).problems)
            val pinned = clients.client(server.origin(), certificate.sha256)
            server.enqueue(MockResponse())
            assertEquals(200, get(pinned, server.origin()))
            // The chain of the issued one is fine, so only the name keeps it out elsewhere.
            refused(pinned, server(certificate))
            refused(pinned, server, "127.0.0.1")
        }
    }

    @Test fun aWrongNameOfAnotherTrustedCertificateIsRefusedBesideAPin() {
        val server = server(TestCertificates.issued("other.example"))
        refused(clients.client(server.origin(), TestCertificates.issued("other.example").sha256), server)
    }

    @Test fun aPlainClientOfTheSameBaseStaysStrictAfterAnAcceptedConnection() {
        val certificate = TestCertificates.selfSigned()
        val server = server(certificate)
        server.enqueue(MockResponse())
        get(clients.client(server.origin(), certificate.sha256), server.origin())       // leaves a pooled connection
        refused(clients.client(server.origin(), null), server)
    }

    @Test fun theTokenIsNotSentToAnUntrustedServer() = runBlocking {
        val certificate = TestCertificates.selfSigned()
        val server = server(certificate)
        val strict = SyncApi(server.origin(), clients.client(server.origin(), null), RecordingTokens())
        val e = runCatching { strict.item("root") }.exceptionOrNull()
        assertTrue(e is SyncError.Transport && e.refusedCertificate() != null)
        assertEquals(0, server.requestCount)
    }

    @Test fun otherFailuresAreNoRefusal() {
        val server = server(TestCertificates.issued())
        val url = server.origin()
        server.shutdown()
        assertNull(assertThrows(IOException::class.java) { get(clients.client(url, null), url) }.refusedCertificate())
        assertNull(SSLException("reset").refusedCertificate())
    }

    @Test fun aRefusalOfTheSecondAddressOfAHostIsFound() {
        val refusal = CertificateRefusedException(ServerCertificate("h", 443, "00", 0, emptyList()), null)
        val e = IOException("first address").apply { addSuppressed(SSLException("handshake", refusal)) }
        assertEquals("h", e.refusedCertificate()!!.host)
    }

    @Test fun theFingerprintReadsLikeOpenssl() {
        assertEquals("AB:01:02:03:04:05:06:07\n08:FF", ServerCertificate.display("ab0102030405060708ff"))
    }
}
