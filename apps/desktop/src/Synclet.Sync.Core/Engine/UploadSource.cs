using System.Security.Cryptography;

namespace Synclet.Sync.Core.Engine;

/// <summary>The local file was written while an upload read it: what was read so far belongs to no single save.</summary>
internal sealed class LocalFileChangedException() : IOException("The file was changed while it was being uploaded.");

/// <summary>
/// The local file of one upload attempt, open for shared reading (other programs may write it at any time). Every read
/// checks that size and time are still those of the start, and the last bytes are only handed out when they are (and,
/// with <see cref="ExpectedSha256"/>, when the bytes read add up to that hash). A file that changed in between throws
/// <see cref="LocalFileChangedException"/> instead, so the server never gets a complete body that mixes two saves.
/// A change after the last read does no harm: what was sent is the save before it.
/// </summary>
internal sealed class UploadSource : Stream
{
    private readonly FileStream _file;
    private readonly DateTime _mtime;
    private IncrementalHash? _hash;
    private long _hashed;
    private long _position;

    /// <exception cref="IOException">The file cannot be opened.</exception>
    public UploadSource(string path)
    {
        // Shared read: editors (Office) keep the file open for writing or rename it away while we read. No buffer: a
        // second read must see the file, not the bytes of the first.
        _file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0,
        });
        Length = RandomAccess.GetLength(_file.SafeFileHandle);
        _mtime = File.GetLastWriteTimeUtc(_file.SafeFileHandle);
    }

    /// <summary>Size when the attempt started; later reads never go beyond it.</summary>
    public override long Length { get; }

    public DateTimeOffset ModifiedAt => new(_mtime, TimeSpan.Zero);

    /// <summary>SHA-256 (hex) a pass over the whole file must have; null: only size and time are checked.</summary>
    public string? ExpectedSha256 { get; set; }

    /// <summary>A read found the file changed (the exception may arrive wrapped by the HTTP client).</summary>
    public bool Changed { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _file.Position = _position = value;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        buffer = buffer[..Want(buffer.Length)];
        if (buffer.IsEmpty) return 0; // everything was handed out: a change from here on no longer matters
        var n = await _file.ReadAsync(buffer, ct).ConfigureAwait(false);
        return Checked(buffer.Span[..n]);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(Span<byte> buffer)
    {
        buffer = buffer[..Want(buffer.Length)];
        return buffer.IsEmpty ? 0 : Checked(buffer[.._file.Read(buffer)]);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    private int Want(int count) => (int)Math.Clamp(Length - _position, 0, count);

    /// <summary>After the read, before the bytes are handed out.</summary>
    private int Checked(ReadOnlySpan<byte> read)
    {
        if (read.IsEmpty || RandomAccess.GetLength(_file.SafeFileHandle) != Length
            || File.GetLastWriteTimeUtc(_file.SafeFileHandle) != _mtime)
            throw Fail();
        if (ExpectedSha256 is not null)
        {
            if (_position == 0)
            {
                _hash ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                _hash.GetHashAndReset(); // rewound: a new pass
                _hashed = 0;
            }
            if (_hash is not null && _hashed == _position)
            {
                _hash.AppendData(read);
                _hashed += read.Length;
                if (_hashed == Length
                    && !string.Equals(Convert.ToHexStringLower(_hash.GetHashAndReset()), ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw Fail();
            }
        }
        _position += read.Length;
        return read.Length;
    }

    private LocalFileChangedException Fail()
    {
        Changed = true;
        return new LocalFileChangedException();
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => Length + offset,
    };
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash?.Dispose();
            _file.Dispose();
        }
        base.Dispose(disposing);
    }
}
