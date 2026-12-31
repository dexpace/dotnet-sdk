// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Net;
using System.Net.Sockets;
using System.Text;
using Dexpace.Sdk.Conformance;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Http.Response;
using Xunit;

namespace Dexpace.Sdk.Http.SystemNet.Tests.Security;

/// <summary>
/// Issue #181 (phase 13; TRANSPORT-25, TRANSPORT-7): disposing a response while another thread or task is still reading it
/// must close the connection rather than draining the remaining bytes and returning the connection to the pool while the
/// abandoned reader is still attached. Otherwise the next caller on the same transport loses its response and the earlier
/// reader can receive the next caller's status line, headers and body. Permanent.
/// </summary>
[Trait("Category", "Security")]
public sealed class DisposeDuringReadSecurityTests
{
    private const string BobPayload = "BOB-SECRET-PAYLOAD";
    private const int AliceTotalLength = 306;
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task Disposing_a_fixed_length_response_during_read_never_hands_its_connection_to_the_next_caller(string face)
    {
        await using var peer = new GatedKeepAlivePeer(chunked: false);
        await using var transport = new SystemNetHttpClient();

        var (aliceObserved, bobBody) = await RunDisposeDuringReadAsync(transport, peer, face);

        Assert.Equal(BobPayload, bobBody);
        Assert.DoesNotContain(BobPayload, aliceObserved, StringComparison.Ordinal);
        Assert.DoesNotContain("HTTP/1.1 200", aliceObserved, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task Disposing_a_chunked_response_during_read_never_hands_its_connection_to_the_next_caller(string face)
    {
        await using var peer = new GatedKeepAlivePeer(chunked: true);
        await using var transport = new SystemNetHttpClient();

        var (aliceObserved, bobBody) = await RunDisposeDuringReadAsync(transport, peer, face);

        Assert.Equal(BobPayload, bobBody);
        Assert.DoesNotContain(BobPayload, aliceObserved, StringComparison.Ordinal);
        Assert.DoesNotContain("HTTP/1.1 200", aliceObserved, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Conformance_assertion_catches_draining_sockets_handler_on_blocking_face()
    {
        var assertion = TransportSuite.Assertions.Single(static a => a.Name == "transport-25.dispose-during-read-safe");
        var draining = new TransportSubject
        {
            Name = "draining SocketsHttpHandler",
            CreateBlocking = _ => new SystemNetHttpClient(static h => h.MaxResponseDrainSize = 1_048_576),
        };
        var options = new TransportSuiteOptions
        {
            AssertionTimeout = TimeSpan.FromSeconds(10),
            ReleaseTimeout = TimeSpan.FromSeconds(2),
        };

        var result = await TransportSuite.RunAsync(draining, assertion, TransportFace.Blocking, options, Ct);

        Assert.Equal(ConformanceStatus.Failed, result.Status);
    }

    private static async Task<(string AliceObserved, string BobBody)> RunDisposeDuringReadAsync(
        SystemNetHttpClient transport,
        GatedKeepAlivePeer peer,
        string face)
    {
        var aliceUrl = peer.Url("/alice").AbsoluteUri;
        var bobUrl = peer.Url("/bob").AbsoluteUri;

        var response = face == "sync"
            ? await RunBlockingAsync(() => ((IHttpClient)transport).Execute(Request.Get(aliceUrl), RequestOptions.Empty, Ct))
            : await transport.ExecuteAsync(Request.Get(aliceUrl), RequestOptions.Empty, Ct);

        var body = face == "sync"
            ? await RunBlockingAsync(() => response.Body.OpenRead(Ct))
            : await response.Body.OpenReadAsync(Ct);

        // Read the first three bytes so the reader is deterministically parked on the paused remainder next.
        await ReadExactPrefixAsync(body, face, 3);

        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aliceObserved = new StringBuilder();
        var readerTask = StartParkedReader(body, face, readStarted, aliceObserved);

        await readStarted.Task.WaitAsync(s_hangGuard, Ct);
        // Let the reader thread enter the underlying socket read before disposing underneath it.
        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);

        if (face == "sync")
        {
            await RunBlockingAsync(() =>
            {
                response.Dispose();
                return true;
            });
        }
        else
        {
            await response.DisposeAsync();
        }

        // Release the remaining body bytes so a draining handler would drain and pool the connection.
        await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        peer.ReleaseRemainder();
        await Task.Delay(TimeSpan.FromMilliseconds(150), Ct);

        var bobOptions = new RequestOptions { Timeout = TimeSpan.FromSeconds(3) };
        using var bobResponse = face == "sync"
            ? await RunBlockingAsync(() => ((IHttpClient)transport).Execute(Request.Get(bobUrl), bobOptions, Ct))
            : await transport.ExecuteAsync(Request.Get(bobUrl), bobOptions, Ct);

        Assert.Equal(200, bobResponse.Status.Code);
        var bobBody = face == "sync"
            ? await RunBlockingAsync(() => bobResponse.Body.ReadAsString(Ct))
            : await bobResponse.Body.ReadAsStringAsync(Ct);

        await readerTask.WaitAsync(s_hangGuard, Ct);
        return (aliceObserved.ToString(), bobBody);
    }

    private static Task<T> RunBlockingAsync<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(work());
            }
            catch (OperationCanceledException ex)
            {
                completion.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex) when (!ExceptionFacts.IsFatal(ex))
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

    private static async Task ReadExactPrefixAsync(Stream body, string face, int count)
    {
        var prefix = new byte[count];
        var total = 0;
        while (total < count)
        {
            var read = face == "sync"
                ? await RunBlockingAsync(() => body.Read(prefix, total, count - total))
                : await body.ReadAsync(prefix.AsMemory(total, count - total), Ct);
            Assert.True(read > 0, "expected the initial bytes before the pause");
            total += read;
        }
    }

    private static Task StartParkedReader(
        Stream body,
        string face,
        TaskCompletionSource readStarted,
        StringBuilder observed)
    {
        if (face == "sync")
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var buffer = new byte[4096];
                    readStarted.TrySetResult();
                    int n;
                    while ((n = body.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        observed.Append(Encoding.Latin1.GetString(buffer, 0, n));
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    // Expected once disposal aborts the connection.
                }
                finally
                {
                    done.TrySetResult();
                }
            })
            {
                IsBackground = true,
            };
            thread.Start();
            return done.Task;
        }

        return Task.Run(
            async () =>
            {
                try
                {
                    var buffer = new byte[4096];
                    readStarted.TrySetResult();
                    int n;
                    while ((n = await body.ReadAsync(buffer, CancellationToken.None)) > 0)
                    {
                        observed.Append(Encoding.Latin1.GetString(buffer, 0, n));
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    // Expected once disposal cancels the read and aborts the connection.
                }
            },
            CancellationToken.None);
    }

    /// <summary>
    /// Minimal keep-alive TCP peer that serves <c>/alice</c> as three bytes, a gate, then the remaining bytes (either
    /// fixed <c>Content-Length: 306</c> or chunked), and serves <c>/bob</c> with <see cref="BobPayload"/> on whichever
    /// connection the client uses (pooled or fresh).
    /// </summary>
    private sealed class GatedKeepAlivePeer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly bool _chunked;
        private readonly CancellationTokenSource _stopping = new();
        private readonly TaskCompletionSource _remainderGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Task> _connections = [];
        private readonly Task _acceptLoop;

        public GatedKeepAlivePeer(bool chunked)
        {
            _chunked = chunked;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUri = new Uri($"http://127.0.0.1:{port}/");
            _acceptLoop = AcceptLoopAsync();
        }

        public Uri BaseUri { get; }

        public Uri Url(string path) => new(BaseUri, path);

        public void ReleaseRemainder() => _remainderGate.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            _remainderGate.TrySetResult();
            await _stopping.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }

            Task[] snapshot;
            lock (_connections)
            {
                snapshot = [.. _connections];
            }

            foreach (var connection in snapshot)
            {
                try
                {
                    await connection;
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
                {
                }
            }

            _listener.Dispose();
            _stopping.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stopping.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                client.NoDelay = true;
                var task = ServeConnectionAsync(client);
                lock (_connections)
                {
                    _connections.Add(task);
                }
            }
        }

        private async Task ServeConnectionAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                while (!_stopping.IsCancellationRequested)
                {
                    var requestLine = await ReadRequestLineAsync(stream, _stopping.Token);
                    if (requestLine is null)
                    {
                        return;
                    }

                    if (requestLine.Contains(" /bob ", StringComparison.Ordinal))
                    {
                        var response = Encoding.Latin1.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {BobPayload.Length}\r\n\r\n{BobPayload}");
                        await stream.WriteAsync(response, _stopping.Token);
                        await stream.FlushAsync(_stopping.Token);
                    }
                    else
                    {
                        await ServeAliceAsync(stream, _stopping.Token);
                    }
                }
            }
        }

        private async Task ServeAliceAsync(NetworkStream stream, CancellationToken token)
        {
            if (_chunked)
            {
                var head = Encoding.Latin1.GetBytes(
                    "HTTP/1.1 503 Service Unavailable\r\nContent-Type: text/plain\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nAAA\r\n");
                await stream.WriteAsync(head, token);
                await stream.FlushAsync(token);

                await _remainderGate.Task.WaitAsync(token);

                var rest = new string('a', AliceTotalLength - 3);
                var tail = Encoding.Latin1.GetBytes($"{rest.Length:X}\r\n{rest}\r\n0\r\n\r\n");
                await stream.WriteAsync(tail, token);
                await stream.FlushAsync(token);
                return;
            }

            var fixedHead = Encoding.Latin1.GetBytes(
                $"HTTP/1.1 503 Service Unavailable\r\nContent-Type: text/plain\r\nContent-Length: {AliceTotalLength}\r\n\r\nAAA");
            await stream.WriteAsync(fixedHead, token);
            await stream.FlushAsync(token);

            await _remainderGate.Task.WaitAsync(token);

            var fixedRest = Encoding.Latin1.GetBytes(new string('a', AliceTotalLength - 3));
            await stream.WriteAsync(fixedRest, token);
            await stream.FlushAsync(token);
        }

        private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken token)
        {
            var received = new List<byte>(256);
            var one = new byte[1];
            while (true)
            {
                var n = await stream.ReadAsync(one, token);
                if (n == 0)
                {
                    return null;
                }

                received.Add(one[0]);
                var count = received.Count;
                if (count >= 4
                    && received[count - 4] == '\r'
                    && received[count - 3] == '\n'
                    && received[count - 2] == '\r'
                    && received[count - 1] == '\n')
                {
                    var text = Encoding.Latin1.GetString([.. received]);
                    var crlf = text.IndexOf("\r\n", StringComparison.Ordinal);
                    return crlf >= 0 ? text[..crlf] : text;
                }
            }
        }
    }
}
