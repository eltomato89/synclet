package tech.jensk.synclet.account

import java.util.concurrent.Callable
import java.util.concurrent.Executors
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import tech.jensk.synclet.core.account.KeystoreTokenCrypto
import tech.jensk.synclet.testing.FakeAndroidKeyStore

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class TokenKeyTest {
    /** A second key under the same alias would make the token encrypted with the first one unreadable. */
    @Test fun theFirstUseFromSeveralThreadsCreatesOneKey() {
        FakeAndroidKeyStore.install()
        val crypto = KeystoreTokenCrypto()
        val aad = "srv:u1".toByteArray()
        val pool = Executors.newFixedThreadPool(4)
        try {
            val blobs = pool.invokeAll(List(4) { n -> Callable { crypto.encrypt("syd_$n".toByteArray(), aad) } }).map { it.get() }
            // Another instance, as after a restart: the key is found again by its alias.
            assertEquals(List(4) { "syd_$it" }, blobs.map { String(KeystoreTokenCrypto().decrypt(it, aad)) })
        } finally {
            pool.shutdown()
        }
    }
}
