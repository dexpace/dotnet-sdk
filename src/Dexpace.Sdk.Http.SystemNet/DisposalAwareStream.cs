// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Response;

namespace Dexpace.Sdk.Http.SystemNet;

/// <summary>
/// A read-through wrapper over an <see cref="HttpContent"/> read stream that reports its own disposal the way every other
/// body's stream does: once disposed, a read throws <see cref="ObjectDisposedException"/> and <see cref="CanRead"/> is
/// <see langword="false"/> (BODY-14, HTTP-41; design section 10 entry 6). When supplied with <paramref name="onDisposing"/>,
/// asynchronous reads observe that token as well so disposing the owning response body cancels an active read before the
/// underlying <see cref="HttpResponseMessage"/> is disposed (<c>TRANSPORT-25</c>, <c>TRANSPORT-7</c>, #181). Also
/// implements <see cref="ICancellableReadStream"/> so synchronous reads honour cancellation over HTTP/1.x (via
/// <see cref="SyncReadCancellation"/> into <see cref="FirstResponseByteStream"/>) and HTTP/2+ (via disposing the
/// per-stream content stream to send <c>RST_STREAM</c>) (#148, #185).
/// </summary>
/// <remarks>
/// The stream <c>SocketsHttpHandler</c> hands out for a response returns 0 from a read after it was disposed, which is a
/// clean end of stream to every consumer. A body returns the same stream on a second open, so a second consumer (a second
/// <c>HttpResponseException.GetError</c>, a convenience read after a manual one) is handed a stream the first consumer
/// disposed, and without this wrapper it read an empty payload instead of failing. It forwards every member, including the
/// bulk copies, so the inner stream's own fast paths are kept, and it adds one volatile read per call.
/// </remarks>
/// <param name="inner">The content stream; disposed with this one.</param>
/// <param name="isHttp2OrHigher"><see langword="true"/> when the response protocol is HTTP/2 or higher.</param>
/// <param name="onDisposing">Optional token cancelled when the owning body is disposed.</param>
internal sealed class DisposalAwareStream(
    Stream inner,
    bool isHttp2OrHigher,
    CancellationToken onDisposing = default) : Stream, ICancellableReadStream
{
    private int _disposed;
    private TokenBox? _openToken;

    internal DisposalAwareStream(Stream inner, CancellationToken onDisposing = default)
        : this(inner, isHttp2OrHigher: false, onDisposing)
    {
    }

    public override bool CanRead => IsLive && inner.CanRead;

    public override bool CanSeek => IsLive && inner.CanSeek;

    public override bool CanWrite => IsLive && inner.CanWrite;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return inner.Length;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return inner.Position;
        }

        set
        {
            ThrowIfDisposed();
            inner.Position = value;
        }
    }

    private bool IsLive => Volatile.Read(ref _disposed) == 0;

    /// <summary>
    /// Binds an open-time <see cref="CancellationToken"/> supplied to <see cref="ResponseBody.OpenRead(CancellationToken)"/>
    /// so plain <see cref="Stream.Read(Span{byte})"/> / <see cref="Stream.Read(byte[], int, int)"/> calls (including
    /// <c>ServerSentEventStream.AsEnumerable()</c>) also honour it when no outer <see cref="SyncReadCancellation"/> scope
    /// is active.
    /// </summary>
    internal void BindOpenToken(CancellationToken cancellationToken)
    {
        if (cancellationToken.CanBeCanceled)
        {
            Volatile.Write(ref _openToken, new TokenBox(cancellationToken));
        }
    }

    public int Read(Span<byte> buffer, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return inner.Read(buffer);
        }

        return isHttp2OrHigher
            ? ReadHttp2Cancellable(buffer, cancellationToken)
            : ReadHttp1Cancellable(buffer, cancellationToken);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ThrowIfDisposed();
        if (!SyncReadCancellation.Current.CanBeCanceled && Volatile.Read(ref _openToken) is { Token.CanBeCanceled: true } box)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count), box.Token);
        }

        return inner.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        if (!SyncReadCancellation.Current.CanBeCanceled && Volatile.Read(ref _openToken) is { Token.CanBeCanceled: true } box)
        {
            return Read(buffer, box.Token);
        }

        return inner.Read(buffer);
    }

    public override int ReadByte()
    {
        ThrowIfDisposed();
        if (!SyncReadCancellation.Current.CanBeCanceled && Volatile.Read(ref _openToken) is { Token.CanBeCanceled: true } box)
        {
            Span<byte> one = stackalloc byte[1];
            return Read(one, box.Token) == 0 ? -1 : one[0];
        }

        return inner.ReadByte();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!onDisposing.CanBeCanceled)
        {
            return inner.ReadAsync(buffer, offset, count, cancellationToken);
        }

        ValidateBufferArguments(buffer, offset, count);
        if (!cancellationToken.CanBeCanceled)
        {
            return inner.ReadAsync(buffer, offset, count, onDisposing);
        }

        return ReadLinkedAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!onDisposing.CanBeCanceled)
        {
            return inner.ReadAsync(buffer, cancellationToken);
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return inner.ReadAsync(buffer, onDisposing);
        }

        return ReadLinkedAsync(buffer, cancellationToken);
    }

    public override void CopyTo(Stream destination, int bufferSize)
    {
        ThrowIfDisposed();
        inner.CopyTo(destination, bufferSize);
    }

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!onDisposing.CanBeCanceled)
        {
            return inner.CopyToAsync(destination, bufferSize, cancellationToken);
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return inner.CopyToAsync(destination, bufferSize, onDisposing);
        }

        return CopyToLinkedAsync(destination, bufferSize, cancellationToken);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ThrowIfDisposed();
        inner.Write(buffer, offset, count);
    }

    public override void Flush()
    {
        ThrowIfDisposed();
        inner.Flush();
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return inner.FlushAsync(cancellationToken);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        return inner.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
        ThrowIfDisposed();
        inner.SetLength(value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await inner.DisposeAsync().ConfigureAwait(false);
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<int> ReadLinkedAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, onDisposing);
        try
        {
            return await inner.ReadAsync(buffer.AsMemory(offset, count), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            throw CallerCancelled(ex, cancellationToken);
        }
    }

    private async ValueTask<int> ReadLinkedAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, onDisposing);
        try
        {
            return await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            throw CallerCancelled(ex, cancellationToken);
        }
    }

    private async Task CopyToLinkedAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, onDisposing);
        try
        {
            await inner.CopyToAsync(destination, bufferSize, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            throw CallerCancelled(ex, cancellationToken);
        }
    }

    private static OperationCanceledException CallerCancelled(OperationCanceledException native, CancellationToken caller)
    {
        var cancelled = new OperationCanceledException(native.Message, caller);
        ExceptionTrail.AddSuppressed(cancelled, native);
        return cancelled;
    }

    private int ReadHttp1Cancellable(Span<byte> buffer, CancellationToken cancellationToken)
    {
        // Never dispose inner or _message on HTTP/1.x here: over a borrowed client or caller handler without
        // FirstResponseByteStream that would reintroduce drain-on-dispose connection corruption (#181).
        using var scope = SyncReadCancellation.Enter(cancellationToken);
        try
        {
            return inner.Read(buffer);
        }
        catch (Exception ex) when (!ExceptionFacts.IsFatal(ex) && cancellationToken.IsCancellationRequested)
        {
            if (ex is OperationCanceledException oce && oce.CancellationToken == cancellationToken)
            {
                throw;
            }

            throw new OperationCanceledException("The synchronous read was cancelled.", ex, cancellationToken);
        }
    }

    private int ReadHttp2Cancellable(Span<byte> buffer, CancellationToken cancellationToken)
    {
        // On HTTP/2+, disposing the per-stream content stream sends RST_STREAM, unblocks immediately, and keeps the
        // multiplexed connection reusable.
        int read;
        try
        {
            var registration = cancellationToken.Register(static state => DisposeStreamQuietly((Stream)state!), inner);
            try
            {
                read = inner.Read(buffer);
            }
            finally
            {
                registration.Dispose();
            }
        }
        catch (Exception ex) when (!ExceptionFacts.IsFatal(ex) && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The synchronous read was cancelled.", ex, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return read;
    }

    private static void DisposeStreamQuietly(Stream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception ex) when (!ExceptionFacts.IsFatal(ex))
        {
            // A disposal failure while cancelling must not escape CancellationTokenSource.Cancel().
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(!IsLive, this);

    private sealed class TokenBox(CancellationToken token)
    {
        internal CancellationToken Token { get; } = token;
    }
}
