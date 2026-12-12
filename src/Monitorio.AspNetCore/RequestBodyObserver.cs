using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Monitorio.AspNetCore;

/// <summary>
/// Stands in for the request body while <see cref="MonitorioAspNetCoreOptions.CaptureRequestBody"/>
/// is on. Every call goes to the real body unchanged; the bytes the application reads are also
/// copied, so an error event can show them.
/// </summary>
/// <remarks>
/// The SDK never reads the body itself. A read by the SDK ahead of the endpoint would fix the
/// server's request size limit before the endpoint's own limit applies, and would make the SDK
/// the one that meets a slow or broken upload.
/// </remarks>
internal sealed class RequestBodyObserver : Stream
{
    private readonly Stream _inner;
    private readonly int _expected;
    private readonly object _lock = new();
    private byte[]? _copy;
    private int _copied;
    private bool _unusable;

    /// <param name="inner">The request body.</param>
    /// <param name="expected">The body's length in bytes, from <c>Content-Length</c>.</param>
    public RequestBodyObserver(Stream inner, int expected)
    {
        _inner = inner;
        _expected = expected;
    }

    public override bool CanRead => _inner.CanRead;

    public override bool CanSeek => _inner.CanSeek;

    public override bool CanWrite => _inner.CanWrite;

    public override bool CanTimeout => _inner.CanTimeout;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int ReadTimeout
    {
        get => _inner.ReadTimeout;
        set => _inner.ReadTimeout = value;
    }

    public override int WriteTimeout
    {
        get => _inner.WriteTimeout;
        set => _inner.WriteTimeout = value;
    }

    /// <summary>The whole body, once the application has read all of it; otherwise <c>null</c>.</summary>
    public byte[]? Snapshot()
    {
        lock (_lock)
        {
            if (_unusable || _copy is null || _copied != _expected)
            {
                return null;
            }

            return (byte[])_copy.Clone();
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var start = StartOffset();
        var read = _inner.Read(buffer, offset, count);
        Copy(buffer.AsSpan(offset, Math.Max(read, 0)), start);
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var start = StartOffset();
        var read = _inner.Read(buffer);
        Copy(buffer.Slice(0, Math.Max(read, 0)), start);
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var start = StartOffset();
        var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        Copy(buffer.AsSpan(offset, Math.Max(read, 0)), start);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var start = StartOffset();
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Copy(buffer.Span.Slice(0, Math.Max(read, 0)), start);
        return read;
    }

    public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) =>
        TaskToAsyncResult.Begin(ReadAsync(buffer, offset, count, CancellationToken.None), callback, state);

    public override int EndRead(IAsyncResult asyncResult) => TaskToAsyncResult.End<int>(asyncResult);

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    public override void SetLength(long value) => _inner.SetLength(value);

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        _inner.WriteAsync(buffer, cancellationToken);

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override ValueTask DisposeAsync() => _inner.DisposeAsync();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }
    }

    // Where the next read starts: the position of a body that can seek (it may be read twice),
    // else the end of what was read so far. -1 when the position cannot be told.
    private long StartOffset()
    {
        if (!_inner.CanSeek)
        {
            return -2;
        }

        try
        {
            return _inner.Position;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private void Copy(ReadOnlySpan<byte> bytes, long start)
    {
        if (bytes.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_unusable)
            {
                return;
            }

            var at = start == -2 ? _copied : start;
            if (at < 0 || at > _copied || at + bytes.Length > _expected)
            {
                // A gap, or more bytes than Content-Length announced: this is not the body as sent.
                _unusable = true;
                _copy = null;
                return;
            }

            _copy ??= new byte[_expected];
            bytes.CopyTo(_copy.AsSpan((int)at));
            _copied = Math.Max(_copied, (int)at + bytes.Length);
        }
    }
}
