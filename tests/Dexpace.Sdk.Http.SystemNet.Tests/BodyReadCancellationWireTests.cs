// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Diagnostics;
using Dexpace.Sdk.Core.Http.Common;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Http.Response;
using Dexpace.Sdk.Core.Pipeline;
using Dexpace.Sdk.Core.Serialization;
using Dexpace.Sdk.TestSupport.Serialization;
using Xunit;

namespace Dexpace.Sdk.Http.SystemNet.Tests;

/// <summary>
/// Issue #148 (phase 13; TRANSPORT-7, #189): a cancellation token on a synchronous body read (<c>ReadAsString</c>,
/// <c>ReadAsBytes</c>, <c>ReadValue&lt;T&gt;</c>, or <c>OpenRead(ct)</c> + <c>Stream.Read</c>) cancels a blocked read
/// promptly with <see cref="OperationCanceledException"/> carrying the caller's token over plain HTTP/1.1, TLS HTTP/1.1
/// (stalled between TLS records and stalled mid-TLS-record), and multiplexed HTTP/2, leaving the transport usable for
/// subsequent requests.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BodyReadCancellationWireTests
{
    private static readonly TimeSpan s_cancelAfter = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan s_promptBound = TimeSpan.FromMilliseconds(2000);
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromMilliseconds(2500);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("sync", "string")]
    [InlineData("sync", "bytes")]
    [InlineData("sync", "value")]
    [InlineData("async", "string")]
    [InlineData("async", "bytes")]
    [InlineData("async", "value")]
    public async Task Plain_http1_sync_body_read_cancels_promptly_and_leaves_transport_usable(string sendFace, string readerKind)
    {
        await using var peer = StallingTestPeers.StartHttp1(useTls: false, statusCode: 200, reason: "OK");
        await using var transport = peer.CreateTransport();

        await AssertCancelledSyncReadAndNextRequestAsync(transport, peer.Url("/stall"), peer.Url("/next"), sendFace, readerKind);
    }

    [Theory]
    [InlineData("sync", false)]
    [InlineData("async", false)]
    [InlineData("sync", true)]
    [InlineData("async", true)]
    public async Task Tls_http1_sync_body_read_cancels_promptly_between_and_mid_records(string sendFace, bool stallMidTlsRecord)
    {
        await using var peer = StallingTestPeers.StartHttp1(
            useTls: true,
            statusCode: 200,
            reason: "OK",
            stallMidTlsRecord: stallMidTlsRecord);
        await using var transport = peer.CreateTransport();

        await AssertCancelledSyncReadAndNextRequestAsync(transport, peer.Url("/stall"), peer.Url("/next"), sendFace, "string");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("bytes")]
    [InlineData("value")]
    public async Task Http2_sync_body_read_cancels_promptly_sends_rst_stream_and_reuses_connection(string readerKind)
    {
        await using var peer = StallingTestPeers.StartHttp2(statusCode: 200);
        await using var transport = StallingTestPeers.LoopbackHttp2Peer.CreateHttp2Transport(out var handlerOwner);
        using var ownerScope = handlerOwner;

        using var response = await transport.ExecuteAsync(Request.Get(peer.Url("/stall").AbsoluteUri), RequestOptions.Empty, Ct);
        Assert.Equal(Protocol.Http2, response.Protocol);

        using var cts = new CancellationTokenSource(s_cancelAfter);
        var watch = Stopwatch.StartNew();
        var readTask = RunOnDedicatedThread(() => InvokeSyncReader(response.Body, readerKind, cts.Token));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask.WaitAsync(s_hangGuard, Ct));
        watch.Stop();

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.True(
            watch.Elapsed < s_promptBound,
            $"HTTP/2 sync {readerKind} read took {watch.Elapsed.TotalMilliseconds:F0} ms (expected < {s_promptBound.TotalMilliseconds:F0} ms)");

        var resetStreamId = await peer.FirstRstStream.WaitAsync(s_promptBound, Ct);
        Assert.Equal(1, resetStreamId);

        using var next = await transport.ExecuteAsync(Request.Get(peer.Url("/next").AbsoluteUri), RequestOptions.Empty, Ct);
        Assert.Equal(Protocol.Http2, next.Protocol);
        Assert.Equal(200, next.Status.Code);
        Assert.Equal(StallingTestPeers.NextBody, await next.Body.ReadAsStringAsync(Ct));
        Assert.Equal(1, peer.ConnectionCount);
    }

    [Fact]
    public async Task OpenRead_bound_token_cancels_direct_Stream_Read_promptly_over_http1()
    {
        await using var peer = StallingTestPeers.StartHttp1(useTls: false, statusCode: 200, reason: "OK");
        await using var transport = peer.CreateTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = await RunOnDedicatedThread(() => pipeline.Send(Request.Get(peer.Url("/stall").AbsoluteUri), Ct));
        using var cts = new CancellationTokenSource(s_cancelAfter);
        var watch = Stopwatch.StartNew();
        var readTask = RunOnDedicatedThread(() =>
        {
            var stream = response.Body.OpenRead(cts.Token);
            var buffer = new byte[64];
            while (stream.Read(buffer, 0, buffer.Length) > 0)
            {
            }

            return 0;
        });

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask.WaitAsync(s_hangGuard, Ct));
        watch.Stop();

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.True(
            watch.Elapsed < s_promptBound,
            $"OpenRead+Stream.Read took {watch.Elapsed.TotalMilliseconds:F0} ms (expected < {s_promptBound.TotalMilliseconds:F0} ms)");

        using var next = await RunOnDedicatedThread(() => pipeline.Send(Request.Get(peer.Url("/next").AbsoluteUri), Ct));
        Assert.Equal(200, next.Status.Code);
        Assert.Equal(StallingTestPeers.NextBody, await RunOnDedicatedThread(() => next.Body.ReadAsString(Ct)));
    }

    private static async Task AssertCancelledSyncReadAndNextRequestAsync(
        SystemNetHttpClient transport,
        Uri stallUrl,
        Uri nextUrl,
        string sendFace,
        string readerKind)
    {
        using var pipeline = DexpacePipeline.CreateDefault(transport);
        using var response = sendFace == "sync"
            ? await RunOnDedicatedThread(() => pipeline.Send(Request.Get(stallUrl.AbsoluteUri), Ct))
            : await pipeline.SendAsync(Request.Get(stallUrl.AbsoluteUri), Ct);

        using var cts = new CancellationTokenSource(s_cancelAfter);
        var watch = Stopwatch.StartNew();
        var readTask = RunOnDedicatedThread(() => InvokeSyncReader(response.Body, readerKind, cts.Token));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask.WaitAsync(s_hangGuard, Ct));
        watch.Stop();

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.True(
            watch.Elapsed < s_promptBound,
            $"{sendFace} {readerKind} read took {watch.Elapsed.TotalMilliseconds:F0} ms (expected < {s_promptBound.TotalMilliseconds:F0} ms)");

        using var next = sendFace == "sync"
            ? await RunOnDedicatedThread(() => pipeline.Send(Request.Get(nextUrl.AbsoluteUri), Ct))
            : await pipeline.SendAsync(Request.Get(nextUrl.AbsoluteUri), Ct);
        Assert.Equal(200, next.Status.Code);
        Assert.Equal(StallingTestPeers.NextBody, await next.Body.ReadAsStringAsync(Ct));
    }

    private static object? InvokeSyncReader(ResponseBody body, string readerKind, CancellationToken token) => readerKind switch
    {
        "string" => body.ReadAsString(token),
        "bytes" => body.ReadAsBytes(token),
        "value" => body.ReadValue<string>(new Utf8LiteralSerde(), token),
        _ => throw new ArgumentOutOfRangeException(nameof(readerKind), readerKind, null),
    };

    private static Task<T> RunOnDedicatedThread<T>(Func<T> work)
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
}
