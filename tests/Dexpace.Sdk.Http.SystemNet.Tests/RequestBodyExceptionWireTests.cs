// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using Dexpace.Sdk.Conformance.Wire;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Common;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Pipeline;
using Dexpace.Sdk.TestSupport.Time;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Dexpace.Sdk.Http.SystemNet.Tests;

/// <summary>
/// Issue #163 at the wire: an exception thrown by <see cref="RequestBody.WriteToAsync"/> or
/// <see cref="RequestBody.WriteTo"/> that is neither an <see cref="IOException"/> nor an
/// <see cref="OperationCanceledException"/> is a bug in the request body, not a transport failure.
/// Even when <c>HttpClient</c> wraps it inside an <see cref="HttpRequestException"/> (as it does for
/// <see cref="InvalidOperationException"/> and <see cref="ObjectDisposedException"/>), the transport must
/// rethrow the original body exception with its stack trace so the pipeline does not disguise it as a
/// <see cref="ServiceRequestException"/> or retry the request.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RequestBodyExceptionWireTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Faces() => ["async", "sync"];

    public static TheoryData<string, long> FacesAndLengths() => new()
    {
        { "async", -1L },
        { "sync", -1L },
        { "async", 16L },
        { "sync", 16L },
    };

    private sealed class ThrowingBody(
        Func<Exception> exceptionFactory,
        bool isReplayable = true,
        long contentLength = -1,
        byte[]? prefix = null) : RequestBody
    {
        private int _writes;

        public int Writes => Volatile.Read(ref _writes);

        public Exception? LastThrown { get; private set; }

        public override MediaType? ContentType => null;

        public override long ContentLength => contentLength;

        public override bool IsReplayable => isReplayable;

        public override async Task WriteToAsync(Stream destination, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(destination);
            Interlocked.Increment(ref _writes);
            if (prefix is { Length: > 0 })
            {
                await destination.WriteAsync(prefix, cancellationToken);
            }

            ThrowBodyFailure();
        }

        public override void WriteTo(Stream destination, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(destination);
            Interlocked.Increment(ref _writes);
            if (prefix is { Length: > 0 })
            {
                destination.Write(prefix);
            }

            ThrowBodyFailure();
        }

        private void ThrowBodyFailure()
        {
            var failure = exceptionFactory();
            LastThrown = failure;
            throw failure;
        }
    }

    private static async Task SendAsync(string face, HttpPipeline pipeline, Request request, CancellationToken cancellationToken)
    {
        if (face == "async")
        {
            await using var response = await pipeline.SendAsync(request, cancellationToken);
            return;
        }

        await Task.Run(
            () =>
            {
                using var response = pipeline.Send(request, cancellationToken);
            },
            cancellationToken);
    }

    [Theory]
    [MemberData(nameof(Faces))]
    public async Task Replayable_body_throwing_InvalidOperationException_propagates_directly_and_is_not_retried(string face)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok());
        await using var transport = new SystemNetHttpClient();
        using var pipeline = DexpacePipeline.CreateDefault(transport, timeProvider: new InstantTimeProvider());
        var body = new ThrowingBody(() => new InvalidOperationException("body bug"));
        var put = new Request(Method.Put, server.Url("/upload"), Headers.Empty, body);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(face, pipeline, put, Ct));

        Assert.Same(body.LastThrown, thrown);
        Assert.Equal("body bug", thrown.Message);
        Assert.Equal(1, body.Writes);
        Assert.Contains(nameof(ThrowingBody), thrown.StackTrace ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Faces))]
    public async Task Replayable_body_throwing_ObjectDisposedException_propagates_directly_and_is_not_retried(string face)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok());
        await using var transport = new SystemNetHttpClient();
        using var pipeline = DexpacePipeline.CreateDefault(transport, timeProvider: new InstantTimeProvider());
        var body = new ThrowingBody(() => new ObjectDisposedException("payload-source", "source was disposed"));
        var put = new Request(Method.Put, server.Url("/upload"), Headers.Empty, body);

        var thrown = await Assert.ThrowsAsync<ObjectDisposedException>(() => SendAsync(face, pipeline, put, Ct));

        Assert.Same(body.LastThrown, thrown);
        Assert.Equal("payload-source", thrown.ObjectName);
        Assert.Equal(1, body.Writes);
        Assert.Contains(nameof(ThrowingBody), thrown.StackTrace ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(FacesAndLengths))]
    public async Task Single_use_body_throwing_InvalidOperationException_on_direct_path_propagates_directly(string face, long contentLength)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok());
        await using var transport = new SystemNetHttpClient();
        using var pipeline = DexpacePipeline.CreateDefault(transport, timeProvider: new InstantTimeProvider());
        var body = new ThrowingBody(
            () => new InvalidOperationException("single-use body bug"),
            isReplayable: false,
            contentLength: contentLength,
            prefix: contentLength > 0 ? "abc"u8.ToArray() : null);
        var put = new Request(Method.Put, server.Url("/upload"), Headers.Empty, body);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(face, pipeline, put, Ct));

        Assert.Equal(0, transport.CapturesCreated);
        Assert.Same(body.LastThrown, thrown);
        Assert.Equal("single-use body bug", thrown.Message);
        Assert.Equal(1, body.Writes);
    }

    [Theory]
    [MemberData(nameof(FacesAndLengths))]
    public async Task Single_use_body_throwing_InvalidOperationException_with_resend_capture_active_propagates_directly(string face, long contentLength)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok());
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        await using var transport = new SystemNetHttpClient(handler);
        using var pipeline = DexpacePipeline.CreateDefault(transport, timeProvider: new InstantTimeProvider());
        var body = new ThrowingBody(
            () => new InvalidOperationException("captured single-use body bug"),
            isReplayable: false,
            contentLength: contentLength,
            prefix: contentLength > 0 ? "abc"u8.ToArray() : null);
        var put = new Request(Method.Put, server.Url("/upload"), Headers.Empty, body);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(face, pipeline, put, Ct));

        Assert.Equal(1, transport.CapturesCreated);
        Assert.Same(body.LastThrown, thrown);
        Assert.Equal("captured single-use body bug", thrown.Message);
        Assert.Equal(1, body.Writes);
    }

    [Theory]
    [MemberData(nameof(Faces))]
    public async Task Body_throwing_IOException_still_maps_to_ServiceRequestException_and_is_retried_on_idempotent_put(string face)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok());
        await using var transport = new SystemNetHttpClient();
        using var pipeline = DexpacePipeline.CreateDefault(transport, timeProvider: new InstantTimeProvider());
        var body = new ThrowingBody(() => new IOException("simulated broken pipe"));
        var put = new Request(Method.Put, server.Url("/upload"), Headers.Empty, body);

        var thrown = await Assert.ThrowsAsync<ServiceRequestException>(() => SendAsync(face, pipeline, put, Ct));

        Assert.True(thrown.IsRetryable);
        Assert.Equal(3, body.Writes);
        Assert.Contains(
            ExceptionFacts.EnumerateCauses(thrown),
            cause => cause is IOException io && io.Message == "simulated broken pipe");
    }

    [Theory]
    [MemberData(nameof(Faces))]
    public async Task Caller_cancellation_wins_over_a_body_exception_thrown_during_teardown(string face)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok());
        await using var transport = new SystemNetHttpClient();
        using var pipeline = DexpacePipeline.CreateDefault(transport, timeProvider: new InstantTimeProvider());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var body = new ThrowingBody(() =>
        {
            caller.Cancel();
            return new ObjectDisposedException("stream", "torn down on cancel");
        });
        var put = new Request(Method.Put, server.Url("/upload"), Headers.Empty, body);

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync(face, pipeline, put, caller.Token));

        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Equal(1, body.Writes);
    }

    [Theory]
    [MemberData(nameof(Faces))]
    public async Task Transport_deadline_wins_over_a_body_exception_thrown_after_deadline_elapses(string face)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok());
        var clock = new FakeTimeProvider();
        await using var transport = new SystemNetHttpClient(new SystemNetHttpClientOptions
        {
            TimeProvider = clock,
            Timeout = TimeSpan.FromSeconds(1),
        });
        var body = new ThrowingBody(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            return new ObjectDisposedException("stream", "torn down on timeout");
        });
        var put = new Request(Method.Put, server.Url("/upload"), Headers.Empty, body);

        var thrown = await Assert.ThrowsAsync<ServiceRequestTimeoutException>(() =>
            face == "async"
                ? transport.ExecuteAsync(put, RequestOptions.Empty, Ct)
                : Task.Run(() => transport.Execute(put, RequestOptions.Empty, Ct), Ct));

        Assert.True(thrown.IsRetryable);
        Assert.Equal(1, body.Writes);
    }
}
