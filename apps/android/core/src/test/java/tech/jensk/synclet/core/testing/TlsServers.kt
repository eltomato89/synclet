package tech.jensk.synclet.core.testing

import java.net.InetAddress
import java.net.Socket
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocketFactory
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

fun tlsServer(certificate: HeldCertificate): MockWebServer = MockWebServer().apply {
    useHttps(serverSockets(certificate), false)
    start()
}

private fun serverSockets(certificate: HeldCertificate): SSLSocketFactory =
    HandshakeCertificates.Builder().heldCertificate(certificate).build().sslSocketFactory()

/**
 * TLS sockets of a server whose certificate can be replaced while it keeps listening. Restarting a server on the same
 * port instead fails now and then on Linux, while its old connections are still closing.
 */
class ReplaceableCertificate(certificate: HeldCertificate) : SSLSocketFactory() {
    @Volatile private var current = serverSockets(certificate)
    fun replace(certificate: HeldCertificate) { current = serverSockets(certificate) }

    override fun createSocket(socket: Socket, host: String?, port: Int, autoClose: Boolean): Socket =
        current.createSocket(socket, host, port, autoClose)
    override fun createSocket(host: String, port: Int): Socket = throw UnsupportedOperationException()
    override fun createSocket(host: String, port: Int, localHost: InetAddress, localPort: Int): Socket = throw UnsupportedOperationException()
    override fun createSocket(host: InetAddress, port: Int): Socket = throw UnsupportedOperationException()
    override fun createSocket(address: InetAddress, port: Int, localAddress: InetAddress, localPort: Int): Socket =
        throw UnsupportedOperationException()
    override fun getDefaultCipherSuites(): Array<String> = current.defaultCipherSuites
    override fun getSupportedCipherSuites(): Array<String> = current.supportedCipherSuites
}

fun MockWebServer.origin(host: String = "localhost"): HttpUrl = url("/").newBuilder().host(host).build()

fun testClients(base: OkHttpClient = OkHttpClient.Builder().connectTimeout(5, TimeUnit.SECONDS).build()) =
    ServerClients(base, TestCertificates.system)
