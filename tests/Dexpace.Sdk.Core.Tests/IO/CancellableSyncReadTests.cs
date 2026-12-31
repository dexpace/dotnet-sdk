// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Buffers;
using Dexpace.Sdk.Core.Http.Common;
using Dexpace.Sdk.Core.Http.Response;
using Dexpace.Sdk.Core.IO;
using Dexpace.Sdk.Core.Serialization;
using Dexpace.Sdk.TestSupport.Serialization;
using Xunit;

namespace Dexpace.Sdk.Core.Tests.IO;

/// <summary>
/// Issue #148 (TRANSPORT-7, IO-40): every synchronous body reader in Core passes its <see cref="CancellationToken"/>
/// into <see cref="ICancellableReadStream.Read(Span{byte}, CancellationToken)"/> so a blocked synchronous read cancels
/// promptly with <see cref="OperationCanceledException"/> carrying the caller's token.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CancellableSyncReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StreamCopy_CopyToEnd_cancels_a_blocked_ICancellableReadStream()
    {
        using var source = new BlockingCancellableStream("abc"u8.ToArray());
        using var destination = new MemoryStream();
        using var cts = new CancellationTokenSource();

        var task = RunOnThread(() => StreamCopy.CopyToEnd(source, destination, cts.Token));
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Equal("abc"u8.ToArray(), destination.ToArray());
    }

    [Fact]
    public async Task StreamCopy_CopyExactly_cancels_a_blocked_ICancellableReadStream()
    {
        using var source = new BlockingCancellableStream("abc"u8.ToArray());
        using var destination = new MemoryStream();
        using var cts = new CancellationTokenSource();

        var task = RunOnThread(() =>
        {
            StreamCopy.CopyExactly(source, destination, 10, cts.Token);
            return 0;
        });
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Equal("abc"u8.ToArray(), destination.ToArray());
    }

    [Fact]
    public async Task StreamCopy_DrainUpTo_cancels_a_blocked_ICancellableReadStream_and_keeps_read_bytes()
    {
        using var source = new BlockingCancellableStream("abc"u8.ToArray());
        var writer = new ArrayBufferWriter<byte>();
        using var cts = new CancellationTokenSource();

        var task = RunOnThread(() => StreamCopy.DrainUpTo(source, writer, 100, cts.Token));
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Equal("abc"u8.ToArray(), writer.WrittenSpan.ToArray());
    }

    [Fact]
    public async Task StreamCopy_ReadChunk_translates_IOException_to_OperationCanceledException_when_token_is_cancelled()
    {
        using var source = new BlockingCancellableStream("ab"u8.ToArray(), throwIoOnCancel: true);
        var writer = new ArrayBufferWriter<byte>();
        using var cts = new CancellationTokenSource();

        var task = RunOnThread(() => StreamCopy.DrainUpTo(source, writer, 100, cts.Token));
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
    }

    [Fact]
    public async Task BodyMaterializer_ReadAll_cancels_during_the_one_byte_overflow_probe()
    {
        // Emits exactly 'limit' bytes (5), then blocks on the 1-byte overflow probe read (BodyMaterializer.cs).
        using var source = new BlockingCancellableStream("12345"u8.ToArray());
        using var cts = new CancellationTokenSource();

        var task = RunOnThread(() => BodyMaterializer.ReadAll(source, declaredLength: -1, limit: 5, cts.Token));
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("string")]
    public async Task ResponseBody_sync_convenience_readers_cancel_blocked_stream_and_dispose_body(string kind)
    {
        var source = new BlockingCancellableStream("hello"u8.ToArray());
        using var body = ResponseBody.FromStream(source, CommonMediaTypes.TextPlain, contentLength: 100);
        using var cts = new CancellationTokenSource();

        var task = RunOnThread<object>(() => kind == "bytes" ? body.ReadAsBytes(cts.Token) : body.ReadAsString(cts.Token));
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Equal(1, source.DisposeCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ResponseBody_ReadValue_cancels_blocked_sync_read_on_first_byte_and_tail_and_disposes_body(
        bool blockOnFirstByte,
        bool allowDefault)
    {
        var prefix = blockOnFirstByte ? [] : "ok:he"u8.ToArray();
        var source = new BlockingCancellableStream(prefix);
        using var body = ResponseBody.FromStream(source, CommonMediaTypes.ApplicationJsonUtf8, contentLength: 100);
        var serde = new Utf8LiteralSerde();
        using var cts = new CancellationTokenSource();

        var task = RunOnThread<string?>(() => allowDefault
            ? body.ReadValueOrDefault<string>(serde, cts.Token)
            : body.ReadValue<string>(serde, cts.Token));
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Throws<Dexpace.Sdk.Core.Errors.StreamClosedException>(() => body.OpenRead(Ct));
        Assert.True(source.DisposeCount >= 1);
    }

    [Fact]
    public async Task PrefixedReadStream_serves_prefix_then_cancels_blocked_tail_via_ICancellableReadStream()
    {
        using var tail = new BlockingCancellableStream([]);
        var closed = 0;
        using var prefixed = new PrefixedReadStream(
            prefix: "pre"u8.ToArray(),
            prefixLength: 3,
            staged: "st"u8.ToArray(),
            tail: tail,
            closeDelegate: () => Interlocked.Increment(ref closed),
            closeDelegateAsync: () =>
            {
                Interlocked.Increment(ref closed);
                return ValueTask.CompletedTask;
            });

        var buf = new byte[10];
        Assert.Equal(3, prefixed.Read(buf.AsSpan(), Ct));
        Assert.Equal("pre"u8.ToArray(), buf[..3]);
        Assert.Equal(2, prefixed.Read(buf.AsSpan(), Ct));
        Assert.Equal("st"u8.ToArray(), buf[..2]);

        using var cts = new CancellationTokenSource();
        var task = RunOnThread(() => prefixed.Read(buf.AsSpan(), cts.Token));
        await tail.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Equal(0, closed);
    }

    [Fact]
    public async Task LoggingResponseBody_sync_drain_cancels_blocked_inner_stream()
    {
        var source = new BlockingCancellableStream("abc"u8.ToArray());
        using var inner = ResponseBody.FromStream(source, CommonMediaTypes.TextPlain, contentLength: 100);
        using var logging = new LoggingResponseBody(inner, captureCap: 64);
        using var cts = new CancellationTokenSource();

        var task = RunOnThread(() => logging.OpenRead(cts.Token));
        await source.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await cts.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.True(cts.Token.IsCancellationRequested);
        Assert.IsAssignableFrom<OperationCanceledException>(logging.DrainFailure);
    }

    private static Task<T> RunOnThread<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(work());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class BlockingCancellableStream(byte[] prefix, bool throwIoOnCancel = false)
        : Stream, ICancellableReadStream
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;
        private int _disposeCount;

        internal Task BlockedInRead => _blocked.Task;

        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count), CancellationToken.None);

        public override int Read(Span<byte> buffer) => Read(buffer, CancellationToken.None);

        public int Read(Span<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position < prefix.Length)
            {
                var n = Math.Min(buffer.Length, prefix.Length - _position);
                prefix.AsSpan(_position, n).CopyTo(buffer);
                _position += n;
                return n;
            }

            _blocked.TrySetResult();
            using var gate = new ManualResetEventSlim(false);
            try
            {
                gate.Wait(cancellationToken);
            }
            catch (OperationCanceledException) when (throwIoOnCancel)
            {
                throw new IOException("aborted");
            }

            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref _disposeCount);
            }

            base.Dispose(disposing);
        }
    }
}
