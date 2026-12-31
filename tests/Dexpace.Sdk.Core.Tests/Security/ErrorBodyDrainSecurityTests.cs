// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Text;
using Dexpace.Sdk.Core.Configuration;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Common;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Http.Response;
using Dexpace.Sdk.Core.Recovery;
using Dexpace.Sdk.Core.Resilience;
using Dexpace.Sdk.TestSupport.Transports;
using Microsoft.Extensions.Time.Testing;
using Xunit;

#pragma warning disable CA2000 // Responses created for ErrorBodyBuffer are owned and disposed by the capture under test.

namespace Dexpace.Sdk.Core.Tests.Security;

/// <summary>
/// Issue #185 (BODY-30, RECOV-16): deterministic <see cref="FakeTimeProvider"/> tests proving that
/// <see cref="ErrorBodyBuffer"/> bounds both stalled and trickling error bodies with an absolute deadline, preserves
/// partial bytes read so far and disposes the original response on the calling flow (never from a timer callback),
/// turns caller cancellation into <see cref="OperationCanceledException"/> carrying the caller's token, and still
/// propagates a genuine <see cref="IOException"/>.
/// </summary>
[Trait("Category", "Security")]
public sealed class ErrorBodyDrainSecurityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stalled_error_body_hits_absolute_drain_limit_keeps_partial_bytes_and_disposes_on_calling_flow(bool async)
    {
        var innerClock = new FakeTimeProvider();
        var clock = new CallbackTrackingTimeProvider(innerClock);
        var stream = new StallingCancellableStream("partial"u8.ToArray(), throwIoOnCancel: false);
        var body = new TrackingStreamBody(stream, clock);
        var response = TestResponses.Create(Status.ServiceUnavailable, body: body);

        var captureTask = RunCaptureAsync(response, async, clock, TimeSpan.FromSeconds(5), CancellationToken.None);
        await stream.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Just before the deadline, the drain is still waiting.
        innerClock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.False(captureTask.IsCompleted);

        // Crossing the absolute deadline ends the drain and returns the partial bytes.
        innerClock.Advance(TimeSpan.FromMilliseconds(1));
        using var buffered = await captureTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal("partial", await buffered.Body.ReadAsStringAsync(Ct));
        Assert.Equal(1, body.DisposeCount);
        Assert.True(clock.CallbacksExecuted > 0);
        Assert.False(body.DisposedOnTimerCallback, "Original response must be disposed on the calling flow, never from a timer callback (#181).");

        var mapped = ErrorMapping.ToException(buffered);
        Assert.Equal(503, mapped.Status.Code);
        Assert.Equal("partial", await mapped.Response.Body.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stalled_error_body_throwing_IOException_when_drain_limit_fires_still_keeps_partial_bytes(bool async)
    {
        var clock = new FakeTimeProvider();
        var stream = new StallingCancellableStream("hello"u8.ToArray(), throwIoOnCancel: true);
        var body = new TrackingStreamBody(stream);
        var response = TestResponses.Create(Status.ServiceUnavailable, body: body);

        var captureTask = RunCaptureAsync(response, async, clock, TimeSpan.FromSeconds(5), CancellationToken.None);
        await stream.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        clock.Advance(TimeSpan.FromSeconds(5));
        using var buffered = await captureTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal("hello", await buffered.Body.ReadAsStringAsync(Ct));
        Assert.Equal(1, body.DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Trickling_error_body_hits_absolute_drain_limit_without_resetting_per_chunk(bool async)
    {
        var clock = new FakeTimeProvider();
        // Advances fake time by 200 ms per byte; over 100 bytes that would run 20 s if an idle timeout reset per chunk.
        // Under a 1 s absolute limit, the 6th read hits t = 1000 ms and ends the drain keeping the 5 bytes already read.
        var stream = new TricklingCancellableStream(clock, totalBytes: 100, interval: TimeSpan.FromMilliseconds(200));
        var body = new TrackingStreamBody(stream);
        var response = TestResponses.Create(Status.ServiceUnavailable, body: body);

        using var buffered = await RunCaptureAsync(response, async, clock, TimeSpan.FromSeconds(1), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var bytes = await buffered.Body.ReadAsBytesAsync(Ct);

        Assert.Equal("xxxxx", Encoding.ASCII.GetString(bytes));
        Assert.Equal(1, body.DisposeCount);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Caller_cancellation_replaces_http_error_with_OperationCanceledException_carrying_callers_token(
        bool async,
        bool throwIoOnCancel)
    {
        var clock = new FakeTimeProvider();
        var stream = new StallingCancellableStream("partial"u8.ToArray(), throwIoOnCancel);
        var body = new TrackingStreamBody(stream);
        var response = TestResponses.Create(Status.ServiceUnavailable, body: body);
        using var caller = new CancellationTokenSource();

        var captureTask = RunCaptureAsync(response, async, clock, TimeSpan.FromSeconds(5), caller.Token);
        await stream.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await caller.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => captureTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Equal(1, body.DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Genuine_IOException_when_neither_token_cancelled_propagates_unchanged(bool async)
    {
        var clock = new FakeTimeProvider();
        var boom = new IOException("genuine read failure");
        var stream = new FailingAfterPrefixStream("abc"u8.ToArray(), boom);
        var body = new TrackingStreamBody(stream);
        var response = TestResponses.Create(Status.ServiceUnavailable, body: body);

        var thrown = await Assert.ThrowsAsync<IOException>(
            () => RunCaptureAsync(response, async, clock, TimeSpan.FromSeconds(5), CancellationToken.None));

        Assert.Same(boom, thrown);
        Assert.Equal(1, body.DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryEngine_bounds_stalled_503_drain_and_retries_with_partial_body_on_trail(bool async)
    {
        var clock = new FakeTimeProvider();
        var stream = new StallingCancellableStream("503-part"u8.ToArray(), throwIoOnCancel: false);
        var stalledBody = new TrackingStreamBody(stream);
        var attempts = 0;

        var engine = new RetryEngine(clock, static () => 0.5);
        var options = new RetryOptions
        {
            MaxRetryAttempts = 1,
            BaseDelay = TimeSpan.Zero,
            MaxDelay = TimeSpan.Zero,
            Jitter = 0,
        };
        var run = new RetryRun(
            Request.Get("https://example.test/items"),
            options,
            (_, attempt, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                if (attempt == 1)
                {
                    return ValueTask.FromResult<Outcome>(
                        new Outcome.Success(TestResponses.Create(Status.ServiceUnavailable, body: stalledBody)));
                }

                return ValueTask.FromResult<Outcome>(
                    new Outcome.Success(TestResponses.Create(Status.Ok, body: ResponseBody.FromBytes("ok"u8.ToArray()))));
            })
        {
            MaxRetries = 1,
            Budget = RetryBudget.Unbounded,
        };

        var task = async
            ? engine.RunAsync(run, async: true, CancellationToken.None).AsTask()
            : RunOnThread(() => engine.RunAsync(run, async: false, CancellationToken.None).AsTask().GetAwaiter().GetResult());

        await stream.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        clock.Advance(ErrorBodyBuffer.DefaultDrainTimeout);

        var terminal = await task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var success = Assert.IsType<Outcome.Success>(terminal);
        using (success.Response)
        {
            Assert.Equal(200, success.Response.Status.Code);
            Assert.Equal("ok", await success.Response.Body.ReadAsStringAsync(Ct));
        }

        Assert.Equal(2, attempts);
        Assert.Equal(1, stalledBody.DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryEngine_propagates_caller_cancellation_during_stalled_503_drain_without_retrying(bool async)
    {
        var clock = new FakeTimeProvider();
        var stream = new StallingCancellableStream("503-part"u8.ToArray(), throwIoOnCancel: false);
        var stalledBody = new TrackingStreamBody(stream);
        var attempts = 0;
        using var caller = new CancellationTokenSource();

        var engine = new RetryEngine(clock, static () => 0.5);
        var options = new RetryOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.Zero,
            MaxDelay = TimeSpan.Zero,
            Jitter = 0,
        };
        var run = new RetryRun(
            Request.Get("https://example.test/items"),
            options,
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                return ValueTask.FromResult<Outcome>(
                    new Outcome.Success(TestResponses.Create(Status.ServiceUnavailable, body: stalledBody)));
            })
        {
            MaxRetries = 2,
            Budget = RetryBudget.Unbounded,
        };

        var task = async
            ? engine.RunAsync(run, async: true, caller.Token).AsTask()
            : RunOnThread(() => engine.RunAsync(run, async: false, caller.Token).AsTask().GetAwaiter().GetResult());

        await stream.BlockedInRead.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await caller.CancelAsync();

        var terminal = await task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var failure = Assert.IsType<Outcome.Failure>(terminal);
        var oce = Assert.IsAssignableFrom<OperationCanceledException>(failure.Error);
        Assert.Equal(caller.Token, oce.CancellationToken);
        Assert.Equal(1, attempts);
        Assert.Equal(1, stalledBody.DisposeCount);
    }

    private static Task<Response> RunCaptureAsync(
        Response response,
        bool async,
        TimeProvider clock,
        TimeSpan drainTimeout,
        CancellationToken token) =>
        async
            ? ErrorBodyBuffer.CaptureAsync(response, token, timeProvider: clock, drainTimeout: drainTimeout).AsTask()
            : RunOnThread(() => ErrorBodyBuffer.Capture(response, token, timeProvider: clock, drainTimeout: drainTimeout));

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

    private sealed class CallbackTrackingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
#pragma warning disable IDE1006 // Styleguide 2.3: [ThreadStatic] fields use the t_ prefix.
        [ThreadStatic]
        private static bool t_inCallback;
#pragma warning restore IDE1006

        private int _callbacksExecuted;

        internal int CallbacksExecuted => Volatile.Read(ref _callbacksExecuted);

        internal static bool IsInsideTimerCallback => t_inCallback;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(
                s =>
                {
                    Interlocked.Increment(ref _callbacksExecuted);
                    var previous = t_inCallback;
                    t_inCallback = true;
                    try
                    {
                        callback(s);
                    }
                    finally
                    {
                        t_inCallback = previous;
                    }
                },
                state,
                dueTime,
                period);
    }

    private sealed class TrackingStreamBody(Stream stream, CallbackTrackingTimeProvider? clock = null) : ResponseBody
    {
        private int _disposeCount;

        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        internal bool DisposedOnTimerCallback { get; private set; }

        public override MediaType? ContentType => CommonMediaTypes.TextPlain;

        public override Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(stream);

        public override Stream OpenRead(CancellationToken cancellationToken = default) => stream;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref _disposeCount);
                if (clock is not null && CallbackTrackingTimeProvider.IsInsideTimerCallback)
                {
                    DisposedOnTimerCallback = true;
                }

                stream.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class StallingCancellableStream(byte[] prefix, bool throwIoOnCancel) : Stream, ICancellableReadStream
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        internal Task BlockedInRead => _blocked.Task;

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
                throw new IOException("connection aborted on cancel");
            }

            return 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position < prefix.Length)
            {
                var n = Math.Min(buffer.Length, prefix.Length - _position);
                prefix.AsSpan(_position, n).CopyTo(buffer.Span);
                _position += n;
                return n;
            }

            _blocked.TrySetResult();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var reg = cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
            await tcs.Task.ConfigureAwait(false);
            if (throwIoOnCancel)
            {
                throw new IOException("connection aborted on cancel");
            }

            throw new OperationCanceledException(cancellationToken);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TricklingCancellableStream(FakeTimeProvider clock, int totalBytes, TimeSpan interval)
        : Stream, ICancellableReadStream
    {
        private int _sent;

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
            if (_sent >= totalBytes)
            {
                return 0;
            }

            if (_sent > 0)
            {
                clock.Advance(interval);
                cancellationToken.ThrowIfCancellationRequested();
            }

            buffer[0] = (byte)'x';
            _sent++;
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span, cancellationToken));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingAfterPrefixStream(byte[] prefix, Exception failure) : Stream, ICancellableReadStream
    {
        private int _position;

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

            throw failure;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span, cancellationToken));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
