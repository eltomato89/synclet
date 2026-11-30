namespace Synclet.Sync.Core.Api;

/// <summary>How a connection attempt of the event stream ended, as far as the backoff cares.</summary>
/// <param name="Slow">Back off to the maximum right away: 404, 429, a response that is not an event stream,
/// an over-long line, <c>bye too_many_streams</c> (SYNC_API §5a).</param>
/// <param name="OpenFor">How long the stream was open; null when it never opened.</param>
/// <param name="RetryAfter">The server's <c>Retry-After</c>; a lower bound that may exceed the maximum.</param>
/// <param name="ServerRetry">The stream's <c>retry:</c> field; a lower bound, capped at the maximum.</param>
public readonly record struct ReconnectOutcome(
    bool Slow = false, TimeSpan? OpenFor = null, TimeSpan? RetryAfter = null, TimeSpan? ServerRetry = null);

/// <summary>
/// Reconnect delays of the event stream: 1 s, doubled per failed attempt up to 60 s, ±20 % jitter (never above
/// the maximum); a stream that stayed open for 60 s resets the sequence. Holds only the attempt counter; the
/// jitter comes from the injected <see cref="Random"/>, waiting is the caller's business.
/// </summary>
public sealed class ReconnectPolicy(Random? random = null)
{
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan HealthyAfter = TimeSpan.FromSeconds(60);
    /// <summary>Upper bound of a honoured <c>Retry-After</c>, so an absurd value cannot break the delay.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);
    public const double Jitter = 0.2;

    private const int MaxExponent = 16;

    private readonly Random _random = random ?? Random.Shared;
    private int _attempt;

    /// <summary>The delay before the next attempt.</summary>
    public TimeSpan Next(ReconnectOutcome outcome)
    {
        if (outcome.OpenFor is { } open && open >= HealthyAfter) _attempt = 0;

        TimeSpan delay;
        if (outcome.Slow)
        {
            delay = Jittered(MaxDelay);
            _attempt = Math.Max(_attempt, MaxExponent);
        }
        else
        {
            var exponent = Math.Min(_attempt, MaxExponent);
            delay = Jittered(TimeSpan.FromTicks(Math.Min(MaxDelay.Ticks, InitialDelay.Ticks << exponent)));
            _attempt = Math.Min(_attempt + 1, MaxExponent);
        }

        if (outcome.RetryAfter is { } retryAfter)
        {
            if (retryAfter > MaxRetryAfter) retryAfter = MaxRetryAfter;
            if (retryAfter > delay) delay = retryAfter;
        }
        if (outcome.ServerRetry is { } retry)
        {
            var bound = retry < MaxDelay ? retry : MaxDelay;
            if (bound > delay) delay = bound;
        }
        return delay;
    }

    private TimeSpan Jittered(TimeSpan baseDelay)
    {
        var factor = 1 - Jitter + 2 * Jitter * _random.NextDouble();
        var value = TimeSpan.FromTicks((long)(baseDelay.Ticks * factor));
        return value < MaxDelay ? value : MaxDelay;
    }
}
