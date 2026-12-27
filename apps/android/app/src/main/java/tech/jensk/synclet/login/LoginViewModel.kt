package tech.jensk.synclet.login

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import tech.jensk.synclet.core.account.Account
import tech.jensk.synclet.core.account.AccountRepository
import tech.jensk.synclet.core.api.SyncApi
import tech.jensk.synclet.core.auth.BrowserLogin
import tech.jensk.synclet.core.auth.LoginError
import tech.jensk.synclet.core.auth.Pkce
import tech.jensk.synclet.core.auth.ServerCheck
import tech.jensk.synclet.core.auth.ServerUrl
import tech.jensk.synclet.core.tls.ServerCertificate

class LoginViewModel(
    private val check: ServerCheck,
    private val login: BrowserLogin,
    private val accounts: AccountRepository,
    private val pending: PendingLoginStore,
    private val allowHttp: Boolean,
    private val clock: () -> Long = System::currentTimeMillis,
    /** Accounts loaded (AppGraph.awaitReady) – a redirect may arrive in a process that is still starting. */
    private val ready: suspend () -> Unit = {},
    /** Where the completion runs; the app scope in production, so leaving the screen cannot cut it short. */
    private val workScope: CoroutineScope? = null,
) : ViewModel() {
    /** The server's certificate needs the user's decision; [previous]: SHA-256 of the one accepted before. */
    data class CertificateQuestion(val input: String, val loginHint: String?, val certificate: ServerCertificate, val previous: String?,
        val accountKey: String? = null)
    data class State(
        val busy: Boolean = false, val error: Throwable? = null, val done: Account? = null, val question: CertificateQuestion? = null,
        /** With [done]: the account has another address now, so whatever still uses the old one has to go. */
        val moved: Boolean = false,
    )
    private val mutableState = MutableStateFlow(State())
    val state: StateFlow<State> = mutableState.asStateFlow()

    /**
     * Checks the server and returns the authorize URL to open in a Custom Tab (null + error on failure, null + question
     * when the user has to decide about the server's certificate). [accountKey]: the account to sign in to again; the
     * address may be a new one.
     */
    suspend fun prepare(input: String, loginHint: String?, accountKey: String? = null): HttpUrl? =
        prepare(input, loginHint, accountKey, null)

    /** The user compared the fingerprint: only exactly this certificate passes from here on. */
    suspend fun acceptCertificate(question: CertificateQuestion): HttpUrl? =
        prepare(question.input, question.loginHint, question.accountKey, question.certificate.sha256)

    fun declineCertificate() { mutableState.value = State() }

    private suspend fun prepare(input: String, loginHint: String?, accountKey: String?, accepted: String?): HttpUrl? {
        mutableState.value = State(busy = true)
        var pin = accepted
        return try {
            val origin = ServerUrl.normalize(input, allowHttp)
            if (pin == null) pin = acceptedBefore(origin, loginHint)
            check.check(origin, pin)
            val pkce = Pkce.create()
            withContext(Dispatchers.IO) { pending.save(PendingLogin(origin.toString(), pkce.verifier, pkce.state, loginHint, clock(), pin, accountKey)) }
            mutableState.value = State()
            login.authorizeUrl(origin, pkce.challenge, pkce.state, loginHint)
        } catch (e: CancellationException) {
            throw e
        } catch (e: LoginError.UntrustedCertificate) {
            mutableState.value = State(question = CertificateQuestion(input, loginHint, e.certificate, previous = pin, accountKey))
            null
        } catch (e: Exception) {
            mutableState.value = State(error = e)
            null
        }
    }

    /** Signing in again to an account whose certificate was accepted already: not asked again while it stays the same. */
    private fun acceptedBefore(origin: HttpUrl, loginHint: String?): String? = accounts.accounts.value
        .firstOrNull { it.username == loginHint && SyncApi.sameOrigin(it.origin, origin) }?.pinnedCertificate

    /**
     * The browser came back with synclet://oauth?…. Any app can send such an intent, so one with a wrong
     * state leaves the pending login alone; the matching one consumes it, whatever happens next.
     */
    fun complete(redirect: String) {
        (workScope ?: viewModelScope).launch {
            mutableState.value = State(busy = true)
            try {
                val p = withContext(Dispatchers.IO) { pending.peek() } ?: throw LoginError.Expired
                val code = try {
                    BrowserLogin.codeFromRedirect(redirect, p.state)
                } catch (e: LoginError.Denied) {             // thrown after the state matched
                    withContext(Dispatchers.IO) { pending.consume(p.state) }
                    throw e
                }
                withContext(Dispatchers.IO) { pending.consume(p.state) } ?: throw LoginError.Expired
                val origin = p.origin.toHttpUrl()
                // Before the one-time code is spent: if the app cannot start, nothing is left half signed in.
                ready()
                val tokens = login.exchangeCode(origin, code, p.verifier, p.certificate)
                val before = accounts.accounts.value
                val account = accounts.completeBrowserLogin(origin, tokens, p.certificate, p.accountKey)
                mutableState.value = State(done = account, moved = before.any { it.key == account.key && it.serverUrl != account.serverUrl })
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                mutableState.value = State(error = e)
            }
        }
    }

    fun reportNoBrowser() { mutableState.value = State(error = NoBrowserException()) }
    class NoBrowserException : Exception("no browser")
}
