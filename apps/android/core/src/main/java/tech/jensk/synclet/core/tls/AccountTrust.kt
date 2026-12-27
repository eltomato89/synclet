package tech.jensk.synclet.core.tls

import java.io.IOException
import okhttp3.HttpUrl
import okhttp3.OkHttpClient

/**
 * The HTTP client of one account with the certificate the user accepted for its server. All connections of the account
 * use [client] as it is at that moment, so an accepted certificate applies at once everywhere. Remembers in [problem]
 * the certificate that was refused last; the next connection that gets through clears it.
 */
class AccountTrust(
    private val clients: ServerClients, private val origin: HttpUrl, pin: String?, problem: ServerCertificate? = null,
    private val onProblemChanged: (AccountTrust) -> Unit = {},
) {
    private inner class Connection(val pin: String?) {
        val client: OkHttpClient = clients.client(origin, pin).newBuilder().addInterceptor { chain ->
            val response = try {
                chain.proceed(chain.request())
            } catch (e: IOException) {
                e.refusedCertificate()?.takeIf { it.isOf(origin) }?.let { seen(this, it) }
                throw e
            }
            seen(this, null)
            response
        }.build()
    }

    @Volatile private var connection = Connection(pin)
    @Volatile var problem: ServerCertificate? = problem
        private set
    val pin: String? get() = connection.pin
    val client: OkHttpClient get() = connection.client

    @Synchronized fun replace(pin: String?) {
        connection = Connection(pin)
        problem = null
    }

    /** Late results of a client that was replaced meanwhile say nothing about the current one. */
    private fun seen(from: Connection, refused: ServerCertificate?) {
        synchronized(this) {
            if (from !== connection || problem == refused) return
            problem = refused
        }
        onProblemChanged(this)
    }
}
