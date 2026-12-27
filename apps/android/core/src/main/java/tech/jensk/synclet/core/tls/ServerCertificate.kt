package tech.jensk.synclet.core.tls

import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.Collections
import java.util.IdentityHashMap
import kotlinx.serialization.Serializable
import okhttp3.HttpUrl

@Serializable
enum class CertificateProblem { SELF_SIGNED, UNKNOWN_ISSUER, WRONG_NAME, EXPIRED, NOT_YET_VALID }

/** The leaf certificate a server showed and that was refused: what the user compares before accepting it. */
@Serializable
data class ServerCertificate(
    val host: String,
    val port: Int,
    /** SHA-256 of the DER encoding, lower-case hex. */
    val sha256: String,
    val validUntil: Long,
    val problems: List<CertificateProblem>,
) {
    fun isOf(origin: HttpUrl): Boolean = origin.isHttps && host == origin.host && port == origin.port

    companion object {
        fun fingerprint(certificate: X509Certificate): String =
            MessageDigest.getInstance("SHA-256").digest(certificate.encoded).joinToString("") { "%02x".format(it) }

        /** Written as `openssl x509 -fingerprint -sha256` prints it, in lines of eight bytes. */
        fun display(sha256: String): String =
            sha256.uppercase().chunked(2).chunked(8).joinToString("\n") { it.joinToString(":") }

        internal fun describe(host: String, port: Int, leaf: X509Certificate, nameMatches: Boolean, now: Long): ServerCertificate {
            val problems = buildList {
                if (isSelfSigned(leaf)) add(CertificateProblem.SELF_SIGNED)
                if (!nameMatches) add(CertificateProblem.WRONG_NAME)
                if (now > leaf.notAfter.time) add(CertificateProblem.EXPIRED)
                if (now < leaf.notBefore.time) add(CertificateProblem.NOT_YET_VALID)
            }
            return ServerCertificate(host, port, fingerprint(leaf), leaf.notAfter.time, problems.ifEmpty { listOf(CertificateProblem.UNKNOWN_ISSUER) })
        }

        private fun isSelfSigned(leaf: X509Certificate): Boolean = leaf.subjectX500Principal == leaf.issuerX500Principal && try {
            leaf.verify(leaf.publicKey)
            true
        } catch (e: GeneralSecurityException) {
            false
        }
    }
}

/** Ends the TLS handshake, so nothing of the request (no token, no path) was sent. */
class CertificateRefusedException(val certificate: ServerCertificate, cause: Throwable?) :
    CertificateException("certificate of ${certificate.host}:${certificate.port} refused: ${certificate.problems.joinToString()}", cause)

/** The certificate that made this connection fail. OkHttp may report another address of the host first, hence `suppressed`. */
fun Throwable.refusedCertificate(): ServerCertificate? {
    val seen = Collections.newSetFromMap(IdentityHashMap<Throwable, Boolean>())
    fun find(e: Throwable?): ServerCertificate? = when {
        e == null || !seen.add(e) -> null
        e is CertificateRefusedException -> e.certificate
        else -> find(e.cause) ?: e.suppressed.firstNotNullOfOrNull { find(it) }
    }
    return find(this)
}
