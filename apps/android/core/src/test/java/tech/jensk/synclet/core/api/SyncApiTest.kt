package tech.jensk.synclet.core.api

import java.io.File
import java.nio.file.Files
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test
import tech.jensk.synclet.core.testing.*

class SyncApiTest {
    private val server = MockWebServer()
    private val tokens = RecordingTokens()
    private lateinit var api: SyncApi

    @Before fun setUp() { server.start(); api = server.api(tokens) }
    @After fun tearDown() { server.shutdown() }

    @Test fun childrenSendsBearerQueryAndIgnoresUnknownFields() = runBlocking {
        server.json("""{"items":[${itemJson(D1, "Docs", extra = ",\"future\":42")}],"nextPageToken":"p2","cursor":"7","x":1}""")
        val page = api.children("root", pageToken = "abc", limit = 2, folderThumbnails = true)
        val request = server.takeRequest()
        assertEquals("/api/sync/v1/items/root/children?pageToken=abc&limit=2&folderThumbnails=1", request.path)
        assertEquals("Bearer syd_test", request.getHeader("Authorization"))
        assertEquals(listOf("Docs"), page.items.map { it.name })
        assertTrue(page.items.single().isFolder)
        assertEquals("p2", page.nextPageToken)
    }

    /** What the app is built with: neither content nor requests go anywhere but to the account's address. */
    @Test fun redirectsAreNotFollowed() = runBlocking {
        val other = MockWebServer().apply { start() }
        try {
            val api = server.api(tokens, SyncHttp.client("test"))
            val file = Files.createTempFile("up", null).toFile().apply { writeText("hello"); deleteOnExit() }
            for (target in listOf(other.url("/x"), server.url("/x"))) {
                val calls = listOf<suspend () -> Unit>({ api.account() }, { api.download(F1, File(file.path + ".down")) },
                    { api.replaceContent(F1, file, "v1") }, { api.uploadNew("root", "a.txt", file) })
                for (call in calls) {
                    server.enqueue(MockResponse().setResponseCode(307).setHeader("Location", target.toString()))
                    try { call(); fail() } catch (e: SyncError.Http) { assertEquals(307, e.status) }
                }
            }
            assertEquals(0, other.requestCount)
            assertEquals(8, server.requestCount)
        } finally {
            other.shutdown()
        }
    }

    @Test fun allChildrenFollowsNextPageToken() = runBlocking {
        server.json("""{"items":[${itemJson(D1, "A")}],"nextPageToken":"n1","cursor":"1"}""")
        server.json("""{"items":[${itemJson(F1, "b.txt")}],"nextPageToken":null,"cursor":"1"}""")
        assertEquals(listOf("A", "b.txt"), api.allChildren("root").map { it.name })
        server.takeRequest()
        assertTrue(server.takeRequest().path!!.contains("pageToken=n1"))
    }

    @Test fun conflictMapsToHttpErrorWithCodeAndItem() = runBlocking {
        server.error(412, "conflict", itemJson = itemJson(F1, "a.txt", version = 2))
        try { api.patchItem(F1, name = "b.txt", ifMatch = "v1"); fail() } catch (e: SyncError.Http) {
            assertEquals(412, e.status); assertEquals(ErrorCodes.CONFLICT, e.code); assertEquals("v2", e.item?.etag)
        }
        val request = server.takeRequest()
        assertEquals("PATCH", request.method)
        assertEquals("\"v1\"", request.getHeader("If-Match"))
        assertEquals("""{"name":"b.txt"}""", request.body.readUtf8())
    }

    @Test fun unauthorizedIsReportedWithTheSentToken() = runBlocking {
        server.error(401, "device_revoked")
        try { api.item(F1); fail() } catch (e: SyncError.Http) { assertEquals(401, e.status) }
        assertEquals("syd_test", tokens.failures.single().first)
        assertEquals("device_revoked", tokens.failures.single().second.code)
    }

    @Test fun missingTokenFailsWithoutRequest() = runBlocking {
        tokens.value = null
        try { api.account(); fail() } catch (e: SyncError.SignInRequired) { }
        assertEquals(0, server.requestCount)
    }

    @Test fun uploadNewSendsRawBodyAndQuery() = runBlocking {
        val file = Files.createTempFile("up", ".txt").toFile().apply { writeText("hello") }
        server.json(itemJson(F1, "a b.txt"), 201)
        val item = api.uploadNew("root", "a b.txt", file)
        val request = server.takeRequest()
        assertEquals("/api/sync/v1/items/upload?parentId=root&name=a%20b.txt&onConflict=rename", request.path)
        assertEquals("application/octet-stream", request.getHeader("Content-Type"))
        assertEquals("hello", request.body.readUtf8())
        assertEquals(F1, item.id)
    }

    @Test fun downloadResumesWithRangeAndIfRange() = runBlocking {
        val target = Files.createTempFile("dl", ".part").toFile().apply { writeText("hel") }
        server.enqueue(MockResponse().setResponseCode(206).setHeader("Content-Range", "bytes 3-4/5").setBody("lo"))
        assertEquals(5L, api.download(F1, target, ifRange = "v1"))
        val request = server.takeRequest()
        assertEquals("bytes=3-", request.getHeader("Range"))
        assertEquals("\"v1\"", request.getHeader("If-Range"))
        assertEquals("hello", target.readText())
    }

    @Test fun downloadStartsOverWhenServerSendsTheWholeFile() = runBlocking {
        val target = Files.createTempFile("dl", ".part").toFile().apply { writeText("old") }
        server.enqueue(MockResponse().setResponseCode(200).setBody("fresh"))
        assertEquals(5L, api.download(F1, target, ifRange = "v1"))
        assertEquals("fresh", target.readText())
    }

    @Test fun resumedDownloadWithAnotherStartIsDiscardedAndRestarted() = runBlocking {
        val target = Files.createTempFile("dl", ".part").toFile().apply { writeText("hel") }
        // The server answers a range that does not continue the local file: appending would corrupt it.
        server.enqueue(MockResponse().setResponseCode(206).setHeader("Content-Range", "bytes 0-4/5").setBody("hello"))
        server.enqueue(MockResponse().setResponseCode(200).setBody("hello"))
        assertEquals(5L, api.download(F1, target, ifRange = "v1"))
        assertEquals("hello", target.readText())
        assertEquals("bytes=3-", server.takeRequest().getHeader("Range"))
        val retry = server.takeRequest()
        assertNull(retry.getHeader("Range"))
        assertNull(retry.getHeader("If-Range"))
    }

    @Test fun resumedDownloadWithoutContentRangeIsRestarted() = runBlocking {
        val target = Files.createTempFile("dl", ".part").toFile().apply { writeText("hel") }
        server.enqueue(MockResponse().setResponseCode(206).setBody("lo"))
        server.enqueue(MockResponse().setResponseCode(200).setBody("hello"))
        assertEquals(5L, api.download(F1, target, ifRange = "v1"))
        assertEquals("hello", target.readText())
        assertEquals(2, server.requestCount)
    }

    @Test fun deleteSendsIfMatch() = runBlocking {
        server.enqueue(MockResponse().setResponseCode(204))
        api.deleteItem(D1, ifMatch = "t00000000000000a1")
        val request = server.takeRequest()
        assertEquals("DELETE", request.method)
        assertEquals("\"t00000000000000a1\"", request.getHeader("If-Match"))
    }

    @Test fun transportErrorsAreWrapped() = runBlocking {
        val port = server.port
        server.shutdown()
        val dead = SyncApi(okhttp3.HttpUrl.Builder().scheme("http").host("127.0.0.1").port(port).build(), okhttp3.OkHttpClient(), tokens)
        try { dead.item(F1); fail() } catch (e: SyncError.Transport) { }
    }

    @Test fun relativeUrlsResolveAgainstTheOrigin() {
        val resolved = api.resolve("/api/sync/v1/items/x/content?dt=1")
        assertEquals(server.hostName, resolved.host)
        assertEquals(server.port, resolved.port)
        assertEquals("/api/sync/v1/items/x/content", resolved.encodedPath)
        assertEquals(resolved, api.resolve(resolved.toString()))
    }

    @Test fun urlsOfAnotherOriginAreRefused() {
        for (url in listOf("https://evil.example/video.mp4", "//evil.example/v", "http://192.168.1.1/", "http://${server.hostName}:1/v")) {
            try { api.resolve(url); fail(url) } catch (e: SyncError.InvalidResponse) { }
        }
    }

    @Test fun tokenIsNeverSentToAnotherOrigin() = runBlocking {
        val builder = okhttp3.Request.Builder().url("https://evil.example/api/sync/v1/account")
        try { api.send(builder); fail() } catch (e: SyncError.InvalidResponse) { }
        assertNull(server.takeRequest(100, java.util.concurrent.TimeUnit.MILLISECONDS))
    }
}
