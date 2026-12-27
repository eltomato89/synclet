package tech.jensk.synclet.core.account

import android.util.Log
import java.io.IOException
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import tech.jensk.synclet.core.api.AppTokens
import tech.jensk.synclet.core.api.FixedTokenSource
import tech.jensk.synclet.core.api.SyncAccount
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.api.isAuthFailure
import tech.jensk.synclet.core.auth.BrowserLogin
import tech.jensk.synclet.core.auth.DeviceRegistrar
import tech.jensk.synclet.core.auth.LoginError
import tech.jensk.synclet.core.auth.ServerUrl
import tech.jensk.synclet.core.tls.AccountTrust
import tech.jensk.synclet.core.tls.ServerCertificate
import tech.jensk.synclet.core.tls.ServerClients

/** The signed-in accounts: stored metadata (AccountStore), device tokens (TokenVault) and one live session each. */
class AccountRepository(
    private val store: AccountStore,
    private val vault: TokenVault,
    private val clients: ServerClients,
    private val browserLogin: BrowserLogin,
    private val registrar: DeviceRegistrar,
    private val deviceName: String,
    private val installationId: String?,
    private val appVersion: String,
    private val scope: CoroutineScope,
    private val clock: () -> Long = System::currentTimeMillis,
    private val onAccountsChanged: () -> Unit = {},
    private val onSignedIn: suspend (String) -> Unit = {},
    private val onSignedOut: suspend (String) -> Unit = {},
    /** The server could not be told about a sign-out: call [revokePending] once there is a network. */
    private val onRevokePending: () -> Unit = {},
    /** The account's server showed a certificate that is not accepted ([Account.certificateProblem]): tell the user. */
    private val onCertificateRefused: (String, ServerCertificate) -> Unit = { _, _ -> },
    /** The account can connect again; `accepted`: because the user accepted the certificate or signed in again. */
    private val onCertificateResolved: suspend (key: String, accepted: Boolean) -> Unit = { _, _ -> },
) {
    private val sessions = ConcurrentHashMap<String, AccountSession>()
    private val signInMutex = Mutex()
    val accounts: StateFlow<List<Account>> = store.accounts

    /** Reads accounts and tokens; an account without a readable token (e.g. the Keystore key is gone) needs a new sign-in. */
    suspend fun load() {
        store.load()
        for (account in store.accounts.value) {
            val token = vault.load(account.key)
            sessions[account.key] = newSession(account.key, account.origin, token, account.pinnedCertificate, account.certificateProblem)
            if (token == null && !account.needsSignIn) store.update(account.key) { it.copy(needsSignIn = true) }
        }
    }

    fun session(key: String): AccountSession? = sessions[key]

    /**
     * Browser login finished: register this device, store its token, end the login session (SYNC_API §2.1 step 5).
     * Once the device is registered the rest runs to completion even if the caller is cancelled (screen left):
     * the new device token is not lost, and the login session is always ended.
     * [pin]: the certificate the user accepted for [origin] during this sign-in; it is stored with the account.
     * [signInAgain]: key of the account the user chose to sign in to again. Only that one may move to another address:
     * the key comes from the server, so any server could name an account of another one.
     */
    suspend fun completeBrowserLogin(origin: HttpUrl, tokens: AppTokens, pin: String? = null, signInAgain: String? = null): Account {
        try {
            // Before the registration, which ends this installation's earlier device on the same server.
            store.accounts.value.firstOrNull { it.userId == tokens.user.id && it.isElsewhere(origin, signInAgain) }
                ?.let { throw LoginError.AccountAtOtherAddress(ServerUrl.display(origin), it.title) }
            val registration = registrar.register(origin, tokens.accessToken, deviceName, installationId, appVersion, pin)
            return withContext(NonCancellable) {
                val account = try {
                    SyncApi(origin, clients.client(origin, pin), FixedTokenSource(registration.token)).account()
                } catch (e: CancellationException) { throw e } catch (e: Exception) { registration.account }
                try {
                    activate(origin, registration.token, account, pin, signInAgain)
                } catch (e: LoginError.AccountAtOtherAddress) {
                    withTimeoutOrNull(5_000) { revoked(PendingRevoke(origin.toString(), registration.token, clock(), pin)) }
                    throw e
                }
            }
        } finally {
            withContext(NonCancellable) { browserLogin.endSession(origin, tokens.refreshToken, pin) }
        }
    }

    /** Debug sign-in and instrumented tests: an already registered device token. */
    suspend fun addWithDeviceToken(origin: HttpUrl, deviceToken: String): Account {
        val account = SyncApi(origin, clients.client(origin, null), FixedTokenSource(deviceToken)).account()
        return activate(origin, deviceToken, account, pin = null, signInAgain = account.organizationId)
    }

    suspend fun refreshAccount(key: String): Account? {
        val session = sessions[key] ?: return null
        val remote = session.api.account()
        return store.update(key) {
            it.copy(displayName = remote.displayName, email = remote.email, spaces = remote.spaces,
                quotaBytes = remote.quotaBytes, usedBytes = remote.usedBytes)
        }
    }

    /**
     * The user compared [certificate] and accepts it for this account's server. Ignored when it is not (any more) the
     * one the account reports: only what was shown can be accepted.
     */
    suspend fun acceptCertificate(key: String, certificate: ServerCertificate) {
        signInMutex.withLock {
            val session = sessions[key] ?: return
            if (!certificate.isOf(session.api.origin) || store.get(key)?.certificateProblem != certificate) return
            // Stored first: when that fails nothing has changed.
            store.update(key) { it.copy(pinnedCertificate = certificate.sha256, certificateProblem = null) }
            session.trust?.replace(certificate.sha256)
        }
        onAccountsChanged()
        onCertificateResolved(key, true)
    }

    /**
     * Signs out at once, also offline; the device is revoked on the server after that or later ([revokePending]). Here
     * everything is done before the server is asked, so a sign-in meanwhile finds a clean state and is not undone.
     */
    suspend fun signOut(key: String) {
        var revoke: PendingRevoke? = null
        var id: String? = null
        try {
            signInMutex.withLock {
                val session = sessions[key]
                revoke = session?.tokens?.token()?.let { PendingRevoke(session.api.origin.toString(), it, clock(), session.trust?.pin) }
                // Recorded first: the token must not get lost with the process while the server still accepts it.
                id = revoke?.let {
                    try { vault.addPendingRevoke(it) } catch (e: CancellationException) { throw e } catch (e: Exception) { null }
                }
                // When one of these fails the account stays listed and the sign-out can be repeated.
                vault.delete(key)
                store.remove(key)
                sessions.remove(key)?.tokens?.clear()
            }
            try { onSignedOut(key) } finally { onAccountsChanged() }
        } finally {
            revoke?.let { r ->
                if (withTimeoutOrNull(5_000) { revoked(r) } == true) id?.let { vault.dropPendingRevoke(it) }
                else if (id != null) onRevokePending()
            }
        }
    }

    suspend fun hasPendingRevokes(): Boolean = vault.pendingRevokes().isNotEmpty()

    /** Revokes the devices of accounts signed out offline; false while some are left. Gives up on a server after 30 days. */
    suspend fun revokePending(): Boolean {
        var left = false
        for (revoke in vault.pendingRevokes()) {
            if (revoked(revoke) || clock() - revoke.since > REVOKE_RETENTION_MS) vault.dropPendingRevoke(revoke.id) else left = true
        }
        return !left
    }

    /** True when the server does not accept the token (any more). */
    private suspend fun revoked(revoke: PendingRevoke): Boolean = try {
        val origin = revoke.origin.toHttpUrl()
        SyncApi(origin, clients.client(origin, revoke.certificate), FixedTokenSource(revoke.token)).revokeCurrentDevice()
        true
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        e.isAuthFailure
    }

    private fun Account.isElsewhere(origin: HttpUrl, signInAgain: String?) = key != signInAgain && !SyncApi.sameOrigin(this.origin, origin)

    private suspend fun activate(origin: HttpUrl, token: String, remote: SyncAccount, pin: String?, signInAgain: String?): Account {
        val key = remote.organizationId
        var hadProblem = false
        val account = signInMutex.withLock {
            store.get(key)?.takeIf { it.isElsewhere(origin, signInAgain) }
                ?.let { throw LoginError.AccountAtOtherAddress(ServerUrl.display(origin), it.title) }
            vault.save(key, token)
            // Session first: whoever sees the account in the store must find its session.
            val existing = sessions[key]
            if (existing != null && SyncApi.sameOrigin(existing.api.origin, origin)) {
                existing.trust?.replace(pin)
                existing.tokens.replace(token)
            } else sessions[key] = newSession(key, origin, token, pin, null)
            val previous = store.get(key)
            hadProblem = previous?.certificateProblem != null
            val account = Account.from(origin, remote, clock())
                .copy(needsSignIn = false, addedAt = previous?.addedAt ?: clock(), pinnedCertificate = pin)
            store.upsert(account)
            account
        }
        onSignedIn(key)
        onAccountsChanged()
        if (hadProblem) onCertificateResolved(key, true)
        return account
    }

    /**
     * The 401 callback and a re-login both write `needsSignIn` under [signInMutex]; the callback re-checks the
     * token state inside the lock, so a late callback can never flag an account that was signed in again meanwhile.
     */
    private fun newSession(key: String, origin: HttpUrl, token: String?, pin: String?, problem: ServerCertificate?): AccountSession {
        lateinit var tokens: AccountTokens
        tokens = AccountTokens(key, token) { accountKey, _ ->
            scope.launch {
                try {
                    signInMutex.withLock {
                        // Not for a session that was replaced: the account has moved to another address meanwhile.
                        if (tokens.signInRequired && sessions[accountKey]?.tokens === tokens) store.update(accountKey) { it.copy(needsSignIn = true) }
                    }
                } catch (e: IOException) {
                    // Not stored (disk full): the token stays unusable, the next start finds out again.
                    Log.w("SyncletAccounts", "could not store that an account needs a sign-in")
                }
                onAccountsChanged()
            }
        }
        val trust = AccountTrust(clients, origin, pin, problem) { certificateProblemChanged(key, it) }
        return AccountSession(key, SyncApi(origin, tokens) { trust.client }, tokens, trust, store::get)
    }

    /** Stores what [trust] knows by then, so the last of several quick changes wins. */
    private fun certificateProblemChanged(key: String, trust: AccountTrust) {
        scope.launch {
            var problem: ServerCertificate? = null
            try {
                signInMutex.withLock {
                    if (sessions[key]?.trust !== trust) return@launch
                    problem = trust.problem
                    val account = store.get(key)
                    if (account == null || account.certificateProblem == problem) return@launch
                    store.update(key) { it.copy(certificateProblem = problem) }
                }
            } catch (e: IOException) {
                Log.w("SyncletAccounts", "could not store that a certificate was refused or is fine again")
                return@launch
            }
            onAccountsChanged()
            problem?.let { onCertificateRefused(key, it) } ?: onCertificateResolved(key, false)
        }
    }

    private companion object { const val REVOKE_RETENTION_MS = 30 * 24 * 3_600_000L }
}
