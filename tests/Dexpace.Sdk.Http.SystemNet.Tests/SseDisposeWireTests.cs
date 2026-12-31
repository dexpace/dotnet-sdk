// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Diagnostics;
using System.Text;
using Dexpace.Sdk.Conformance.Wire;
using Dexpace.Sdk.Core.Http.Common;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.ServerSentEvents;
using Xunit;

namespace Dexpace.Sdk.Http.SystemNet.Tests;

/// <summary>
/// Issue #149 (phase 13; SSE-31, TRANSPORT-25): disposing a blocking or asynchronous <see cref="ServerSentEventStream"/>
/// over a chunked <c>text/event-stream</c> response from another thread must unblock the reader promptly rather than
/// waiting for <c>SocketsHttpHandler.ResponseDrainTimeout</c> (2 s), and leave the transport usable for subsequent requests.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SseDisposeWireTests
{
    private static readonly TimeSpan s_promptCloseBound = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<KeyValuePair<string, string>> EventStreamHeaders => [new("Content-Type", "text/event-stream")];

    private static async IAsyncEnumerable<byte[]> OpenEndedEventStream(
        Task stayOpenGate,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return Encoding.UTF8.GetBytes("data: first\n\n");
        await stayOpenGate.WaitAsync(cancellationToken);
        yield return Encoding.UTF8.GetBytes("data: never\n\n");
    }

    [Fact]
    public async Task Disposing_a_blocking_chunked_event_stream_from_another_thread_unblocks_reader_promptly()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = LoopbackServer.Start(request => request.Target == "/events"
            ? LoopbackResponse.Streamed(EventStreamHeaders, OpenEndedEventStream(gate.Task, Ct), keepAlive: true)
            : LoopbackResponse.Ok("next-ok", keepAlive: true));
        await using var transport = new SystemNetHttpClient();

        var response = await transport.ExecuteAsync(Request.Get(server.Url("/events").AbsoluteUri), RequestOptions.Empty, Ct);
        var events = ServerSentEventStream.FromResponse(response);
        var firstReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string>();
        Exception? readerFailure = null;

        var reader = new Thread(() =>
        {
            try
            {
                foreach (var ev in events.AsEnumerable())
                {
                    delivered.Add(ev.Data[0]);
                    firstReceived.TrySetResult();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                readerFailure = ex;
            }
        })
        {
            IsBackground = true,
        };

        try
        {
            reader.Start();
            await firstReceived.Task.WaitAsync(s_hangGuard, Ct);
            // Let the blocking iterator enter its next Stream.Read before closing underneath it.
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);

            var watch = Stopwatch.StartNew();
            events.Dispose();
            var joined = reader.Join(s_hangGuard);
            watch.Stop();

            Assert.True(joined, "the blocking SSE reader thread did not exit after Dispose()");
            Assert.True(
                watch.Elapsed < s_promptCloseBound,
                $"blocking SSE reader took {watch.Elapsed.TotalMilliseconds:F0} ms to exit after Dispose() (expected < {s_promptCloseBound.TotalMilliseconds:F0} ms; ResponseDrainTimeout is 2000 ms)");
            Assert.IsType<IOException>(readerFailure);
            Assert.Equal(["first"], delivered);

            using var next = await transport.ExecuteAsync(Request.Get(server.Url("/next").AbsoluteUri), RequestOptions.Empty, Ct);
            Assert.Equal(200, next.Status.Code);
            Assert.Equal("next-ok", await next.Body.ReadAsStringAsync(Ct));
        }
        finally
        {
            gate.TrySetResult();
            events.Dispose();
        }
    }

    [Fact]
    public async Task Disposing_an_async_chunked_event_stream_from_another_thread_unblocks_reader_promptly()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = LoopbackServer.Start(request => request.Target == "/events"
            ? LoopbackResponse.Streamed(EventStreamHeaders, OpenEndedEventStream(gate.Task, Ct), keepAlive: true)
            : LoopbackResponse.Ok("next-ok", keepAlive: true));
        await using var transport = new SystemNetHttpClient();

        var response = await transport.ExecuteAsync(Request.Get(server.Url("/events").AbsoluteUri), RequestOptions.Empty, Ct);
        var events = ServerSentEventStream.FromResponse(response);
        var firstReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string>();

        var readerTask = Task.Run(
            async () =>
            {
                await using var enumerator = events.GetAsyncEnumerator(Ct);
                while (await enumerator.MoveNextAsync())
                {
                    delivered.Add(enumerator.Current.Data[0]);
                    firstReceived.TrySetResult();
                }
            },
            Ct);

        try
        {
            await firstReceived.Task.WaitAsync(s_hangGuard, Ct);
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);

            var watch = Stopwatch.StartNew();
            await events.DisposeAsync();
            var failure = await Assert.ThrowsAsync<IOException>(() => readerTask.WaitAsync(s_hangGuard, Ct));
            watch.Stop();

            Assert.NotNull(failure.InnerException);
            Assert.True(
                watch.Elapsed < s_promptCloseBound,
                $"async SSE reader took {watch.Elapsed.TotalMilliseconds:F0} ms to exit after DisposeAsync() (expected < {s_promptCloseBound.TotalMilliseconds:F0} ms)");
            Assert.Equal(["first"], delivered);

            using var next = await transport.ExecuteAsync(Request.Get(server.Url("/next").AbsoluteUri), RequestOptions.Empty, Ct);
            Assert.Equal(200, next.Status.Code);
            Assert.Equal("next-ok", await next.Body.ReadAsStringAsync(Ct));
        }
        finally
        {
            gate.TrySetResult();
            await events.DisposeAsync();
        }
    }
}
