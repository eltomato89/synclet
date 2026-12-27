package tech.jensk.synclet.core.auth

import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonObject
import okhttp3.HttpUrl
import okhttp3.OkHttpClient
import okhttp3.Request
import tech.jensk.synclet.core.api.ErrorBody
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.api.SyncJson
import tech.jensk.synclet.core.api.await
import tech.jensk.synclet.core.tls.ServerClients
import tech.jensk.synclet.core.tls.refusedCertificate

/**
 * "Is there a Synclet server at this origin?" – same rules as the iOS app (LoginModel.checkServer). Sends no
 * credentials, so it is also where the user is asked about an untrusted certificate ([LoginError.UntrustedCertificate]).
 */
class ServerCheck(private val clients: ServerClients) {
    /** [pin]: SHA-256 of the certificate the user accepted for [origin]. */
    suspend fun check(origin: HttpUrl, pin: String? = null): HttpUrl = withContext(Dispatchers.IO) {
        val client = clients.client(origin, pin)
        val host = ServerUrl.display(origin)
        val (healthStatus, healthBody) = get(client, origin.newBuilder().encodedPath("/api/health").build(), origin, host)
        if (healthStatus != 200 || !isJsonObject(healthBody)) throw LoginError.NotSynclet(host)
        val (capStatus, capBody) = get(client, origin.newBuilder().encodedPath("/api/sync/v1/capabilities").build(), origin, host)
        when (capStatus) {
            200 -> if (!isJsonObject(capBody)) throw LoginError.NotSynclet(host)
            404 -> Unit                     // older Synclet without the route
            401, 403 -> {                   // needs a device token: a Sync API error body proves it is Synclet
                val code = runCatching { SyncJson.decodeFromString(ErrorBody.serializer(), capBody).code }.getOrNull()
                if (code == null) throw LoginError.NotSynclet(host)
            }
            else -> throw LoginError.NotSynclet(host)
        }
        origin
    }

    private suspend fun get(client: OkHttpClient, url: HttpUrl, origin: HttpUrl, host: String): Pair<Int, String> {
        val request = Request.Builder().url(url).header("Accept", "application/json").build()
        val response = try {
            client.newCall(request).await()
        } catch (e: CancellationException) {
            throw e
        } catch (e: IOException) {
            val refused = e.refusedCertificate() ?: throw LoginError.Unreachable(host)
            // Of another server the request was redirected to: nothing to accept for this address.
            throw if (refused.isOf(origin)) LoginError.UntrustedCertificate(refused) else LoginError.NotSynclet(host)
        }
        response.use {
            // A redirect to another origin is not a Synclet server *at this address*.
            if (!SyncApi.sameOrigin(it.request.url, origin)) throw LoginError.NotSynclet(host)
            return it.code to (try { it.body.string() } catch (e: IOException) { throw LoginError.Unreachable(host) })
        }
    }

    private fun isJsonObject(text: String): Boolean =
        runCatching { SyncJson.parseToJsonElement(text) is JsonObject }.getOrDefault(false)
}
