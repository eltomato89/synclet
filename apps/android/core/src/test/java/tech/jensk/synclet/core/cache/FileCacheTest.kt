package tech.jensk.synclet.core.cache

import java.io.File
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import tech.jensk.synclet.core.api.SyncError
import tech.jensk.synclet.core.api.SyncItem
import tech.jensk.synclet.core.api.SyncJson
import tech.jensk.synclet.core.api.sha256Hex
import tech.jensk.synclet.core.testing.F1
import tech.jensk.synclet.core.testing.F2
import tech.jensk.synclet.core.testing.api
import tech.jensk.synclet.core.testing.itemJson
import tech.jensk.synclet.core.testing.json

class FileCacheTest {
    @get:Rule val tmp = TemporaryFolder()
    private val server = MockWebServer()
    @Before fun setUp() = server.start()
    @After fun tearDown() = server.shutdown()
    private fun item(id: String, version: Long, size: Long = 5) =
        SyncJson.decodeFromString(SyncItem.serializer(), itemJson(id, "a.txt", version = version, size = size))

    @Test fun fetchDownloadsOnceAndIsVersionBound() = runBlocking {
        val cache = FileCache(tmp.root)
        val api = server.api()
        server.enqueue(MockResponse().setBody("hello"))
        val f1 = cache.fetch(api, "srv:u1", item(F1, 1))
        assertEquals("hello", f1.readText())
        assertEquals(f1, cache.fetch(api, "srv:u1", item(F1, 1)))
        assertEquals(1, server.requestCount)
        assertNull(cache.cached("srv:u1", item(F1, 2)))
        server.enqueue(MockResponse().setBody("HELLO"))
        val f2 = cache.fetch(api, "srv:u1", item(F1, 2))
        assertEquals("HELLO", f2.readText())
        assertFalse(f1.exists())
        assertEquals(f2, cache.latestAny("srv:u1", F1))
    }

    @Test fun shortDownloadIsRejectedAndNotCached() = runBlocking {
        val cache = FileCache(tmp.root)
        server.enqueue(MockResponse().setBody("hel"))              // item.size is 5
        assertThrows(SyncError.InvalidResponse::class.java) { runBlocking { cache.fetch(server.api(), "srv:u1", item(F1, 1)) } }
        assertNull(cache.cached("srv:u1", item(F1, 1)))
        assertNull(cache.latestAny("srv:u1", F1))
        // Nothing partial is left to be resumed from either: the next fetch downloads from the start.
        server.enqueue(MockResponse().setBody("hello"))
        assertEquals("hello", cache.fetch(server.api(), "srv:u1", item(F1, 1)).readText())
        server.takeRequest()
        assertNull(server.takeRequest().getHeader("Range"))
    }

    private fun hashed(version: Long, text: String) = item(F1, version, text.length.toLong()).copy(sha256 = sha256Hex(text))
    private fun enqueueItem(item: SyncItem) = server.json(SyncJson.encodeToString(SyncItem.serializer(), item))

    @Test fun contentNewerThanItsMetadataIsCachedUnderTheNewVersion() = runBlocking {
        val cache = FileCache(tmp.root)
        server.enqueue(MockResponse().setBody("HELLO"))           // edited on the server's disk, same size
        enqueueItem(hashed(2, "HELLO"))
        val fetched = cache.fetchCurrent(server.api(), "k", hashed(1, "hello"))
        assertEquals("HELLO", fetched.file.readText())
        assertEquals("v2", fetched.item.contentEtag)
        assertTrue(fetched.verified)
        assertNull(cache.cached("k", hashed(1, "hello")))
        assertEquals(fetched.file, cache.cached("k", hashed(2, "HELLO")))
        assertEquals(2, server.requestCount)
    }

    @Test fun contentThatChangesAgainIsDownloadedAgain() = runBlocking {
        val cache = FileCache(tmp.root)
        server.enqueue(MockResponse().setBody("HELLO"))
        enqueueItem(hashed(3, "third"))
        server.enqueue(MockResponse().setBody("third"))
        val fetched = cache.fetchCurrent(server.api(), "k", hashed(1, "hello"))
        assertEquals("third", fetched.file.readText())
        assertEquals("v3", fetched.item.contentEtag)
    }

    @Test fun contentTheServerHasNotIndexedYetIsReadableButNotStoredAsTheOldVersion() = runBlocking {
        val cache = FileCache(tmp.root)
        server.enqueue(MockResponse().setBody("HELLO"))
        enqueueItem(hashed(1, "hello"))                           // metadata still names the old version
        val fetched = cache.fetchCurrent(server.api(), "k", hashed(1, "hello"))
        assertEquals("HELLO", fetched.file.readText())
        assertFalse(fetched.verified)
        assertNull(cache.cached("k", hashed(1, "hello")))
    }

    @Test fun evictsLeastRecentlyUsedAboveTheLimit() = runBlocking {
        val cache = FileCache(tmp.root, maxBytes = 8, graceMs = 0)
        val api = server.api()
        server.enqueue(MockResponse().setBody("aaaaa")); cache.fetch(api, "k", item(F1, 1))
        Thread.sleep(20)
        server.enqueue(MockResponse().setBody("bbbbb")); cache.fetch(api, "k", item(F2, 1))
        assertNull(cache.cached("k", item(F1, 1)))
        assertNotNull(cache.cached("k", item(F2, 1)))
    }

    /** Answers a content request once the gate of its item is open. */
    private fun gated(vararg bodies: Pair<String, String>): Map<String, CountDownLatch> {
        val gates = bodies.associate { (id, _) -> id to CountDownLatch(1) }
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val (id, body) = bodies.first { (id, _) -> id in request.path!! }
                gates.getValue(id).await(10, TimeUnit.SECONDS)
                return MockResponse().setBody(body)
            }
        }
        return gates
    }
    private suspend fun awaitDownload(root: File, count: Int) = withTimeout(10_000) {
        while (server.requestCount < count || root.walk().count { it.isDirectory && it.name.length == 64 } < count) delay(5)
    }

    @Test fun aRunningDownloadIsNotEvictedByAnother() = runBlocking {
        val cache = FileCache(tmp.root, maxBytes = 8, graceMs = 0)
        val api = server.api()
        val gates = gated(F1 to "aaaaa", F2 to "bbbbb")
        val slow = async(Dispatchers.IO) { cache.fetch(api, "k", item(F1, 1)) }
        awaitDownload(tmp.root, 1)
        // Left behind by an earlier, interrupted attempt; the limit is exceeded as soon as F2 is stored.
        val partial = File(tmp.root.walk().first { it.isDirectory && it.name.length == 64 }, ".partial").apply { writeText("aaaaa") }
        gates.getValue(F2).countDown()
        cache.fetch(api, "k", item(F2, 1))
        assertTrue(partial.exists())
        gates.getValue(F1).countDown()
        assertEquals("aaaaa", slow.await().readText())
    }

    @Test fun aFileJustHandedOutIsNotEvicted() = runBlocking {
        val cache = FileCache(tmp.root, maxBytes = 8)
        val api = server.api()
        server.enqueue(MockResponse().setBody("aaaaa")); val first = cache.fetch(api, "k", item(F1, 1))
        Thread.sleep(20)
        server.enqueue(MockResponse().setBody("bbbbb")); val second = cache.fetch(api, "k", item(F2, 1))
        assertEquals("aaaaa", first.readText())
        assertEquals("bbbbb", second.readText())
    }

    @Test fun aNewVersionDoesNotBreakTheRunningDownloadOfTheOldOne() = runBlocking {
        val cache = FileCache(tmp.root)
        val api = server.api()
        val gate = CountDownLatch(1)
        server.dispatcher = object : Dispatcher() {
            private val calls = AtomicInteger()
            override fun dispatch(request: RecordedRequest): MockResponse {
                if (calls.getAndIncrement() > 0) return MockResponse().setBody("HELLO")
                gate.await(10, TimeUnit.SECONDS)
                return MockResponse().setBody("hello")
            }
        }
        val old = async(Dispatchers.IO) { cache.fetch(api, "k", item(F1, 1)) }
        awaitDownload(tmp.root, 1)
        val oldDir = tmp.root.walk().first { it.isDirectory && it.name.length == 64 }
        assertEquals("HELLO", cache.fetch(api, "k", item(F1, 2)).readText())
        assertTrue(oldDir.exists())
        gate.countDown()
        assertEquals("hello", old.await().readText())
    }

    @Test fun theLimitCountsWhatAnEarlierProcessLeft() = runBlocking {
        val api = server.api()
        server.enqueue(MockResponse().setBody("aaaaa")); FileCache(tmp.root).fetch(api, "k", item(F1, 1))
        Thread.sleep(20)
        val cache = FileCache(tmp.root, maxBytes = 8, graceMs = 0)
        server.enqueue(MockResponse().setBody("bbbbb")); cache.fetch(api, "k", item(F2, 1))
        assertNull(cache.cached("k", item(F1, 1)))
        assertEquals(5L, cache.sizeBytes())
    }

    @Test fun clearKeepsARunningDownload() = runBlocking {
        val cache = FileCache(tmp.root)
        val api = server.api()
        val gates = gated(F1 to "aaaaa", F2 to "bbbbb")
        gates.getValue(F2).countDown()
        cache.fetch(api, "k", item(F2, 1))
        val running = async(Dispatchers.IO) { cache.fetch(api, "k", item(F1, 1)) }
        awaitDownload(tmp.root, 2)
        val dir = tmp.root.walk().single { it.isDirectory && it.name.length == 64 && it.parentFile!!.name == F1 }
        cache.clear()
        assertNull(cache.cached("k", item(F2, 1)))
        assertTrue(dir.exists())
        gates.getValue(F1).countDown()
        assertEquals("aaaaa", running.await().readText())
    }

    @Test fun clearAccountOnlyTouchesThatAccount() = runBlocking {
        val cache = FileCache(tmp.root)
        val api = server.api()
        server.enqueue(MockResponse().setBody("a")); cache.fetch(api, "k1", item(F1, 1, 1))
        server.enqueue(MockResponse().setBody("b")); cache.fetch(api, "k2", item(F1, 1, 1))
        cache.clearAccount("k1")
        assertNull(cache.cached("k1", item(F1, 1, 1)))
        assertNotNull(cache.cached("k2", item(F1, 1, 1)))
    }

    /** Server strings never become path segments: whatever they contain, the file stays in the item's directory. */
    @Test fun aHostileContentEtagCannotLeaveTheCache() = runBlocking {
        val root = tmp.newFolder("cache")
        val cache = FileCache(root)
        val victim = tmp.newFolder("files").resolve("accounts.json").apply { writeText("mine") }
        for (etag in listOf("../../../../files", "../../x", "/abs", "..", ".", "a/b")) {
            server.enqueue(MockResponse().setBody("hello"))
            val item = item(F1, 1).copy(contentEtag = etag, name = "accounts.json")
            val file = cache.fetch(server.api(), "srv:u1", item)
            assertEquals(root.canonicalFile, file.canonicalFile.parentFile!!.parentFile!!.parentFile!!.parentFile)
            assertEquals(file, cache.cached("srv:u1", item))
        }
        assertEquals("mine", victim.readText())
    }

    @Test fun evictRefusesAnIdThatIsNotAnId() {
        val root = tmp.newFolder("cache")
        val uploads = tmp.newFolder("uploads").resolve("pending").apply { writeText("edit") }
        for (id in listOf("../../uploads", "..", "", "a/b")) {
            assertThrows(IllegalArgumentException::class.java) { FileCache(root).evict("srv:u1", id) }
        }
        assertEquals("edit", uploads.readText())
    }
}
