package tech.jensk.synclet.core.testing

import java.util.concurrent.TimeUnit
import javax.net.ssl.X509TrustManager
import okhttp3.HttpUrl
import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import tech.jensk.synclet.core.tls.ServerCertificate
import tech.jensk.synclet.core.tls.ServerClients

/** Generated per run; no key or certificate is stored in the repository. */
object TestCertificates {
    val authority: HeldCertificate = HeldCertificate.Builder().commonName("Test CA").certificateAuthority(0).build()

    /** What the device trusts in these tests: only [authority]. Built per use: Robolectric swaps the TLS provider of the JVM. */
    val system: X509TrustManager get() = HandshakeCertificates.Builder().addTrustedCertificate(authority.certificate).build().trustManager

    fun issued(vararg names: String = arrayOf("localhost")): HeldCertificate = named(names).signedBy(authority).build()
    fun selfSigned(vararg names: String = arrayOf("localhost")): HeldCertificate = named(names).build()
    fun expired(): HeldCertificate = named(arrayOf("localhost")).validityInterval(1_000, 2_000).build()

    private fun named(names: Array<out String>) = HeldCertificate.Builder().commonName(names.first())
        .apply { names.forEach { addSubjectAlternativeName(it) } }
}

val HeldCertificate.sha256: String get() = ServerCertificate.fingerprint(certificate)

fun tlsServer(certificate: HeldCertificate, port: Int = 0): MockWebServer = MockWebServer().apply {
    useHttps(HandshakeCertificates.Builder().heldCertificate(certificate).build().sslSocketFactory(), false)
    start(port)
}

fun MockWebServer.origin(host: String = "localhost"): HttpUrl = url("/").newBuilder().host(host).build()

fun testClients(base: OkHttpClient = OkHttpClient.Builder().connectTimeout(5, TimeUnit.SECONDS).build()) =
    ServerClients(base, TestCertificates.system)
