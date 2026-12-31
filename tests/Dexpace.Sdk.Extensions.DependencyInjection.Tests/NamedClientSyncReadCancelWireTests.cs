// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dexpace.Sdk.Extensions.DependencyInjection.Tests;

/// <summary>
/// Issue #148 (phase 13; TRANSPORT-7): the DI named client built by <c>AddDexpaceClient</c> uses
/// <c>SystemNetHttpClient.CreatePrimaryHandler</c>, so a cancelled synchronous <c>ReadAsString</c> on its response body
/// ends promptly with <see cref="OperationCanceledException"/> carrying the caller's token and leaves the named client
/// usable for subsequent requests.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NamedClientSyncReadCancelWireTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Named_client_sync_ReadAsString_cancels_promptly_and_serves_the_next_request()
    {
        await using var peer = new StallingPeer();
        var services = new ServiceCollection();
        _ = TestClients.Add(services, "sync-cancel");
        await using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredKeyedService<HttpPipeline>("sync-cancel");

        using var response = await RunBlockingAsync(() => pipeline.Send(Request.Get(peer.Url("/stall").AbsoluteUri), Ct));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var watch = Stopwatch.StartNew();
        var readTask = RunBlockingAsync(() => response.Body.ReadAsString(cts.Token));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask.WaitAsync(TimeSpan.FromMilliseconds(2500), Ct));
        watch.Stop();

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.True(
            watch.Elapsed < TimeSpan.FromMilliseconds(2000),
            $"DI named client sync ReadAsString took {watch.Elapsed.TotalMilliseconds:F0} ms");

        using var next = await RunBlockingAsync(() => pipeline.Send(Request.Get(peer.Url("/next").AbsoluteUri), Ct));
        Assert.Equal(200, next.Status.Code);
        Assert.Equal("next-ok", await RunBlockingAsync(() => next.Body.ReadAsString(Ct)));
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

    private sealed class StallingPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stopping = new();
        private readonly List<Task> _connections = [];
        private readonly Task _acceptLoop;

        public StallingPeer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUri = new Uri($"http://127.0.0.1:{port}/");
            _acceptLoop = AcceptLoopAsync();
        }

        public Uri BaseUri { get; }

        public Uri Url(string path) => new(BaseUri, path);

        public async ValueTask DisposeAsync()
        {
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
                var task = ServeAsync(client);
                lock (_connections)
                {
                    _connections.Add(task);
                }
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                while (!_stopping.IsCancellationRequested)
                {
                    var line = await ReadRequestLineAsync(stream, _stopping.Token);
                    if (line is null)
                    {
                        return;
                    }

                    if (line.Contains(" /next ", StringComparison.Ordinal))
                    {
                        var ok = Encoding.Latin1.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 7\r\n\r\nnext-ok");
                        await stream.WriteAsync(ok, _stopping.Token);
                        await stream.FlushAsync(_stopping.Token);
                        continue;
                    }

                    var stall = Encoding.Latin1.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 100\r\n\r\nhello");
                    await stream.WriteAsync(stall, _stopping.Token);
                    await stream.FlushAsync(_stopping.Token);
                    await Task.Delay(Timeout.InfiniteTimeSpan, _stopping.Token);
                    return;
                }
            }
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
