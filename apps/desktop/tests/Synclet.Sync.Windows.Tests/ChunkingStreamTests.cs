namespace Synclet.Sync.Windows.Tests;

public class ChunkingStreamTests
{
    [Fact]
    public void Blocks_are_cut_at_the_chunk_size_and_progress_follows_every_write()
    {
        var blocks = new List<(long Offset, int Length)>();
        var received = new List<long>();
        var stream = new ChunkingStream(8192, 8192, 20000, (data, at) => blocks.Add((at, data.Length)), received.Add);

        stream.Write(new byte[5000]);
        stream.Write(new byte[5000]);
        stream.Write(new byte[10000]);
        stream.Complete();

        Assert.Equal([(8192L, 8192), (16384L, 8192), (24576L, 3616)], blocks);
        Assert.Equal([5000L, 10000L, 20000L], received);
        Assert.Equal(20000, stream.Transferred);
    }

    [Fact]
    public void Writing_past_the_limit_throws_and_sends_nothing_beyond_it()
    {
        var sent = 0L;
        var stream = new ChunkingStream(0, 4096, 6000, (data, _) => sent += data.Length);

        stream.Write(new byte[5000]);
        Assert.Throws<IOException>(() => stream.Write(new byte[1001]));
        stream.Complete();

        Assert.Equal(5000, sent);
    }

    [Theory]
    [InlineData(5000, 100, 10000, 4096, 4096)]
    [InlineData(0, 1, 10, 0, 10)]
    [InlineData(8000, 5000, 10000, 4096, 5904)]
    public void AlignRange_widens_to_4KB_and_stops_at_the_file_end(long offset, long length, long size, long start, long expected)
    {
        Assert.Equal((start, expected), ChunkingStream.AlignRange(offset, length, size));
    }
}
