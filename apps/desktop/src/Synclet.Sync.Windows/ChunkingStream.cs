namespace Synclet.Sync.Windows;

/// <summary>
/// Write-only stream that collects data into fixed-size blocks and hands each full block (and the
/// shorter last one on <see cref="Complete"/>) to a sink together with its file offset.
/// </summary>
internal sealed class ChunkingStream : Stream
{
    private const long Block = 4096;

    private readonly byte[] _buffer;
    private readonly Action<ReadOnlyMemory<byte>, long> _sink;
    private readonly Action<long>? _received;
    private readonly long _limit;
    private int _filled;
    private long _offset;
    private long _written;

    /// <param name="startOffset">File offset of the first byte.</param>
    /// <param name="chunkSize">Block size, a multiple of 4096.</param>
    /// <param name="limit">Most bytes the stream accepts; writing more throws <see cref="IOException"/>.</param>
    /// <param name="sink">Receives (data, file offset).</param>
    /// <param name="received">Called after every write with the bytes received so far (including the unsent block).</param>
    public ChunkingStream(long startOffset, int chunkSize, long limit, Action<ReadOnlyMemory<byte>, long> sink,
        Action<long>? received = null)
    {
        if (chunkSize <= 0 || chunkSize % Block != 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        _buffer = new byte[Math.Min(chunkSize, limit)]; // never more than comes: most files are far smaller than a block
        _offset = startOffset;
        _limit = limit;
        _sink = sink;
        _received = received;
    }

    /// <summary>
    /// Widens a requested range to 4 KB boundaries (the end at most the file end), as TRANSFER_DATA requires.
    /// </summary>
    public static (long Offset, long Length) AlignRange(long offset, long length, long fileSize)
    {
        var start = offset / Block * Block;
        var end = (offset + length + Block - 1) / Block * Block;
        if (end > fileSize) end = fileSize;
        if (start > end) start = end;
        return (start, end - start);
    }

    /// <summary>Bytes handed to the sink so far.</summary>
    public long Transferred => _written;

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> data)
    {
        if (Position + data.Length > _limit)
            throw new IOException($"The source sent more than the requested {_limit} bytes.");
        while (data.Length > 0)
        {
            var n = Math.Min(data.Length, _buffer.Length - _filled);
            data[..n].CopyTo(_buffer.AsSpan(_filled));
            _filled += n;
            data = data[n..];
            if (_filled == _buffer.Length) Emit();
        }
        _received?.Invoke(Position);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Write(data.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    /// <summary>Hands on the rest (the last, possibly shorter block).</summary>
    public void Complete()
    {
        if (_filled > 0) Emit();
    }

    private void Emit()
    {
        _sink(_buffer.AsMemory(0, _filled), _offset);
        _offset += _filled;
        _written += _filled;
        _filled = 0;
    }

    public override void Flush() { } // only full blocks or Complete() are transferred
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _written + _filled; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
