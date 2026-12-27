package tech.jensk.synclet.login

import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.viewModels
import androidx.browser.customtabs.CustomTabsIntent
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.viewmodel.initializer
import androidx.lifecycle.viewmodel.viewModelFactory
import java.io.File
import okhttp3.HttpUrl
import tech.jensk.synclet.BuildConfig
import tech.jensk.synclet.MainActivity
import tech.jensk.synclet.SyncletApp
import tech.jensk.synclet.core.auth.BrowserLogin
import tech.jensk.synclet.core.auth.ServerCheck
import tech.jensk.synclet.ui.theme.SyncletTheme

/** Server entry, Custom Tab sign-in and the synclet://oauth redirect (also into a freshly started process). */
class LoginActivity : ComponentActivity() {
    private var prefill by mutableStateOf<String?>(null)
    private var hint by mutableStateOf<String?>(null)
    private var accountKey by mutableStateOf<String?>(null)
    private val graph get() = (application as SyncletApp).graph
    private val vm: LoginViewModel by viewModels {
        viewModelFactory {
            initializer {
                LoginViewModel(ServerCheck(graph.clients), BrowserLogin(graph.clients), graph.accounts,
                    PendingLoginStore(File(noBackupFilesDir, "pending-login.json")), allowHttp = BuildConfig.DEBUG,
                    ready = { graph.awaitReady() }, workScope = graph.scope)
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        // A recreated activity (rotation, process restore) must not hand the same redirect in a second time.
        if (savedInstanceState == null) handle(intent)
        takeExtras(intent)
        setContent {
            SyncletTheme {
                LoginScreen(vm, prefillServer = prefill, loginHint = hint, accountKey = accountKey, onOpenBrowser = ::openBrowser, onDone = { moved ->
                    startActivity(Intent(this, MainActivity::class.java).addFlags(
                        // Screens that are still open talk to the old address.
                        if (moved) Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TASK
                        else Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP))
                    finish()
                })
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        // singleTask: a redirect, or a new "sign in (again)" request for another account/server.
        if (!handle(intent)) { setIntent(intent); takeExtras(intent) }
    }

    /** True when [intent] was the browser redirect. */
    private fun handle(intent: Intent?): Boolean {
        val data = intent?.data ?: return false
        if (data.scheme != "synclet" || data.host != "oauth") return false
        vm.complete(data.toString())
        return true
    }

    private fun takeExtras(intent: Intent) {
        if (!takesExtras(intent.component?.className)) return
        if (intent.data != null) return          // the redirect carries no extras; keep what the screen shows
        prefill = intent.getStringExtra(EXTRA_SERVER)
        hint = intent.getStringExtra(EXTRA_LOGIN_HINT)
        accountKey = intent.getStringExtra(EXTRA_ACCOUNT)
    }

    private fun openBrowser(url: HttpUrl) {
        val uri = Uri.parse(url.toString())
        try {
            CustomTabsIntent.Builder().setShowTitle(true).build().launchUrl(this, uri)
        } catch (e: ActivityNotFoundException) {
            try { startActivity(Intent(Intent.ACTION_VIEW, uri)) } catch (e2: ActivityNotFoundException) { vm.reportNoBrowser() }
        }
    }

    companion object {
        const val EXTRA_SERVER = "server"
        const val EXTRA_LOGIN_HINT = "loginHint"
        /** Key of the account to sign in to again. */
        const val EXTRA_ACCOUNT = "account"

        /**
         * Only Synclet itself can start this (not exported) component; other apps and the browser get in
         * through the exported alias `LoginRedirect` and must not choose the server shown on the screen.
         */
        fun takesExtras(component: String?): Boolean = component == LoginActivity::class.java.name
    }
}
