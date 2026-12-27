package tech.jensk.synclet.ui.accounts

import android.util.Log
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import java.io.IOException
import kotlinx.coroutines.launch
import tech.jensk.synclet.AppGraph
import tech.jensk.synclet.R
import tech.jensk.synclet.core.account.Account
import tech.jensk.synclet.ui.TestTags
import tech.jensk.synclet.ui.components.CertificateDialog

/** [content] below a banner for as long as the server of some account shows a certificate that is not accepted. */
@Composable
fun CertificateProblemPane(graph: AppGraph, content: @Composable () -> Unit) {
    val accounts by graph.accounts.accounts.collectAsStateWithLifecycle()
    val account = accounts.firstOrNull { it.certificateProblem != null }
    var reviewKey by rememberSaveable { mutableStateOf<String?>(null) }
    Column {
        if (account != null) {
            Surface(Modifier.fillMaxWidth(), color = MaterialTheme.colorScheme.errorContainer,
                contentColor = MaterialTheme.colorScheme.onErrorContainer) {
                Row(Modifier.statusBarsPadding().padding(start = 16.dp, end = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                    Text(stringResource(R.string.certificate_banner, account.host), Modifier.weight(1f).padding(vertical = 8.dp),
                        style = MaterialTheme.typography.bodyMedium)
                    TextButton(onClick = { reviewKey = account.key }, modifier = Modifier.testTag(TestTags.CERTIFICATE_REVIEW)) {
                        Text(stringResource(R.string.certificate_review))
                    }
                }
            }
        }
        // Same position in the tree with and without the banner: the screens keep their state.
        Box(Modifier.weight(1f).then(if (account != null) Modifier.consumeWindowInsets(WindowInsets.statusBars) else Modifier)) { content() }
    }
    CertificateReview(graph, accounts.firstOrNull { it.key == reviewKey }, onClose = { reviewKey = null })
}

/** The question about the refused certificate of [account]; nothing when there is none (any more). */
@Composable
fun CertificateReview(graph: AppGraph, account: Account?, onClose: () -> Unit) {
    val reported = account?.certificateProblem ?: return
    // Stays what the user compares, even when the server shows yet another one meanwhile; accepting is then ignored
    // (AccountRepository.acceptCertificate) and the banner leads to the current one.
    val certificate = remember(account.key) { reported }
    CertificateDialog(certificate, account.pinnedCertificate, changed = true, onDecline = onClose, onAccept = {
        onClose()
        graph.scope.launch {
            try {
                graph.accounts.acceptCertificate(account.key, certificate)
            } catch (e: IOException) {
                Log.w("SyncletAccounts", "could not store the accepted certificate")      // the banner stays
            }
        }
    })
}
