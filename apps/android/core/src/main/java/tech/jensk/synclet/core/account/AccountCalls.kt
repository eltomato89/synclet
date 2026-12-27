package tech.jensk.synclet.core.account

import okhttp3.Call
import okhttp3.Request
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.tls.ServerClients

/**
 * For the thumbnails, which all accounts load through one image loader: the request's own token tells the account, and
 * only the certificate accepted for that account counts. Without a match (signed out meanwhile) the system decides alone.
 */
class AccountCalls(private val clients: ServerClients, private val sessions: () -> List<AccountSession>) : Call.Factory {
    override fun newCall(request: Request): Call {
        val bearer = request.header("Authorization")
        val session = sessions().firstOrNull { s ->
            SyncApi.sameOrigin(s.api.origin, request.url) && s.api.currentToken()?.let { "Bearer $it" == bearer } == true
        }
        return (session?.api?.client ?: clients.client(request.url, null)).newCall(request)
    }
}
