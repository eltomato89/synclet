package tech.jensk.synclet.core.tls

import android.app.Application
import java.security.Security
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

/** The same rules with Conscrypt, the TLS provider of Android (Robolectric installs it). */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], application = Application::class)
class ServerClientsConscryptTest : ServerClientsTest() {
    @Test fun runsOnConscrypt() {
        val provider = javax.net.ssl.SSLContext.getInstance("TLS").provider.name
        assertTrue("$provider of ${Security.getProviders().map { it.name }}", provider.contains("Conscrypt", ignoreCase = true))
    }
}
