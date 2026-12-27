using Microsoft.Extensions.Time.Testing;

namespace Synclet.Sync.Placeholders.Tests;

public sealed class DownloadRetriesTests : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _requests = [];
    private readonly HashSet<string> _unwanted = [];
    private readonly DownloadRetries _retries;

    public DownloadRetriesTests() => _retries = new DownloadRetries(id =>
    {
        if (_unwanted.Contains(id)) return false;
        _requests.Add(id);
        return true;
    }, _time);

    public void Dispose() => _retries.Dispose();

    [Fact]
    public void Failed_download_is_asked_for_again_with_growing_delays_until_it_succeeds()
    {
        Assert.True(_retries.Failed("f1"));
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(_requests);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["f1"], _requests);
        _time.Advance(TimeSpan.FromHours(1)); // under way: not asked for twice
        Assert.Single(_requests);

        Assert.False(_retries.Failed("f1")); // reported already
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Single(_requests);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, _requests.Count);

        for (var i = 0; i < 10; i++)
        {
            _retries.Failed("f1");
            _time.Advance(DownloadRetries.MaxDelay);
            Assert.Equal(3 + i, _requests.Count); // never given up
        }
        Assert.True(_retries.Succeeded("f1"));
        Assert.False(_retries.Succeeded("f1"));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(12, _requests.Count);
        Assert.True(_retries.Failed("f1")); // a new failure is told again
    }

    [Fact]
    public void Reconnect_asks_for_all_at_once_and_forgets_what_is_not_wanted_any_more()
    {
        _retries.Failed("f1");
        _retries.Failed("f2");
        _unwanted.Add("f2");

        _retries.RetryNow();

        Assert.Equal(["f1"], _requests);
        _unwanted.Clear();
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(["f1"], _requests);
    }
}
