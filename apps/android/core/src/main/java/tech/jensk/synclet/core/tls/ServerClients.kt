package tech.jensk.synclet.core.tls

import android.annotation.SuppressLint
import java.net.InetAddress
import java.net.Socket
import java.security.KeyStore
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.ConcurrentHashMap
import javax.net.ssl.HostnameVerifier
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngine
import javax.net.ssl.SSLPeerUnverifiedException
import javax.net.ssl.SSLSession
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.TrustManager
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509ExtendedTrustManager
import javax.net.ssl.X509TrustManager
import okhttp3.HttpUrl
import okhttp3.OkHttpClient
import okhttp3.internal.tls.OkHostnameVerifier

/**
 * The only source of HTTP clients. Every client validates like the system does; one with a pin additionally accepts
 * exactly the certificate with that SHA-256 from exactly that origin (host and port), whatever is wrong with it.
 * Any other host, such as the target of a redirect, gets the system's validation alone.
 */
class ServerClients internal constructor(private val base: OkHttpClient, private val system: X509TrustManager) {
    constructor(base: OkHttpClient) : this(base, systemTrustManager())

    /** [pin]: SHA-256 (lower-case hex) of the certificate the user accepted for [origin], or null. */
    fun client(origin: HttpUrl, pin: String?): OkHttpClient {
        val pinned = if (pin != null && origin.isHttps) Pin(origin.host, origin.port, pin) else null
        val builder = base.newBuilder().sslSocketFactory(OriginSocketFactory(system, pinned), system)
        // Also keeps OkHttp from reusing a pinned HTTP/2 connection for another host: it does that only with its own verifier.
        if (pinned != null) builder.hostnameVerifier(PinnedHostnameVerifier(pinned))
        return builder.build()
    }

    private companion object {
        /** The platform's own (on Android: with the network security config; no user CAs in release builds). */
        fun systemTrustManager(): X509TrustManager =
            TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm()).apply { init(null as KeyStore?) }
                .trustManagers.filterIsInstance<X509TrustManager>().single()
    }
}

internal data class Pin(val host: String, val port: Int, val sha256: String)

/**
 * Gives each host and port its own TLS context, so the trust manager knows for certain which server it judges, and a
 * resumed session was always validated for the same server.
 */
private class OriginSocketFactory(private val system: X509TrustManager, private val pin: Pin?) : SSLSocketFactory() {
    private val factories = ConcurrentHashMap<Pair<String, Int>, SSLSocketFactory>()

    private fun factory(host: String, port: Int): SSLSocketFactory = factories.getOrPut(host to port) {
        val trust = OriginTrustManager(system, host, port, pin?.takeIf { it.host == host && it.port == port }?.sha256)
        SSLContext.getInstance("TLS").apply { init(null, arrayOf<TrustManager>(trust), null) }.socketFactory
    }

    override fun createSocket(socket: Socket, host: String, port: Int, autoClose: Boolean): Socket =
        factory(host, port).createSocket(socket, host, port, autoClose)

    override fun createSocket(host: String, port: Int): Socket = factory(host, port).createSocket(host, port)
    override fun createSocket(host: String, port: Int, localHost: InetAddress, localPort: Int): Socket =
        factory(host, port).createSocket(host, port, localHost, localPort)

    // Without a host name there is nothing to validate against (OkHttp never calls these).
    override fun createSocket(host: InetAddress, port: Int): Socket = throw UnsupportedOperationException()
    override fun createSocket(address: InetAddress, port: Int, localAddress: InetAddress, localPort: Int): Socket =
        throw UnsupportedOperationException()

    private val defaults by lazy { SSLContext.getInstance("TLS").apply { init(null, arrayOf<TrustManager>(system), null) }.socketFactory }
    override fun getDefaultCipherSuites(): Array<String> = defaults.defaultCipherSuites
    override fun getSupportedCipherSuites(): Array<String> = defaults.supportedCipherSuites
}

/**
 * Judges the certificate of one server: the system's check and the host name, always first. When one of them fails,
 * only the certificate the user accepted for this very server passes; everything else throws.
 */
@SuppressLint("CustomX509TrustManager")   // stricter than the platform's: it never accepts what is neither trusted nor pinned
internal class OriginTrustManager(
    private val system: X509TrustManager, private val host: String, private val port: Int, private val pinnedSha256: String?,
) : X509ExtendedTrustManager() {
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) =
        check(chain) { system.checkServerTrusted(chain, authType) }

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) = check(chain) {
        if (system is X509ExtendedTrustManager) system.checkServerTrusted(chain, authType, socket) else system.checkServerTrusted(chain, authType)
    }

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) = check(chain) {
        if (system is X509ExtendedTrustManager) system.checkServerTrusted(chain, authType, engine) else system.checkServerTrusted(chain, authType)
    }

    private fun check(chain: Array<out X509Certificate>?, systemCheck: () -> Unit) {
        val refusal = try { systemCheck(); null } catch (e: CertificateException) { e }
        val leaf = chain?.firstOrNull() ?: throw CertificateException("no server certificate", refusal)
        val nameMatches = OkHostnameVerifier.verify(host, leaf)
        if (refusal == null && nameMatches) return
        if (pinnedSha256 != null && ServerCertificate.fingerprint(leaf) == pinnedSha256) return
        throw CertificateRefusedException(ServerCertificate.describe(host, port, leaf, nameMatches, System.currentTimeMillis()), refusal)
    }

    // Client side only: never asked to judge a client.
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw CertificateException("not a server")
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) = throw CertificateException("not a server")
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) = throw CertificateException("not a server")

    override fun getAcceptedIssuers(): Array<X509Certificate> = system.acceptedIssuers
}

/**
 * OkHttp's verifier, or the pinned certificate on the pinned host. The port is not visible here, but the handshake
 * already ended for any other port of the host whose certificate has a wrong name ([OriginTrustManager]).
 */
private class PinnedHostnameVerifier(private val pin: Pin) : HostnameVerifier {
    override fun verify(hostname: String, session: SSLSession): Boolean {
        if (OkHostnameVerifier.verify(hostname, session)) return true
        if (hostname != pin.host) return false
        val leaf = try { session.peerCertificates.firstOrNull() } catch (e: SSLPeerUnverifiedException) { null }
        return leaf is X509Certificate && ServerCertificate.fingerprint(leaf) == pin.sha256
    }
}
