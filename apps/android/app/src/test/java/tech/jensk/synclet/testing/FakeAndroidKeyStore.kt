package tech.jensk.synclet.testing

import android.security.keystore.KeyGenParameterSpec
import java.io.InputStream
import java.io.OutputStream
import java.security.Key
import java.security.KeyStoreSpi
import java.security.Provider
import java.security.SecureRandom
import java.security.Security
import java.security.cert.Certificate
import java.security.spec.AlgorithmParameterSpec
import java.util.Collections
import java.util.Date
import java.util.Enumeration
import java.util.concurrent.ConcurrentHashMap
import javax.crypto.KeyGenerator
import javax.crypto.KeyGeneratorSpi
import javax.crypto.SecretKey

/** The JVM has no `AndroidKeyStore`: AES keys in memory, as far as the token vault needs them. */
object FakeAndroidKeyStore {
    private const val NAME = "AndroidKeyStore"
    internal val keys = ConcurrentHashMap<String, SecretKey>()

    fun install() {
        keys.clear()
        Security.removeProvider(NAME)          // JVM-wide: may be of another Robolectric sandbox
        Security.addProvider(object : Provider(NAME, 1.0, "test") {
            init {
                put("KeyStore.$NAME", FakeKeyStoreSpi::class.java.name)
                put("KeyGenerator.AES", FakeAesGeneratorSpi::class.java.name)
            }
        })
    }
}

class FakeAesGeneratorSpi : KeyGeneratorSpi() {
    private lateinit var alias: String
    override fun engineInit(random: SecureRandom?) = throw UnsupportedOperationException()
    override fun engineInit(keysize: Int, random: SecureRandom?) = throw UnsupportedOperationException()
    override fun engineInit(params: AlgorithmParameterSpec?, random: SecureRandom?) { alias = (params as KeyGenParameterSpec).keystoreAlias }
    override fun engineGenerateKey(): SecretKey {
        Thread.sleep(50)                                // real hardware takes its time as well
        return KeyGenerator.getInstance("AES", "SunJCE").apply { init(256) }.generateKey().also { FakeAndroidKeyStore.keys[alias] = it }
    }
}

class FakeKeyStoreSpi : KeyStoreSpi() {
    override fun engineGetKey(alias: String, password: CharArray?): Key? = FakeAndroidKeyStore.keys[alias]
    override fun engineLoad(stream: InputStream?, password: CharArray?) = Unit
    override fun engineContainsAlias(alias: String) = FakeAndroidKeyStore.keys.containsKey(alias)
    override fun engineIsKeyEntry(alias: String) = engineContainsAlias(alias)
    override fun engineSize() = FakeAndroidKeyStore.keys.size
    override fun engineAliases(): Enumeration<String> = Collections.enumeration(FakeAndroidKeyStore.keys.keys)
    override fun engineDeleteEntry(alias: String) { FakeAndroidKeyStore.keys.remove(alias) }
    override fun engineGetCreationDate(alias: String): Date? = null
    override fun engineGetCertificate(alias: String): Certificate? = null
    override fun engineGetCertificateChain(alias: String): Array<Certificate>? = null
    override fun engineGetCertificateAlias(cert: Certificate?): String? = null
    override fun engineIsCertificateEntry(alias: String) = false
    override fun engineSetKeyEntry(alias: String, key: Key?, password: CharArray?, chain: Array<out Certificate>?) = throw UnsupportedOperationException()
    override fun engineSetKeyEntry(alias: String, key: ByteArray?, chain: Array<out Certificate>?) = throw UnsupportedOperationException()
    override fun engineSetCertificateEntry(alias: String, cert: Certificate?) = throw UnsupportedOperationException()
    override fun engineStore(stream: OutputStream?, password: CharArray?) = Unit
}
