namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Bounded stream that limits reads to <paramref name="length"/> bytes and reports
/// each successful read to <paramref name="onBytesRead"/> for live progress tracking.
/// </summary>
internal sealed class ProgressStream(Stream inner, long length, Action<int>? onBytesRead = null) : Stream
{
    private readonly long _length    = length;
    private long          _remaining = length;

    public override bool CanRead  => true;
    public override bool CanSeek  => false;
    public override bool CanWrite => false;
    public override long Length   => _length;
    public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_remaining <= 0) return 0;
        var toRead    = (int)Math.Min(count, _remaining);
        var bytesRead = inner.Read(buffer, offset, toRead);
        if (bytesRead > 0) { _remaining -= bytesRead; onBytesRead?.Invoke(bytesRead); }
        return bytesRead;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        if (_remaining <= 0) return 0;
        var toRead    = (int)Math.Min(count, _remaining);
        var bytesRead = await inner.ReadAsync(buffer, offset, toRead, ct);
        if (bytesRead > 0) { _remaining -= bytesRead; onBytesRead?.Invoke(bytesRead); }
        return bytesRead;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_remaining <= 0) return 0;
        var toRead    = (int)Math.Min(buffer.Length, _remaining);
        var bytesRead = await inner.ReadAsync(buffer[..toRead], ct);
        if (bytesRead > 0) { _remaining -= bytesRead; onBytesRead?.Invoke(bytesRead); }
        return bytesRead;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
