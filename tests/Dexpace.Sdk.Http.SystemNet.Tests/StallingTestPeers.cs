// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Dexpace.Sdk.Http.SystemNet.Tests;

/// <summary>
/// Loopback TCP/TLS/HTTP2 test peers that deliver response headers and a partial body, then stall or trickle, so wire
/// tests can verify synchronous read cancellation (#148) and bounded error-body draining (#185) across plain HTTP/1.1,
/// TLS HTTP/1.1 (between records and mid-record), and multiplexed HTTP/2.
/// </summary>
internal static class StallingTestPeers
{
    internal const string NextBody = "next-ok";

    /// <summary>Creates a loopback HTTP/1.1 peer (plain TCP or ephemeral TLS).</summary>
    internal static LoopbackHttp1Peer StartHttp1(
        bool useTls,
        int statusCode,
        string reason,
        string initialPayload = "ok:he",
        int declaredLength = 100,
        bool stallMidTlsRecord = false,
        TimeSpan? trickleInterval = null) =>
        new(useTls, statusCode, reason, initialPayload, declaredLength, stallMidTlsRecord, trickleInterval);

    /// <summary>Creates a loopback h2c (prior-knowledge HTTP/2) peer.</summary>
    internal static LoopbackHttp2Peer StartHttp2(int statusCode = 200, string initialPayload = "ok:he") =>
        new(statusCode, initialPayload);

    /// <summary>Creates an ephemeral self-signed localhost/127.0.0.1 certificate valid for loopback TLS tests.</summary>
    internal static X509Certificate2 CreateLoopbackCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = request.CreateSelfSigned(now.AddHours(-1), now.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    internal static async Task<string?> ReadRequestLineAsync(Stream stream, CancellationToken token)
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

    internal sealed class LoopbackHttp1Peer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2? _certificate;
        private readonly byte[]? _certHash;
        private readonly int _statusCode;
        private readonly string _reason;
        private readonly string _initialPayload;
        private readonly int _declaredLength;
        private readonly bool _stallMidTlsRecord;
        private readonly TimeSpan? _trickleInterval;
        private readonly CancellationTokenSource _stopping = new();
        private readonly List<Task> _connections = [];
        private readonly Task _acceptLoop;

        internal LoopbackHttp1Peer(
            bool useTls,
            int statusCode,
            string reason,
            string initialPayload,
            int declaredLength,
            bool stallMidTlsRecord,
            TimeSpan? trickleInterval)
        {
            if (useTls)
            {
                _certificate = CreateLoopbackCertificate();
                _certHash = _certificate.GetCertHash();
            }

            _statusCode = statusCode;
            _reason = reason;
            _initialPayload = initialPayload;
            _declaredLength = declaredLength;
            _stallMidTlsRecord = stallMidTlsRecord;
            _trickleInterval = trickleInterval;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var scheme = useTls ? "https" : "http";
            BaseUri = new Uri($"{scheme}://127.0.0.1:{port}/");
            _acceptLoop = AcceptLoopAsync();
        }

        internal Uri BaseUri { get; }

        internal Uri Url(string path) => new(BaseUri, path);

        /// <summary>Builds a <see cref="SystemNetHttpClient"/> using the SDK's owned handler that trusts this peer's ephemeral TLS cert.</summary>
        internal SystemNetHttpClient CreateTransport(SystemNetHttpClientOptions? options = null)
        {
            if (_certHash is null)
            {
                return options is null ? new SystemNetHttpClient() : new SystemNetHttpClient(options);
            }

            var expected = _certHash;
            return new SystemNetHttpClient(
                handler => handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && cert.GetCertHash().SequenceEqual(expected),
                options ?? new SystemNetHttpClientOptions());
        }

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
            _certificate?.Dispose();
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
                var network = client.GetStream();
                if (_certificate is null)
                {
                    await ServeRequestsAsync(network, network);
                    return;
                }

                await using var ssl = new SslStream(network, leaveInnerStreamOpen: true);
                await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        ApplicationProtocols = [SslApplicationProtocol.Http11],
                    },
                    _stopping.Token);
                await ServeRequestsAsync(ssl, network);
            }
        }

        private async Task ServeRequestsAsync(Stream appStream, NetworkStream rawNetwork)
        {
            while (!_stopping.IsCancellationRequested)
            {
                var line = await ReadRequestLineAsync(appStream, _stopping.Token);
                if (line is null)
                {
                    return;
                }

                if (line.Contains(" /next ", StringComparison.Ordinal))
                {
                    var ok = Encoding.Latin1.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {NextBody.Length}\r\n\r\n{NextBody}");
                    await appStream.WriteAsync(ok, _stopping.Token);
                    await appStream.FlushAsync(_stopping.Token);
                    continue;
                }

                await ServeStallingOrTricklingAsync(appStream, rawNetwork);
                return;
            }
        }

        private async Task ServeStallingOrTricklingAsync(Stream appStream, NetworkStream rawNetwork)
        {
            var head = Encoding.Latin1.GetBytes(
                $"HTTP/1.1 {_statusCode} {_reason}\r\nContent-Type: text/plain\r\nContent-Length: {_declaredLength}\r\n\r\n");
            await appStream.WriteAsync(head, _stopping.Token);
            if (_initialPayload.Length > 0)
            {
                await appStream.WriteAsync(Encoding.UTF8.GetBytes(_initialPayload), _stopping.Token);
            }

            await appStream.FlushAsync(_stopping.Token);

            if (_trickleInterval is { } interval)
            {
                var one = new[] { (byte)'x' };
                for (var sent = _initialPayload.Length; sent < _declaredLength; sent++)
                {
                    await Task.Delay(interval, _stopping.Token);
                    await appStream.WriteAsync(one, _stopping.Token);
                    await appStream.FlushAsync(_stopping.Token);
                }

                return;
            }

            if (_stallMidTlsRecord && _certificate is not null)
            {
                // Write a partial TLS application-data record header (declaring 64 bytes) plus only 10 bytes of ciphertext
                // directly to the underlying TCP socket so SslStream blocks mid-record waiting for the remaining 54 bytes.
                byte[] partialRecord =
                [
                    0x17, 0x03, 0x03, 0x00, 0x40,
                    0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A,
                ];
                await rawNetwork.WriteAsync(partialRecord, _stopping.Token);
                await rawNetwork.FlushAsync(_stopping.Token);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, _stopping.Token);
        }
    }

    internal sealed class LoopbackHttp2Peer : IAsyncDisposable
    {
        private static readonly byte[] s_clientPreface = Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");
        private static readonly byte[] s_emptySettings = [0, 0, 0, 0x04, 0x00, 0, 0, 0, 0];
        private static readonly byte[] s_settingsAck = [0, 0, 0, 0x04, 0x01, 0, 0, 0, 0];

        private readonly TcpListener _listener;
        private readonly int _statusCode;
        private readonly byte[] _initialPayload;
        private readonly CancellationTokenSource _stopping = new();
        private readonly ConcurrentQueue<int> _rstStreams = new();
        private readonly TaskCompletionSource<int> _firstRstStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Task> _connections = [];
        private readonly Task _acceptLoop;
        private int _connectionCount;
        private int _requestCount;

        internal LoopbackHttp2Peer(int statusCode, string initialPayload)
        {
            _statusCode = statusCode;
            _initialPayload = Encoding.UTF8.GetBytes(initialPayload);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUri = new Uri($"http://127.0.0.1:{port}/");
            _acceptLoop = AcceptLoopAsync();
        }

        internal Uri BaseUri { get; }

        internal int ConnectionCount => Volatile.Read(ref _connectionCount);

        internal Task<int> FirstRstStream => _firstRstStream.Task;

        internal IReadOnlyCollection<int> RstStreams => [.. _rstStreams];

        internal Uri Url(string path) => new(BaseUri, path);

        /// <summary>Builds a <see cref="SystemNetHttpClient"/> over <see cref="SystemNetHttpClient.CreatePrimaryHandler"/> forcing prior-knowledge HTTP/2.</summary>
        internal static SystemNetHttpClient CreateHttp2Transport(out IDisposable handlerOwner)
        {
#pragma warning disable CA2000 // ForceHttp2Handler disposes its inner handler and is returned via handlerOwner.
            var forceH2 = new ForceHttp2Handler(SystemNetHttpClient.CreatePrimaryHandler(new SystemNetHttpClientOptions()));
#pragma warning restore CA2000
            handlerOwner = forceH2;
            return new SystemNetHttpClient(forceH2, new SystemNetHttpClientOptions());
        }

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
                Interlocked.Increment(ref _connectionCount);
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
                var preface = new byte[s_clientPreface.Length];
                await ReadExactAsync(stream, preface, _stopping.Token);
                if (!preface.AsSpan().SequenceEqual(s_clientPreface))
                {
                    return;
                }

                await stream.WriteAsync(s_emptySettings, _stopping.Token);
                await stream.FlushAsync(_stopping.Token);

                var header = new byte[9];
                while (!_stopping.IsCancellationRequested)
                {
                    if (!await TryReadExactAsync(stream, header, _stopping.Token))
                    {
                        return;
                    }

                    var length = (header[0] << 16) | (header[1] << 8) | header[2];
                    var type = header[3];
                    var flags = header[4];
                    var streamId = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5, 4)) & 0x7FFF_FFFF;
                    var payload = length == 0 ? [] : new byte[length];
                    if (length > 0)
                    {
                        await ReadExactAsync(stream, payload, _stopping.Token);
                    }

                    await HandleFrameAsync(stream, type, flags, streamId, payload);
                }
            }
        }

        private async Task HandleFrameAsync(NetworkStream stream, byte type, byte flags, int streamId, byte[] payload)
        {
            switch (type)
            {
                case 0x04 when (flags & 0x01) == 0:
                    await stream.WriteAsync(s_settingsAck, _stopping.Token);
                    await stream.FlushAsync(_stopping.Token);
                    break;
                case 0x06 when (flags & 0x01) == 0:
                    await WriteFrameAsync(stream, 0x06, 0x01, 0, payload);
                    break;
                case 0x03:
                    _rstStreams.Enqueue(streamId);
                    _firstRstStream.TrySetResult(streamId);
                    break;
                case 0x01:
                    await RespondToStreamAsync(stream, streamId);
                    break;
            }
        }

        private async Task RespondToStreamAsync(NetworkStream stream, int streamId)
        {
            var ordinal = Interlocked.Increment(ref _requestCount);
            if (ordinal == 1)
            {
                await WriteFrameAsync(stream, 0x01, 0x04, streamId, EncodeStatusHeader(_statusCode));
                await WriteFrameAsync(stream, 0x00, 0x00, streamId, _initialPayload);
                return;
            }

            await WriteFrameAsync(stream, 0x01, 0x04, streamId, [0x88]);
            await WriteFrameAsync(stream, 0x00, 0x01, streamId, Encoding.ASCII.GetBytes(NextBody));
        }

        private static byte[] EncodeStatusHeader(int statusCode)
        {
            if (statusCode == 200)
            {
                return [0x88];
            }

            // Literal header field without indexing: static index 8 (:status) + ASCII value.
            var text = Encoding.ASCII.GetBytes(statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var block = new byte[2 + text.Length];
            block[0] = 0x08;
            block[1] = (byte)text.Length;
            text.CopyTo(block, 2);
            return block;
        }

        private async Task WriteFrameAsync(NetworkStream stream, byte type, byte flags, int streamId, byte[] payload)
        {
            var frame = new byte[9 + payload.Length];
            frame[0] = (byte)(payload.Length >> 16);
            frame[1] = (byte)(payload.Length >> 8);
            frame[2] = (byte)payload.Length;
            frame[3] = type;
            frame[4] = flags;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5, 4), streamId & 0x7FFF_FFFF);
            payload.CopyTo(frame, 9);
            await stream.WriteAsync(frame, _stopping.Token);
            await stream.FlushAsync(_stopping.Token);
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
        {
            if (!await TryReadExactAsync(stream, buffer, token))
            {
                throw new EndOfStreamException();
            }
        }

        private static async Task<bool> TryReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
                if (n == 0)
                {
                    return false;
                }

                offset += n;
            }

            return true;
        }

        private sealed class ForceHttp2Handler(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                request.Version = HttpVersion.Version20;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
                return base.SendAsync(request, cancellationToken);
            }
        }
    }
}
