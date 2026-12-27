package tech.jensk.synclet.login

import tech.jensk.synclet.core.tls.refusedCertificate
import tech.jensk.synclet.core.tls.ServerCertificate
import org.junit.Assert.assertNull
import okhttp3.tls.HeldCertificate
import okhttp3.tls.HandshakeCertificates
import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import java.io.File
import javax.crypto.KeyGenerator
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.setMain
import kotlinx.coroutines.withTimeout
import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import tech.jensk.synclet.core.account.AccountRepository
import tech.jensk.synclet.core.account.AccountStore
import tech.jensk.synclet.core.account.SoftwareTokenCrypto
import tech.jensk.synclet.core.account.TokenVault
import tech.jensk.synclet.core.api.SyncJson
import tech.jensk.synclet.core.auth.BrowserLogin
import tech.jensk.synclet.core.auth.DeviceRegistrar
import tech.jensk.synclet.core.auth.LoginError
import tech.jensk.synclet.core.auth.ServerCheck
import tech.jensk.synclet.core.tls.ServerClients

@OptIn(ExperimentalCoroutinesApi::class)
class LoginViewModelTest {
    @get:Rule val tmp = TemporaryFolder()
    private val server = MockWebServer()
    private val scope = CoroutineScope(Dispatchers.IO + Job())
    private lateinit var accounts: AccountRepository
    private val pendingFile get() = File(tmp.root, "pending-login.json")

    @Before fun setUp() {
        Dispatchers.setMain(UnconfinedTestDispatcher())
        server.start()
        val vault = TokenVault(PreferenceDataStoreFactory.create(scope = scope, produceFile = { File(tmp.root, "t.preferences_pb") }),
            SoftwareTokenCrypto(KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()))
        accounts = AccountRepository(AccountStore(File(tmp.root, "accounts.json")), vault, ServerClients(OkHttpClient()),
            BrowserLogin(ServerClients(OkHttpClient())), DeviceRegistrar(ServerClients(OkHttpClient())), deviceName = "Pixel 9", installationId = null,
            appVersion = "0.1.5", scope = scope)
        runBlocking { accounts.load() }
    }

    @After fun tearDown() {
        scope.cancel()
        server.shutdown()
        Dispatchers.resetMain()
    }

    private fun viewModel(ready: suspend () -> Unit = {}) = LoginViewModel(ServerCheck(ServerClients(OkHttpClient())), BrowserLogin(ServerClients(OkHttpClient())),
        accounts, PendingLoginStore(pendingFile), allowHttp = true, ready = ready)

    private fun json(body: String, code: Int = 200) =
        server.enqueue(MockResponse().setResponseCode(code).setHeader("Content-Type", "application/json").setBody(body))

    private val accountJson = """{"userId":"u1","displayName":"Jens","organizationId":"srv:u1","slug":"jens","spaces":[{"id":"personal","kind":"personal","name":"Meine Dateien","rootId":"root","canWrite":true}],"cursor":"1"}"""
    private val deviceJson = """{"id":"d1","name":"Pixel 9","platform":"android","appVersion":"0.1.5","createdAt":"2026-10-16T08:00:00.000Z"}"""

    @Test fun prepareChecksTheServerAndStoresThePendingLogin() = runBlocking {
        json("{}")
        json("""{"statusCode":401,"message":"x","code":"unauthorized"}""", 401)
        val url = viewModel().prepare("http://${server.hostName}:${server.port}", null)
        assertNotNull(url)
        assertEquals("/app-login", url!!.encodedPath)
        val stored = SyncJson.decodeFromString(PendingLogin.serializer(), pendingFile.readText())
        assertEquals(stored.state, url.queryParameter("state"))
        assertEquals(43, stored.verifier.length)
    }

    /** Review focus: the Custom Tab was open, the process died, the redirect starts a fresh process. */
    @Test fun completeAfterProcessDeathFinishesTheLogin() = runBlocking {
        val verifier = "v".repeat(43)
        PendingLoginStore(pendingFile).save(PendingLogin(server.url("/").toString(), verifier, "st1", null, System.currentTimeMillis()))
        json("""{"accessToken":"jwt","refreshToken":"syr_x","user":{"id":"u1","username":"jens","displayName":"Jens","role":"admin"}}""")
        json("""{"device":$deviceJson,"token":"syd_new","account":$accountJson}""", 201)
        json(accountJson)
        server.enqueue(MockResponse().setResponseCode(204))

        val vm = viewModel()                                 // new instance = new process
        vm.complete("synclet://oauth?code=c1&state=st1")
        val state = withTimeout(5_000) { vm.state.first { it.done != null || it.error != null } }
        assertEquals("srv:u1", state.done?.key)

        val token = server.takeRequest()
        assertEquals("POST /api/auth/app/token", "${token.method} ${token.path}")
        assertTrue(token.body.readUtf8().contains("\"codeVerifier\":\"$verifier\""))
        server.takeRequest().let { assertEquals("POST /api/sync/v1/devices", "${it.method} ${it.path}") }
        server.takeRequest().let { assertEquals("GET /api/sync/v1/account", "${it.method} ${it.path}") }
        server.takeRequest().let { assertEquals("POST /api/auth/logout", "${it.method} ${it.path}") }
        assertTrue(!pendingFile.exists())
    }

    @Test fun aForgedRedirectIsRejectedAndTheGenuineOneStillSucceeds() = runBlocking {
        PendingLoginStore(pendingFile).save(PendingLogin(server.url("/").toString(), "v".repeat(43), "st1", null, System.currentTimeMillis()))
        val vm = viewModel()
        vm.complete("synclet://oauth?code=c1&state=evil")
        val state = withTimeout(5_000) { vm.state.first { it.error != null } }
        assertTrue(state.error is LoginError.StateMismatch)
        assertEquals(0, server.requestCount)
        assertTrue(pendingFile.exists())                     // any app can send the intent: it must not cancel the login
        json("""{"accessToken":"jwt","refreshToken":"syr_x","user":{"id":"u1","username":"jens","displayName":"Jens","role":"admin"}}""")
        json("""{"device":$deviceJson,"token":"syd_new","account":$accountJson}""", 201)
        json(accountJson)
        server.enqueue(MockResponse().setResponseCode(204))
        vm.complete("synclet://oauth?code=c1&state=st1")
        assertEquals("srv:u1", withTimeout(5_000) { vm.state.first { it.done != null } }.done?.key)
        assertTrue(!pendingFile.exists())
    }

    @Test fun withoutPendingLoginTheRedirectIsExpired() = runBlocking {
        val vm = viewModel()
        vm.complete("synclet://oauth?code=c1&state=st1")
        val state = withTimeout(5_000) { vm.state.first { it.error != null } }
        assertTrue(state.error is LoginError.Expired)
        assertEquals(0, server.requestCount)
    }

    @Test fun staleRedirectIsExpired() = runBlocking {
        val createdAt = System.currentTimeMillis() - PendingLoginStore.TTL_MS - 1
        PendingLoginStore(pendingFile).save(PendingLogin(server.url("/").toString(), "v".repeat(43), "st1", null, createdAt))
        val vm = viewModel()
        vm.complete("synclet://oauth?code=c1&state=st1")
        val state = withTimeout(5_000) { vm.state.first { it.error != null } }
        assertTrue(state.error is LoginError.Expired)
        assertEquals(0, server.requestCount)
    }

    @Test fun failedStartupStopsBeforeTheCodeIsExchanged() = runBlocking {
        PendingLoginStore(pendingFile).save(PendingLogin(server.url("/").toString(), "v".repeat(43), "st1", null, System.currentTimeMillis()))
        val vm = viewModel(ready = { throw java.io.IOException("accounts.json unreadable") })
        vm.complete("synclet://oauth?code=c1&state=st1")
        val state = withTimeout(5_000) { vm.state.first { it.error != null } }
        assertTrue(state.error is java.io.IOException)
        assertEquals(0, server.requestCount)                 // no login session was opened on the server
    }

    @Test fun onlyTheInternalComponentMayPrefillTheScreen() {
        assertTrue(LoginActivity.takesExtras(LoginActivity::class.java.name))
        for (other in listOf("tech.jensk.synclet.login.LoginRedirect", "", null)) assertTrue(!LoginActivity.takesExtras(other))
    }

    private fun tls(certificate: HeldCertificate) = MockWebServer().apply {
        useHttps(HandshakeCertificates.Builder().heldCertificate(certificate).build().sslSocketFactory(), false)
        start()
    }
    private fun selfSigned() = HeldCertificate.Builder().commonName("localhost").addSubjectAlternativeName("localhost").build()

    @Test fun aSelfSignedServerIsAcceptedOnceAndItsCertificateStaysWithTheSignIn() = runBlocking {
        val certificate = selfSigned()
        val sha256 = ServerCertificate.fingerprint(certificate.certificate)
        val tls = tls(certificate)
        try {
            val vm = viewModel()
            assertNull(vm.prepare("localhost:${tls.port}", null))
            val question = vm.state.value.question!!
            assertEquals(sha256, question.certificate.sha256)
            assertNull(question.previous)
            assertEquals(0, tls.requestCount)
            assertTrue(!pendingFile.exists())
            vm.declineCertificate()
            assertEquals(LoginViewModel.State(), vm.state.value)

            tls.enqueue(MockResponse().setBody("{}")); tls.enqueue(MockResponse().setResponseCode(404))
            assertEquals("https", vm.acceptCertificate(question)!!.scheme)
            val pending = SyncJson.decodeFromString(PendingLogin.serializer(), pendingFile.readText())
            assertEquals(sha256, pending.certificate)
            repeat(2) { assertNull(tls.takeRequest().getHeader("Authorization")) }

            tls.enqueue(MockResponse().setBody("""{"accessToken":"jwt","refreshToken":"syr_x","user":{"id":"u1","username":"jens","displayName":"Jens","role":"admin"}}"""))
            tls.enqueue(MockResponse().setResponseCode(201).setBody("""{"device":$deviceJson,"token":"syd_new","account":$accountJson}"""))
            tls.enqueue(MockResponse().setBody(accountJson)); tls.enqueue(MockResponse().setResponseCode(204))
            val completing = viewModel()
            completing.complete("synclet://oauth?code=c1&state=${pending.state}")
            // Until done, not just until the account is stored: the login session is ended after that.
            val state = withTimeout(5_000) { completing.state.first { it.done != null || it.error != null } }
            assertEquals(sha256, state.done?.pinnedCertificate)
            assertEquals(sha256, accounts.accounts.value.single().pinnedCertificate)
            assertEquals(listOf("/api/auth/app/token", "/api/sync/v1/devices", "/api/sync/v1/account", "/api/auth/logout"),
                List(4) { tls.takeRequest().path })

            // Signing in again to this account does not ask again; to another account of the server it does.
            tls.enqueue(MockResponse().setBody("{}")); tls.enqueue(MockResponse().setResponseCode(404))
            assertNotNull(vm.prepare("localhost:${tls.port}", "jens"))
            assertNull(vm.prepare("localhost:${tls.port}", "other"))
            assertNotNull(vm.state.value.question)
        } finally {
            tls.shutdown()
        }
    }

    private fun MockWebServer.answerSignIn() {
        enqueue(MockResponse().setBody("""{"accessToken":"jwt","refreshToken":"syr_x","user":{"id":"u1","username":"jens","displayName":"Jens","role":"admin"}}"""))
        enqueue(MockResponse().setResponseCode(201).setBody("""{"device":$deviceJson,"token":"syd_new","account":$accountJson}"""))
        enqueue(MockResponse().setBody(accountJson)); enqueue(MockResponse().setResponseCode(204))
    }

    /** "Sign in again" with a new address, also into a new process; without it the same answer is refused. */
    @Test fun onlySigningInAgainMovesAnAccountToAnotherAddress() = runBlocking {
        server.answerSignIn()
        PendingLoginStore(pendingFile).save(PendingLogin(server.url("/").toString(), "v".repeat(43), "st0", null, System.currentTimeMillis()))
        val first = viewModel().apply { complete("synclet://oauth?code=c0&state=st0") }
        val added = withTimeout(5_000) { first.state.first { it.done != null || it.error != null } }
        assertTrue(!added.moved)

        val certificate = selfSigned()
        val tls = tls(certificate)
        try {
            suspend fun signIn(accountKey: String?): LoginViewModel.State {
                val vm = viewModel()
                assertNull(vm.prepare("localhost:${tls.port}", "jens", accountKey))
                tls.enqueue(MockResponse().setBody("{}")); tls.enqueue(MockResponse().setResponseCode(404))
                val state = vm.acceptCertificate(vm.state.value.question!!)!!.queryParameter("state")
                tls.answerSignIn()
                val fresh = viewModel().apply { complete("synclet://oauth?code=c1&state=$state") }
                return withTimeout(5_000) { fresh.state.first { it.done != null || it.error != null } }
            }
            val moved = signIn("srv:u1")
            assertTrue(moved.moved)
            assertEquals("https://localhost:${tls.port}", accounts.accounts.value.single().serverUrl)

            PendingLoginStore(pendingFile).save(PendingLogin(server.url("/").toString(), "v".repeat(43), "st2", null, System.currentTimeMillis()))
            server.answerSignIn()
            val refused = viewModel().apply { complete("synclet://oauth?code=c2&state=st2") }
            assertTrue(withTimeout(5_000) { refused.state.first { it.done != null || it.error != null } }.error is LoginError.AccountAtOtherAddress)
            assertEquals("https://localhost:${tls.port}", accounts.accounts.value.single().serverUrl)
        } finally {
            tls.shutdown()
        }
    }

    @Test fun aCertificateThatChangesDuringTheSignInStopsBeforeTheCodeIsSent() = runBlocking {
        val tls = tls(selfSigned())
        try {
            PendingLoginStore(pendingFile).save(PendingLogin("https://localhost:${tls.port}/", "v".repeat(43), "st1", null,
                System.currentTimeMillis(), certificate = ServerCertificate.fingerprint(selfSigned().certificate)))
            val vm = viewModel()
            vm.complete("synclet://oauth?code=c1&state=st1")
            val state = withTimeout(5_000) { vm.state.first { it.error != null } }
            assertNotNull(state.error!!.refusedCertificate())
            assertEquals(0, tls.requestCount)
        } finally {
            tls.shutdown()
        }
    }
}
