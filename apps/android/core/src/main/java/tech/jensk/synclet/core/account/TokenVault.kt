package tech.jensk.synclet.core.account

import android.content.Context
import android.util.Log
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.PreferenceDataStoreFactory
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStoreFile
import java.util.Base64
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.first
import kotlinx.serialization.Serializable
import kotlinx.serialization.Transient
import tech.jensk.synclet.core.api.SyncJson
import tech.jensk.synclet.core.api.shortKey

/** A signed-out device the server does not know about yet. [certificate]: the one accepted for [origin], see [Account.pinnedCertificate]. */
@Serializable
data class PendingRevoke(val origin: String, val token: String, val since: Long, val certificate: String? = null, @Transient val id: String = "")

/** Device tokens, encrypted ([TokenCrypto]) and bound to their account (AAD = account key). Create once per process. */
class TokenVault(private val store: DataStore<Preferences>, private val crypto: TokenCrypto) {
    private fun prefKey(accountKey: String) = stringPreferencesKey("t.${shortKey(accountKey)}")

    suspend fun save(accountKey: String, token: String) {
        val blob = crypto.encrypt(token.toByteArray(Charsets.UTF_8), accountKey.toByteArray(Charsets.UTF_8))
        store.edit { it[prefKey(accountKey)] = Base64.getEncoder().encodeToString(blob) }
    }

    /** The token, or null when none is stored or it cannot be decrypted any more (the entry is then dropped). */
    suspend fun load(accountKey: String): String? {
        val encoded = store.data.first()[prefKey(accountKey)] ?: return null
        return try {
            String(crypto.decrypt(Base64.getDecoder().decode(encoded), accountKey.toByteArray(Charsets.UTF_8)), Charsets.UTF_8)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            Log.w("SyncletVault", "token of an account cannot be decrypted (${e.javaClass.simpleName}); sign-in required")
            dropIfUnchanged(accountKey, encoded)
            null
        }
    }

    /**
     * Compare-and-delete: removes the entry only while it still holds [failed] – a token saved meanwhile (re-sign-in)
     * survives. Best effort: a failing write leaves the entry, which then simply fails again on the next load.
     */
    private suspend fun dropIfUnchanged(accountKey: String, failed: String) {
        try {
            store.edit { if (it[prefKey(accountKey)] == failed) it.remove(prefKey(accountKey)) }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            Log.w("SyncletVault", "could not drop an undecryptable token (${e.javaClass.simpleName})")
        }
    }

    suspend fun delete(accountKey: String) {
        store.edit { it.remove(prefKey(accountKey)) }
    }

    /** Keeps the token of a signed-out account until its device is revoked on the server; returns the record's id. */
    suspend fun addPendingRevoke(revoke: PendingRevoke): String {
        val id = "$REVOKE_PREFIX${UUID.randomUUID()}"
        val blob = crypto.encrypt(SyncJson.encodeToString(PendingRevoke.serializer(), revoke).toByteArray(Charsets.UTF_8), id.toByteArray(Charsets.UTF_8))
        store.edit { it[stringPreferencesKey(id)] = Base64.getEncoder().encodeToString(blob) }
        return id
    }

    suspend fun pendingRevokes(): List<PendingRevoke> = store.data.first().asMap().mapNotNull { (key, encoded) ->
        if (!key.name.startsWith(REVOKE_PREFIX)) return@mapNotNull null
        try {
            val json = crypto.decrypt(Base64.getDecoder().decode(encoded as String), key.name.toByteArray(Charsets.UTF_8))
            SyncJson.decodeFromString(PendingRevoke.serializer(), String(json, Charsets.UTF_8)).copy(id = key.name)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            Log.w("SyncletVault", "a pending sign-out cannot be decrypted (${e.javaClass.simpleName})")
            dropPendingRevoke(key.name)
            null
        }
    }

    suspend fun dropPendingRevoke(id: String) {
        store.edit { it.remove(stringPreferencesKey(id)) }
    }

    companion object {
        private const val REVOKE_PREFIX = "r."
        fun create(context: Context): TokenVault = TokenVault(
            PreferenceDataStoreFactory.create(produceFile = { context.preferencesDataStoreFile("tokens") }),
            KeystoreTokenCrypto(),
        )
    }
}
