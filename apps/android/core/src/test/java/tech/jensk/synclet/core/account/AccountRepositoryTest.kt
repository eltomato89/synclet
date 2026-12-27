package tech.jensk.synclet.core.account

import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import java.io.File
import java.util.concurrent.CopyOnWriteArrayList
import javax.crypto.KeyGenerator
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import tech.jensk.synclet.core.api.AppTokens
import tech.jensk.synclet.core.api.PublicUser
import tech.jensk.synclet.core.api.SyncAccount
import tech.jensk.synclet.core.api.SyncError
import tech.jensk.synclet.core.api.SyncJson
import tech.jensk.synclet.core.auth.BrowserLogin
import tech.jensk.synclet.core.auth.DeviceRegistrar
import tech.jensk.synclet.core.testing.error
import tech.jensk.synclet.core.testing.json
import tech.jensk.synclet.core.tls.ServerClients

class AccountRepositoryTest {
    @get:Rule val tmp = TemporaryFolder()
    private val server = MockWebServer()
    private val scope = CoroutineScope(Dispatchers.IO + Job())
    private val signedOut = CopyOnWriteArrayList<String>()
    private val signedIn = CopyOnWriteArrayList<String>()
    private lateinit var store: AccountStore
    private lateinit var vault: TokenVault
    private lateinit var dataStore: androidx.datastore.core.DataStore<androidx.datastore.preferences.core.Preferences>

    @Before fun setUp() {
        server.start()
        store = AccountStore(File(tmp.root, "accounts.json"))
        dataStore = PreferenceDataStoreFactory.create(scope = scope, produceFile = { File(tmp.root, "t.preferences_pb") })
        vault = TokenVault(dataStore, SoftwareTokenCrypto(KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()))
    }
    @After fun tearDown() { scope.cancel(); server.shutdown() }

    private fun repo() = AccountRepository(store, vault, ServerClients(OkHttpClient()), BrowserLogin(ServerClients(OkHttpClient())), DeviceRegistrar(ServerClients(OkHttpClient())),
        deviceName = "Pixel 9", installationId = "inst", appVersion = "0.1.5", scope = scope,
        onSignedIn = { signedIn += it }, onSignedOut = { signedOut += it }, onRevokePending = { revokesPending++ })
    private var revokesPending = 0
    private val accountJson = """{"userId":"u1","email":null,"displayName":"Jens","organizationId":"srv:u1","organizationName":"Synclet","slug":"jens","canWrite":true,"spaces":[{"id":"personal","kind":"personal","name":"Meine Dateien","rootId":"root","canWrite":true}],"areas":{"personal":true,"shared":false,"customers":false,"projects":false},"quotaBytes":0,"usedBytes":0,"maxUploadBytes":1000,"cursor":"1"}"""
    private val deviceJson = """{"id":"d1","name":"Pixel 9","platform":"android","appVersion":"0.1.5","createdAt":"2026-10-16T08:00:00.000Z","lastSeenAt":null}"""
    private val tokens = AppTokens("jwt", "syr_x", PublicUser("u1", "jens", "Jens", null, "admin"))

    @Test fun completeBrowserLoginRegistersStoresAndEndsTheSession() = runBlocking {
        server.json("""{"device":$deviceJson,"token":"syd_new","account":$accountJson}""", 201)
        server.json(accountJson)
        server.enqueue(MockResponse().setResponseCode(204))
        val repo = repo(); repo.load()
        val account = repo.completeBrowserLogin(server.url("/"), tokens)
        assertEquals("srv:u1", account.key)
        assertEquals("Bearer jwt", server.takeRequest().getHeader("Authorization"))          // registration
        assertEquals("Bearer syd_new", server.takeRequest().getHeader("Authorization"))      // /account with the device token
        assertEquals("synclet_refresh=syr_x", server.takeRequest().getHeader("Cookie"))     // session ended
        assertEquals("syd_new", vault.load("srv:u1"))
        assertEquals("syd_new", repo.session("srv:u1")!!.api.currentToken())
        assertEquals(listOf("srv:u1"), signedIn)
    }

    @Test fun missingTokenMarksSignInRequired() = runBlocking {
        store.upsert(Account.from(server.url("/"), SyncJson.decodeFromString(SyncAccount.serializer(), accountJson), 1))
        val repo = repo(); repo.load()
        assertTrue(store.get("srv:u1")!!.needsSignIn)
        assertTrue(repo.session("srv:u1")!!.tokens.signInRequired)
    }

    /** Review focus: the Keystore key is gone (device migration) – no crash, the account asks for a new sign-in. */
    @Test fun undecryptableTokenMarksSignInRequired() = runBlocking {
        store.upsert(Account.from(server.url("/"), SyncJson.decodeFromString(SyncAccount.serializer(), accountJson), 1))
        TokenVault(dataStore, SoftwareTokenCrypto(KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()))
            .save("srv:u1", "syd_old")
        val repo = repo(); repo.load()
        assertTrue(store.get("srv:u1")!!.needsSignIn)
        assertTrue(repo.session("srv:u1")!!.tokens.signInRequired)
        assertNull(repo.session("srv:u1")!!.api.currentToken())
    }

    @Test fun unauthorizedResponseMarksTheAccount() = runBlocking<Unit> {
        server.json("""{"device":$deviceJson,"token":"syd_a","account":$accountJson}""", 201)
        server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        val repo = repo(); repo.load(); repo.completeBrowserLogin(server.url("/"), tokens)
        server.error(401, "device_revoked")
        runCatching { repo.session("srv:u1")!!.api.item("root") }
        withTimeout(5_000) { store.accounts.first { it.single().needsSignIn } }
    }

    @Test fun reLoginReplacesTheTokenAndClearsSignInRequired() = runBlocking<Unit> {
        repeat(2) { n ->
            server.json("""{"device":$deviceJson,"token":"syd_$n","account":$accountJson}""", 201)
            server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        }
        val repo = repo(); repo.load()
        repo.completeBrowserLogin(server.url("/"), tokens)
        val session = repo.session("srv:u1")!!
        session.tokens.onUnauthorized("syd_0", SyncError.Http(401, "device_revoked", null))
        repo.completeBrowserLogin(server.url("/"), tokens)
        assertSame(session, repo.session("srv:u1"))
        assertEquals("syd_1", session.api.currentToken())
        withTimeout(5_000) { store.accounts.first { !it.single().needsSignIn } }
    }

    @Test fun signOutRevokesTheDeviceAndDropsEverything() = runBlocking {
        server.json("""{"device":$deviceJson,"token":"syd_a","account":$accountJson}""", 201)
        server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        val repo = repo(); repo.load(); repo.completeBrowserLogin(server.url("/"), tokens)
        server.enqueue(MockResponse().setResponseCode(204))
        repo.signOut("srv:u1")
        repeat(3) { server.takeRequest() }
        assertEquals("/api/sync/v1/devices/current", server.takeRequest().path)
        assertNull(vault.load("srv:u1")); assertNull(store.get("srv:u1")); assertNull(repo.session("srv:u1"))
        assertEquals(listOf("srv:u1"), signedOut)
        assertEquals(0, revokesPending); assertFalse(repo.hasPendingRevokes())
    }

    /** The server is slow to answer: here the account is gone at once, and a new sign-in is not undone by the old sign-out. */
    @Test fun aSignInDuringTheSignOutIsKept() = runBlocking {
        server.json("""{"device":$deviceJson,"token":"syd_a","account":$accountJson}""", 201)
        server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        val repo = repo(); repo.load(); repo.completeBrowserLogin(server.url("/"), tokens)
        repeat(3) { server.takeRequest() }

        server.enqueue(MockResponse().setResponseCode(204).setHeadersDelay(1, TimeUnit.SECONDS))
        val signOut = launch(Dispatchers.IO) { repo.signOut("srv:u1") }
        assertEquals("Bearer syd_a", server.takeRequest(5, TimeUnit.SECONDS)!!.getHeader("Authorization"))
        assertNull(store.get("srv:u1"))
        assertEquals(listOf("srv:u1"), signedOut)

        server.json("""{"device":$deviceJson,"token":"syd_b","account":$accountJson}""", 201)
        server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        repo.completeBrowserLogin(server.url("/"), tokens)
        signOut.join()
        assertEquals("syd_b", vault.load("srv:u1"))
        assertEquals("syd_b", repo.session("srv:u1")!!.api.currentToken())
        assertNotNull(store.get("srv:u1"))
        assertFalse(repo.hasPendingRevokes())
    }

    @Test fun aSignOutTheServerMissedIsRevokedLater() = runBlocking {
        server.json("""{"device":$deviceJson,"token":"syd_a","account":$accountJson}""", 201)
        server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        val repo = repo(); repo.load(); repo.completeBrowserLogin(server.url("/"), tokens)
        repeat(3) { server.takeRequest() }

        server.error(502, null)
        repo.signOut("srv:u1")
        assertNull(vault.load("srv:u1")); assertNull(store.get("srv:u1"))       // signed out here at once
        assertEquals(1, revokesPending)
        server.takeRequest()

        val restarted = repo()                                                  // the record survives the process
        assertTrue(restarted.hasPendingRevokes())
        server.error(500, null)
        assertFalse(restarted.revokePending())
        server.takeRequest()
        server.enqueue(MockResponse().setResponseCode(204))
        assertTrue(restarted.revokePending())
        val revoke = server.takeRequest()
        assertEquals("DELETE", revoke.method)
        assertEquals("/api/sync/v1/devices/current", revoke.path)
        assertEquals("Bearer syd_a", revoke.getHeader("Authorization"))
        assertFalse(restarted.hasPendingRevokes())
    }

    @Test fun aTokenTheServerNoLongerAcceptsIsNotRevokedAgain() = runBlocking {
        vault.addPendingRevoke(PendingRevoke(server.url("/").toString(), "syd_old", since = System.currentTimeMillis()))
        server.error(401, "device_revoked")
        assertTrue(repo().revokePending())
        assertFalse(repo().hasPendingRevokes())
    }

    @Test fun aServerThatNeverComesBackIsGivenUpAfterAMonth() = runBlocking {
        vault.addPendingRevoke(PendingRevoke(server.url("/").toString(), "syd_old", since = 0))
        server.error(502, null)
        assertTrue(repo().revokePending())
        assertFalse(repo().hasPendingRevokes())
    }

    /** Leaving the login screen mid-way must neither lose the registered device nor leave the login session open. */
    @Test fun cancelledCompletionStillStoresTheDeviceAndEndsTheSession() = runBlocking {
        server.json("""{"device":$deviceJson,"token":"syd_new","account":$accountJson}""", 201)
        server.enqueue(MockResponse().setResponseCode(200).setHeader("Content-Type", "application/json")
            .setBody(accountJson).setBodyDelay(500, TimeUnit.MILLISECONDS))
        server.enqueue(MockResponse().setResponseCode(204))
        val repo = repo(); repo.load()
        val job = launch(Dispatchers.IO) { repo.completeBrowserLogin(server.url("/"), tokens) }
        server.takeRequest(5, TimeUnit.SECONDS)!!                       // registration
        server.takeRequest(5, TimeUnit.SECONDS)!!                       // /account (delayed)
        job.cancelAndJoin()
        assertEquals("/api/auth/logout", server.takeRequest(5, TimeUnit.SECONDS)!!.path)
        assertEquals("syd_new", vault.load("srv:u1"))
        assertNotNull(repo.session("srv:u1"))
    }

    @Test fun failingSignOutCallbackStillReportsTheChange() = runBlocking {
        server.json("""{"device":$deviceJson,"token":"syd_a","account":$accountJson}""", 201)
        server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        var changed = 0
        val repo = AccountRepository(store, vault, ServerClients(OkHttpClient()), BrowserLogin(ServerClients(OkHttpClient())), DeviceRegistrar(ServerClients(OkHttpClient())),
            deviceName = "Pixel 9", installationId = "inst", appVersion = "0.1.5", scope = scope,
            onAccountsChanged = { changed++ }, onSignedOut = { error("boom") })
        repo.load(); repo.completeBrowserLogin(server.url("/"), tokens)
        val before = changed
        server.enqueue(MockResponse().setResponseCode(204))
        runCatching { repo.signOut("srv:u1") }
        assertEquals(before + 1, changed)
        assertNull(store.get("srv:u1"))
    }

    /** The store must never publish an account whose session does not exist yet. */
    @Test fun sessionExistsWhenTheAccountIsPublished() = runBlocking {
        server.json("""{"device":$deviceJson,"token":"syd_a","account":$accountJson}""", 201)
        server.json(accountJson); server.enqueue(MockResponse().setResponseCode(204))
        val repo = repo(); repo.load()
        val seen = CopyOnWriteArrayList<Boolean>()
        val watcher = launch(Dispatchers.Unconfined) {
            store.accounts.collect { list -> list.forEach { seen += repo.session(it.key) != null } }
        }
        repo.completeBrowserLogin(server.url("/"), tokens)
        watcher.cancel()
        assertTrue(seen.isNotEmpty())
        assertTrue(seen.all { it })
    }
}
