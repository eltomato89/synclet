package tech.jensk.synclet.ui.accounts

import android.util.Log
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import tech.jensk.synclet.AppGraph
import tech.jensk.synclet.core.account.Account

class AccountsViewModel(private val graph: AppGraph) : ViewModel() {
    val accounts: StateFlow<List<Account>> = graph.accounts.accounts
    val selected: StateFlow<String?> = graph.selectedAccountKey

    private val mutableError = MutableStateFlow<Throwable?>(null)
    /** A sign-out that could not be completed (storage error), to be shown once. */
    val error: StateFlow<Throwable?> = mutableError.asStateFlow()

    fun select(key: String) { viewModelScope.launch { graph.settings.setSelectedAccount(key) } }

    /** Runs in the app scope: leaving the screen must not cut the revoke/cleanup short. */
    fun signOut(key: String) {
        graph.scope.launch {
            try {
                graph.accounts.signOut(key)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w("SyncletAccounts", "sign-out failed", e)
                mutableError.value = e
            }
        }
    }

    fun errorShown() { mutableError.value = null }
}
