package tech.jensk.synclet.core.upload

import android.util.Log
import kotlinx.coroutines.CancellationException

/** What became of a batch of sources handed to the queue. */
data class EnqueueResult<S>(val queued: Int, val failed: List<S>)

/** One at a time: a source that cannot be read (or stored) must not cost the others. */
suspend fun <S> enqueueEach(sources: List<S>, enqueue: suspend (S) -> Unit): EnqueueResult<S> {
    val failed = ArrayList<S>()
    for (source in sources) {
        try {
            enqueue(source)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            Log.w("SyncletUploads", "enqueue failed: ${e.javaClass.simpleName}")      // no name or message: may name private files
            failed += source
        }
    }
    return EnqueueResult(sources.size - failed.size, failed)
}
