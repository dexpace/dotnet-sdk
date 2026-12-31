// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Diagnostics;
using Dexpace.Sdk.Core.Configuration;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Pipeline;
using Dexpace.Sdk.Core.Pipeline.Policies;
using Xunit;

namespace Dexpace.Sdk.Http.SystemNet.Tests.Security;

/// <summary>
/// Issue #185 (phase 13; BODY-30, RECOV-16): the SDK's own error-body drain inside <c>ErrorBodyBuffer</c> must end within
/// a fixed, short absolute bound for both stalled and trickling 4xx/5xx bodies, on both <c>Send</c> and <c>SendAsync</c>,
/// over plain HTTP/1.1 and TLS HTTP/1.1, keeping the partial bytes read so far and still reporting the HTTP error, while
/// caller cancellation or <see cref="DexpaceClientOptions.OverallTimeout"/> still ends the call promptly as cancellation /
/// timeout. Permanent.
/// </summary>
[Trait("Category", "Security")]
public sealed class StalledErrorBodySecurityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("sync", false)]
    [InlineData("async", false)]
    [InlineData("sync", true)]
    [InlineData("async", true)]
    public async Task Stalled_503_body_honours_OverallTimeout_on_sync_and_async(string face, bool useTls)
    {
        // Minimal reproduction of #185: 503 with Content-Length: 100, five bytes, then stall, under OverallTimeout = 1 s.
        await using var peer = StallingTestPeers.StartHttp1(
            useTls: useTls,
            statusCode: 503,
            reason: "Service Unavailable",
            initialPayload: "hello",
            declaredLength: 100);
        await using var transport = peer.CreateTransport();
        var options = new DexpaceClientOptions
        {
            OverallTimeout = TimeSpan.FromSeconds(1),
            AttemptTimeout = TimeSpan.FromMilliseconds(500),
        };
        using var pipeline = PipelineBuilder.Flatten(DexpacePipeline.CreateDefault(transport)).Build(transport, options);

        var watch = Stopwatch.StartNew();
        var call = SendOnFaceAsync(pipeline, Request.Get(peer.Url("/stall-503").AbsoluteUri), face, CancellationToken.None);
        await Assert.ThrowsAsync<OperationTimeoutException>(() => call.WaitAsync(TimeSpan.FromSeconds(3), Ct));
        watch.Stop();

        Assert.True(
            watch.Elapsed < TimeSpan.FromMilliseconds(2500),
            $"stalled 503 under 1 s OverallTimeout took {watch.Elapsed.TotalMilliseconds:F0} ms");

        using var next = await SendOnFaceAsync(pipeline, Request.Get(peer.Url("/next").AbsoluteUri), face, Ct);
        Assert.Equal(200, next.Status.Code);
        Assert.Equal(StallingTestPeers.NextBody, await next.Body.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("sync", false)]
    [InlineData("async", false)]
    [InlineData("sync", true)]
    [InlineData("async", true)]
    public async Task Stalled_503_body_hits_absolute_drain_limit_keeps_partial_bytes_and_reports_http_error(string face, bool useTls)
    {
        await using var peer = StallingTestPeers.StartHttp1(
            useTls: useTls,
            statusCode: 503,
            reason: "Service Unavailable",
            initialPayload: "hello",
            declaredLength: 100);
        await using var transport = peer.CreateTransport();
        var options = new DexpaceClientOptions { Retry = new RetryOptions { MaxRetryAttempts = 0 } };
        using var pipeline = new PipelineBuilder()
            .Add(new ErrorMappingPolicy())
            .Add(new RetryPolicy())
            .Build(transport, options);

        var watch = Stopwatch.StartNew();
        var call = SendOnFaceAsync(pipeline, Request.Get(peer.Url("/stall-503").AbsoluteUri), face, Ct);
        var ex = await Assert.ThrowsAsync<HttpResponseException>(() => call.WaitAsync(TimeSpan.FromSeconds(8), Ct));
        watch.Stop();

        Assert.Equal(503, ex.Status.Code);
        Assert.Equal("hello", await ex.Response.Body.ReadAsStringAsync(Ct));
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(7),
            $"stalled 503 error drain took {watch.Elapsed.TotalMilliseconds:F0} ms (expected ~5 s absolute bound)");

        using var next = await SendOnFaceAsync(pipeline, Request.Get(peer.Url("/next").AbsoluteUri), face, Ct);
        Assert.Equal(200, next.Status.Code);
        Assert.Equal(StallingTestPeers.NextBody, await next.Body.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("sync", false)]
    [InlineData("async", false)]
    [InlineData("sync", true)]
    [InlineData("async", true)]
    public async Task Trickling_503_body_hits_absolute_drain_limit_rather_than_resetting_per_byte(string face, bool useTls)
    {
        // 1 byte every 200 ms over 100 bytes would run for 20 s under an idle-only timeout; the absolute 5 s limit ends it.
        await using var peer = StallingTestPeers.StartHttp1(
            useTls: useTls,
            statusCode: 503,
            reason: "Service Unavailable",
            initialPayload: "err:",
            declaredLength: 100,
            trickleInterval: TimeSpan.FromMilliseconds(200));
        await using var transport = peer.CreateTransport();
        var options = new DexpaceClientOptions { Retry = new RetryOptions { MaxRetryAttempts = 0 } };
        using var pipeline = new PipelineBuilder()
            .Add(new ErrorMappingPolicy())
            .Add(new RetryPolicy())
            .Build(transport, options);

        var watch = Stopwatch.StartNew();
        var call = SendOnFaceAsync(pipeline, Request.Get(peer.Url("/trickle-503").AbsoluteUri), face, Ct);
        var ex = await Assert.ThrowsAsync<HttpResponseException>(() => call.WaitAsync(TimeSpan.FromSeconds(8), Ct));
        watch.Stop();

        Assert.Equal(503, ex.Status.Code);
        var partial = await ex.Response.Body.ReadAsStringAsync(Ct);
        Assert.StartsWith("err:", partial, StringComparison.Ordinal);
        Assert.True(partial.Length > 4 && partial.Length < 100, $"expected partial trickled body, got {partial.Length} bytes");
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(7),
            $"trickling 503 error drain took {watch.Elapsed.TotalMilliseconds:F0} ms (expected ~5 s absolute bound)");

        using var next = await SendOnFaceAsync(pipeline, Request.Get(peer.Url("/next").AbsoluteUri), face, Ct);
        Assert.Equal(200, next.Status.Code);
        Assert.Equal(StallingTestPeers.NextBody, await next.Body.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task Caller_cancellation_during_stalled_503_throws_OperationCanceledException_with_callers_token(string face)
    {
        await using var peer = StallingTestPeers.StartHttp1(
            useTls: false,
            statusCode: 503,
            reason: "Service Unavailable",
            initialPayload: "hello",
            declaredLength: 100);
        await using var transport = peer.CreateTransport();
        var options = new DexpaceClientOptions { Retry = new RetryOptions { MaxRetryAttempts = 0 } };
        using var pipeline = new PipelineBuilder()
            .Add(new ErrorMappingPolicy())
            .Add(new RetryPolicy())
            .Build(transport, options);

        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        var watch = Stopwatch.StartNew();
        var call = SendOnFaceAsync(pipeline, Request.Get(peer.Url("/stall-503").AbsoluteUri), face, caller.Token);
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(2), Ct));
        watch.Stop();

        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.True(
            watch.Elapsed < TimeSpan.FromMilliseconds(1800),
            $"caller cancellation during stalled 503 took {watch.Elapsed.TotalMilliseconds:F0} ms");

        using var next = await SendOnFaceAsync(pipeline, Request.Get(peer.Url("/next").AbsoluteUri), face, Ct);
        Assert.Equal(200, next.Status.Code);
        Assert.Equal(StallingTestPeers.NextBody, await next.Body.ReadAsStringAsync(Ct));
    }

    private static Task<Dexpace.Sdk.Core.Http.Response.Response> SendOnFaceAsync(
        HttpPipeline pipeline,
        Request request,
        string face,
        CancellationToken token)
    {
        if (face == "async")
        {
            return pipeline.SendAsync(request, token).AsTask();
        }

        var completion = new TaskCompletionSource<Dexpace.Sdk.Core.Http.Response.Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(pipeline.Send(request, token));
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
