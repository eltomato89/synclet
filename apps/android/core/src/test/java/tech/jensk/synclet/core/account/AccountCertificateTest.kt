package tech.jensk.synclet.core.account

import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import java.io.File
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.TimeUnit
import javax.crypto.KeyGenerator
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HeldCertificate
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import tech.jensk.synclet.core.api.AppTokens
import tech.jensk.synclet.core.api.PublicUser
import tech.jensk.synclet.core.auth.BrowserLogin
import tech.jensk.synclet.core.auth.DeviceRegistrar
import tech.jensk.synclet.core.testing.ReplaceableCertificate
import tech.jensk.synclet.core.testing.TestCertificates
import tech.jensk.synclet.core.testing.itemJson
import tech.jensk.synclet.core.testing.json
import tech.jensk.synclet.core.testing.origin
import tech.jensk.synclet.core.testing.sha256
import tech.jensk.synclet.core.testing.testClients
import tech.jensk.synclet.core.tls.refusedCertificate

/** An account whose server uses a certificate the user had to accept. */
class AccountCertificateTest {
    @get:Rule val tmp = TemporaryFolder()
    private val scope = CoroutineScope(Dispatchers.IO + Job())
    private val events = CopyOnWriteArrayList<String>()
    private val certificate = TestCertificates.selfSigned()
    private val http = OkHttpClient.Builder().connectTimeout(5, TimeUnit.SECONDS).build()
    private val clients = testClients(http)
    private val shown = ReplaceableCertificate(certificate)
    private val server = MockWebServer()
    private var requestsBefore = 0
    private val requestsSince get() = server.requestCount - requestsBefore
    private lateinit var store: AccountStore
    private lateinit var vault: TokenVault
    private lateinit var repo: AccountRepository
    private val key = "srv:u1"

    @Before fun setUp() {
        server.useHttps(shown, false)
        server.start()
        store = AccountStore(File(tmp.root, "accounts.json"))
        vault = TokenVault(PreferenceDataStoreFactory.create(scope = scope, produceFile = { File(tmp.root, "t.preferences_pb") }),
            SoftwareTokenCrypto(KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()))
        repo = repo()
    }
    @After fun tearDown() { scope.cancel(); server.shutdown() }

    private fun repo() = AccountRepository(store, vault, clients, BrowserLogin(clients), DeviceRegistrar(clients),
        deviceName = "Pixel 9", installationId = "inst", appVersion = "0.1.5", scope = scope,
        onCertificateRefused = { k, c -> events += "refused $k ${c.sha256}" },
        onCertificateResolved = { k, accepted -> events += "resolved $k $accepted" })

    private val accountJson = """{"userId":"u1","displayName":"Jens","organizationId":"srv:u1","slug":"jens","spaces":[{"id":"personal","kind":"personal","name":"Meine Dateien","rootId":"root","canWrite":true}],"cursor":"1"}"""
    private val deviceJson = """{"id":"d1","name":"Pixel 9","platform":"android","appVersion":"0.1.5","createdAt":"2026-10-16T08:00:00.000Z"}"""

    private suspend fun signIn(pin: String? = certificate.sha256, token: String = "syd_a") {
        server.json("""{"device":$deviceJson,"token":"$token","account":$accountJson}""", 201)
        server.json(accountJson)
        server.enqueue(MockResponse().setResponseCode(204))
        repo.completeBrowserLogin(server.origin(), AppTokens("jwt", "syr_x", PublicUser("u1", "jens", "Jens", null, "admin")), pin)
        repeat(3) { server.takeRequest() }
    }

    /** The same address with another certificate. The old connections end, as when a server restarts. */
    private fun replaceCertificate(with: HeldCertificate) {
        shown.replace(with)
        http.connectionPool.evictAll()
        assertEquals(0, http.connectionPool.connectionCount())
        requestsBefore = server.requestCount
    }

    private suspend fun account(condition: (Account) -> Boolean) = withTimeout(5_000) { store.accounts.first { condition(it.single()) }.single() }

    @Test fun signInStoresTheAcceptedCertificateWithTheAccount() = runBlocking {
        repo.load(); signIn()
        assertEquals(certificate.sha256, store.get(key)!!.pinnedCertificate)
        store = AccountStore(File(tmp.root, "accounts.json"))
        repo = repo(); repo.load()                                     // next start
        server.json(itemJson("root", "x"))
        repo.session(key)!!.api.item("root")
        assertEquals("Bearer syd_a", server.takeRequest().getHeader("Authorization"))
    }

    @Test fun signInWithoutAcceptanceSendsNothing() = runBlocking {
        repo.load()
        val e = runCatching {
            repo.completeBrowserLogin(server.origin(), AppTokens("jwt", "syr_x", PublicUser("u1", "jens", "Jens", null, "admin")))
        }.exceptionOrNull()!!
        assertEquals(certificate.sha256, e.refusedCertificate()!!.sha256)
        assertEquals(0, server.requestCount)
        assertTrue(store.accounts.value.isEmpty())
    }

    @Test fun aChangedCertificatePausesTheAccountUntilItIsAccepted() = runBlocking<Unit> {
        repo.load(); signIn()
        val changed = TestCertificates.selfSigned()
        replaceCertificate(changed)
        val api = repo.session(key)!!.api
        repeat(2) { assertEquals(changed.sha256, runCatching { api.item("root") }.exceptionOrNull()!!.refusedCertificate()!!.sha256) }
        assertEquals("no request, no token", 0, requestsSince)
        val paused = account { it.certificateProblem != null }
        assertEquals(changed.sha256, paused.certificateProblem!!.sha256)
        assertEquals(certificate.sha256, paused.pinnedCertificate)
        assertFalse(paused.needsSignIn)
        assertEquals("syd_a", vault.load(key))
        withTimeout(5_000) { while (events.isEmpty()) delay(10) }
        assertEquals(listOf("refused $key ${changed.sha256}"), events)       // told once

        // Only what was shown can be accepted.
        repo.acceptCertificate(key, paused.certificateProblem!!.copy(sha256 = TestCertificates.selfSigned().sha256))
        repo.acceptCertificate(key, paused.certificateProblem!!.copy(port = 1))
        assertEquals(certificate.sha256, store.get(key)!!.pinnedCertificate)

        repo.acceptCertificate(key, paused.certificateProblem!!)
        assertEquals(changed.sha256, store.get(key)!!.pinnedCertificate)
        assertNull(store.get(key)!!.certificateProblem)
        server.json(itemJson("root", "x"))
        api.item("root")                                               // the session views and workers already hold
        assertEquals("Bearer syd_a", server.takeRequest().getHeader("Authorization"))
        assertEquals("resolved $key true", events.last())
    }

    @Test fun aTrustedCertificateLaterJustWorks() = runBlocking<Unit> {
        repo.load(); signIn()
        val api = repo.session(key)!!.api
        replaceCertificate(TestCertificates.selfSigned())
        runCatching { api.item("root") }
        account { it.certificateProblem != null }
        replaceCertificate(TestCertificates.issued())
        server.json(itemJson("root", "x"))
        api.item("root")
        account { it.certificateProblem == null }
        withTimeout(5_000) { while (events.size < 2) delay(10) }
        assertEquals("resolved $key false", events.last())
    }

    @Test fun aTrustedCertificateReplacedByAnUntrustedOneIsRefusedToo() = runBlocking<Unit> {
        replaceCertificate(TestCertificates.issued())
        repo.load(); signIn(pin = null)
        assertNull(store.get(key)!!.pinnedCertificate)
        replaceCertificate(certificate)
        runCatching { repo.session(key)!!.api.item("root") }
        assertEquals(certificate.sha256, account { it.certificateProblem != null }.certificateProblem!!.sha256)
        assertEquals(0, requestsSince)
    }

    @Test fun signingInAgainReplacesTheCertificate() = runBlocking<Unit> {
        repo.load(); signIn()
        val changed = TestCertificates.selfSigned()
        replaceCertificate(changed)
        runCatching { repo.session(key)!!.api.item("root") }
        account { it.certificateProblem != null }
        signIn(changed.sha256, "syd_b")
        assertEquals(changed.sha256, store.get(key)!!.pinnedCertificate)
        assertNull(store.get(key)!!.certificateProblem)
        server.json(itemJson("root", "x"))
        repo.session(key)!!.api.item("root")
        assertEquals("Bearer syd_b", server.takeRequest().getHeader("Authorization"))
    }

    @Test fun aLateRevokeUsesTheAcceptedCertificateAndNoOther() = runBlocking {
        repo.load(); signIn()
        replaceCertificate(TestCertificates.selfSigned())
        repo.signOut(key)
        assertFalse(repo.revokePending())
        assertEquals(0, requestsSince)
        replaceCertificate(certificate)
        server.enqueue(MockResponse().setResponseCode(204))
        assertTrue(repo.revokePending())
        assertEquals("Bearer syd_a", server.takeRequest().getHeader("Authorization"))
    }

    @Test fun thumbnailsUseTheCertificateOfTheirAccountOnly() = runBlocking<Unit> {
        repo.load(); signIn()
        val calls = AccountCalls(clients) { listOf(repo.session(key)!!) }
        fun load(token: String) = calls.newCall(Request.Builder().url(server.origin()).header("Authorization", "Bearer $token").build()).execute().close()
        server.enqueue(MockResponse())
        load("syd_a")
        val before = server.requestCount
        assertThrows(java.io.IOException::class.java) { load("syd_other") }
        assertEquals(before, server.requestCount)
    }

    @Test fun accountsStoredByOlderVersionsStillLoad() = runBlocking {
        File(tmp.root, "accounts.json").writeText("""{"v":1,"accounts":[{"key":"k","serverUrl":"http://192.168.1.5:8080","userId":"u","username":"jens","displayName":"Jens"}]}""")
        store.load()
        val account = store.accounts.value.single()
        assertNull(account.pinnedCertificate); assertNull(account.certificateProblem)
    }
}
