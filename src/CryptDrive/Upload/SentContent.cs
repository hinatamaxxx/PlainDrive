using System.Security.Cryptography;

namespace CryptDrive.Upload;

/// <summary>
/// A stream read for sending that computes the SHA-256 and byte count of the exact bytes read through it in 1 pass
/// (contracts D and E).
/// </summary>
internal sealed class HashingReadStream(Stream inner, Action<byte[], long>? onClosed = null) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private byte[]? _final;

    /// <summary>The underlying stream wrapped by this hashing stream.</summary>
    internal Stream Inner => inner;

    /// <summary>The bytes read so far.</summary>
    public long Count { get; private set; }

    /// <summary>The SHA-256 of the bytes read so far (kept once the stream is closed).</summary>
    public byte[] Sha256 => _final ?? _hash.GetCurrentHash();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Took(buffer.AsSpan(offset, read));
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Took(buffer[..read]);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Took(buffer.Span[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private void Took(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        _hash.AppendData(bytes);
        Count += bytes.Length;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && _final is null)
        {
            _final = _hash.GetCurrentHash();
            onClosed?.Invoke(_final, Count);
            inner.Dispose();
            _hash.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_final is null)
        {
            _final = _hash.GetCurrentHash();
            onClosed?.Invoke(_final, Count);
            await inner.DisposeAsync().ConfigureAwait(false);
            _hash.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}

/// <summary>A cut-upload source whose opening is read through <see cref="HashingReadStream"/> (1 pass, zero double wrapping).</summary>
internal sealed class HashingSource(Explorer.ITransferSource inner) : Explorer.ITransferSource
{
    private (byte[] Sha256, long Count)? _sent;
    private HashingReadStream? _last;

    public string Name => inner.Name;
    public bool IsDirectory => inner.IsDirectory;
    public long Length => inner.Length;
    public DateTime? ModifiedUtc => inner.ModifiedUtc;
    public string? LocalPath => inner.LocalPath;
    public Explorer.OpenedSource? Opened => inner.Opened;

    public async Task<Stream> OpenReadAsync(CancellationToken cancellationToken)
    {
        _sent = null;
        HashingReadStream? stream = null;
        stream = new HashingReadStream(await inner.OpenReadAsync(cancellationToken).ConfigureAwait(false),
            (sha, count) => { if (ReferenceEquals(stream, _last)) _sent = (sha, count); });
        _last = stream;
        return stream;
    }

    public Task<IReadOnlyList<Explorer.ITransferSource>> ChildrenAsync(CancellationToken cancellationToken) => inner.ChildrenAsync(cancellationToken);

    /// <summary>The SHA-256 and length of what the last opening read, once it was closed (the upload ended); null before.</summary>
    public (byte[] Sha256, long Count)? Sent => _sent;
}
