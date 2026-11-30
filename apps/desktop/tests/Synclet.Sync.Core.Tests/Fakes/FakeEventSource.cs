using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>
/// An <see cref="IEventSource"/> fed by the test. <see cref="PushAsync"/> returns once the consumer asks for the
/// following event, i.e. after it handled the pushed one synchronously.
/// </summary>
public sealed class FakeEventSource : IEventSource
{
    private readonly Channel<object> _events = Channel.CreateUnbounded<object>();
    private readonly SemaphoreSlim _consumed = new(0);
    private readonly TaskCompletionSource<CancellationToken> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The token of the running sequence (set once the consumer started it).</summary>
    public Task<CancellationToken> Started => _started.Task;

    public async IAsyncEnumerable<SyncEvent> RunAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        _started.TrySetResult(ct);
        var first = true;
        while (true)
        {
            if (!first) _consumed.Release();
            first = false;
            object next;
            try
            {
                next = await _events.Reader.ReadAsync(ct);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            if (next is Exception e) throw e;
            yield return (SyncEvent)next;
        }
    }

    public Task PushAsync(SyncEvent e) => PushRawAsync(e);

    /// <summary>The sequence throws <paramref name="e"/>.</summary>
    public void Fail(Exception e) => _events.Writer.TryWrite(e);

    private async Task PushRawAsync(object item)
    {
        _events.Writer.TryWrite(item);
        if (!await _consumed.WaitAsync(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("The event was not consumed.");
    }
}
