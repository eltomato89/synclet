package tech.jensk.synclet.ui.components

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import java.text.DateFormat
import java.util.Date
import okhttp3.HttpUrl
import tech.jensk.synclet.R
import tech.jensk.synclet.core.tls.CertificateProblem
import tech.jensk.synclet.core.tls.ServerCertificate
import tech.jensk.synclet.ui.TestTags

/**
 * Asks about a certificate the system does not trust. Cancel is the prominent button, and leaving the dialog in any
 * other way declines too. [changed]: the account worked with another certificate before ([previous] when it was accepted).
 */
@Composable
fun CertificateDialog(certificate: ServerCertificate, previous: String?, changed: Boolean, onAccept: () -> Unit, onDecline: () -> Unit) {
    val port = if (certificate.port == HttpUrl.defaultPort("https")) "" else ":${certificate.port}"
    val isChange = changed || previous != null
    AlertDialog(
        onDismissRequest = onDecline,
        title = { Text(stringResource(if (isChange) R.string.certificate_changed_title else R.string.certificate_title)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Text(stringResource(R.string.certificate_host, "${certificate.host}$port"))
                Text(certificate.problems.map { stringResource(problemText(it)) }.joinToString("\n"))
                if (previous != null) Fingerprint(R.string.certificate_previous, previous)
                Fingerprint(if (isChange) R.string.certificate_new else R.string.certificate_fingerprint, certificate.sha256)
                Text(stringResource(R.string.certificate_valid_until, DateFormat.getDateInstance().format(Date(certificate.validUntil))))
                Text(stringResource(R.string.certificate_compare))
                if (isChange) Text(stringResource(R.string.certificate_changed_hint))
                if (!changed) Text(stringResource(R.string.certificate_browser_hint))
            }
        },
        confirmButton = { Button(onClick = onDecline) { Text(stringResource(R.string.action_cancel)) } },
        dismissButton = {
            TextButton(onClick = onAccept, modifier = Modifier.testTag(TestTags.CERTIFICATE_ACCEPT)) {
                Text(stringResource(R.string.certificate_accept), color = MaterialTheme.colorScheme.error)
            }
        },
    )
}

@Composable
private fun Fingerprint(label: Int, sha256: String) {
    Column {
        Text(stringResource(label), style = MaterialTheme.typography.labelMedium)
        SelectionContainer {
            Text(ServerCertificate.display(sha256), fontFamily = FontFamily.Monospace, style = MaterialTheme.typography.bodySmall)
        }
    }
}

private fun problemText(problem: CertificateProblem): Int = when (problem) {
    CertificateProblem.SELF_SIGNED -> R.string.certificate_self_signed
    CertificateProblem.UNKNOWN_ISSUER -> R.string.certificate_unknown_issuer
    CertificateProblem.WRONG_NAME -> R.string.certificate_wrong_name
    CertificateProblem.EXPIRED -> R.string.certificate_expired
    CertificateProblem.NOT_YET_VALID -> R.string.certificate_not_yet_valid
}
