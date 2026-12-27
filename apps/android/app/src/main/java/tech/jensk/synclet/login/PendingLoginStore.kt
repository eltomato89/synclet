package tech.jensk.synclet.login

import java.io.File
import kotlinx.serialization.Serializable
import tech.jensk.synclet.core.api.SyncJson

@Serializable
data class PendingLogin(
    val origin: String, val verifier: String, val state: String, val loginHint: String? = null, val createdAt: Long,
    /** SHA-256 of the server certificate the user accepted for this sign-in. */
    val certificate: String? = null,
    /** Key of the account to sign in to again; null: a new account. */
    val accountKey: String? = null,
)

/** PKCE values of a running browser login, kept in `noBackupFilesDir` so a redirect into a new process still completes. */
class PendingLoginStore(private val file: File, private val clock: () -> Long = System::currentTimeMillis) {
    fun save(login: PendingLogin) {
        file.parentFile?.mkdirs()
        val tmp = File(file.parentFile, "${file.name}.tmp")
        tmp.writeText(SyncJson.encodeToString(PendingLogin.serializer(), login))
        if (!tmp.renameTo(file)) { file.delete(); tmp.renameTo(file) }
    }

    /** The pending login; null when none, expired (10 min) or unreadable. It stays until [consume]. */
    @Synchronized fun peek(): PendingLogin? =
        runCatching { SyncJson.decodeFromString(PendingLogin.serializer(), file.readText()) }.getOrNull()
            ?.takeIf { clock() - it.createdAt in 0..TTL_MS }

    /** The pending login, once. With [state] only that login: another one (started meanwhile) stays. */
    @Synchronized fun consume(state: String? = null): PendingLogin? {
        val login = peek()
        if (state != null && login != null && login.state != state) return null
        file.delete()
        return login
    }

    companion object { const val TTL_MS = 10 * 60_000L }
}
