// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

#pragma warning disable CA2000 // The messages and bodies under test are released by the assertions.

using System.Net;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Http.Response;
using Dexpace.Sdk.Core.Serialization;
using Dexpace.Sdk.TestSupport.Serialization;
using Xunit;
using SystemHttpClient = System.Net.Http.HttpClient;

namespace Dexpace.Sdk.Http.SystemNet.Tests;

/// <summary>
/// The transport's response body: BODY-15 (the message is released once however the body is disposed), BODY-14 (a second
/// open returns the same stream) and design P3b-11 (a read after dispose throws <see cref="StreamClosedException"/>,
/// whether or not the body was opened before). In-process handler, no socket.
/// </summary>
[Trait("Category", "Unit")]
public sealed class HttpResponseMessageBodyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class TrackingContent : HttpContent
    {
        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(new byte[] { 1, 2, 3 }, Token).AsTask();

        // The synchronous serialisation a content type must provide for HttpContent.ReadAsStream (phase 7b).
        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            stream.Write([1, 2, 3]);

        protected override bool TryComputeLength(out long length)
        {
            length = 3;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref _disposals);
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ContentHandler(TrackingContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class TextHandler(string text) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
    }

    private static async Task<(Response Response, TrackingContent Content)> SendAsync()
    {
        var content = new TrackingContent();
        var transport = new SystemNetHttpClient(new SystemHttpClient(new ContentHandler(content)));
        var response = await transport.ExecuteAsync(Request.Get("https://example.test/"), Token);
        return (response, content);
    }

    [Fact]
    public async Task The_message_is_disposed_once_across_Dispose_and_DisposeAsync()
    {
        var (response, content) = await SendAsync();

        response.Body.Dispose();
        await response.Body.DisposeAsync();
        response.Dispose();
        await response.DisposeAsync();

        Assert.Equal(1, content.Disposals);
    }

    [Fact]
    public async Task A_read_after_dispose_throws_StreamClosedException()
    {
        var (response, _) = await SendAsync();
        await response.Body.DisposeAsync();

        await Assert.ThrowsAsync<StreamClosedException>(() => response.Body.OpenReadAsync(Token));
    }

    [Fact]
    public async Task A_read_then_dispose_then_read_reports_closed()
    {
        // BODY-14 (phase 11): the handle left with the body, whether or not it was opened first (it used to report "consumed").
        var (response, _) = await SendAsync();
        _ = await response.Body.ReadAsBytesAsync(Token);
        response.Dispose();

        var ex = await Assert.ThrowsAsync<StreamClosedException>(() => response.Body.OpenReadAsync(Token));

        // The transport repeats the core body's message verbatim; Core owns the text.
        var core = ResponseBody.FromBytes(new byte[] { 1 });
        _ = await core.OpenReadAsync(Token);
        core.Dispose();
        var coreEx = await Assert.ThrowsAsync<StreamClosedException>(() => core.OpenReadAsync(Token));
        Assert.Equal(coreEx.Message, ex.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_open_returns_the_same_stream(bool syncFirst)
    {
        // BODY-14, HTTP-41: the read handle is obtained once and requested again as the same handle, in either order of the forms.
        var (response, content) = await SendAsync();

        var first = syncFirst ? response.Body.OpenRead(Token) : await response.Body.OpenReadAsync(Token);
        var second = syncFirst ? await response.Body.OpenReadAsync(Token) : response.Body.OpenRead(Token);

        Assert.Same(first, second);
        Assert.Equal(0, content.Disposals);
        response.Dispose();
        Assert.Equal(1, content.Disposals);
    }

    [Fact]
    public async Task A_never_read_body_releases_the_message()
    {
        var (response, content) = await SendAsync();

        await response.DisposeAsync();

        Assert.Equal(1, content.Disposals);
    }

    // ── The synchronous open (phase 7b; P3a-5 left it to the transport) ──────────────────────────────────────────

    [Fact]
    public async Task OpenRead_returns_the_content_stream_synchronously()
    {
        var (response, _) = await SendAsync();

        using var stream = response.Body.OpenRead(Token);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        Assert.Equal(new byte[] { 1, 2, 3 }, copy.ToArray());
        response.Dispose();
    }

    [Fact]
    public async Task OpenRead_and_OpenReadAsync_share_one_handle_in_either_order()
    {
        var (first, _) = await SendAsync();
        var opened = first.Body.OpenRead(Token);
        Assert.Same(opened, await first.Body.OpenReadAsync(Token));
        first.Dispose();

        var (second, _) = await SendAsync();
        var openedAsync = await second.Body.OpenReadAsync(Token);
        Assert.Same(openedAsync, second.Body.OpenRead(Token));
        second.Dispose();
    }

    [Fact]
    public async Task OpenRead_after_dispose_throws_StreamClosedException_before_and_after_a_read()
    {
        var (disposed, _) = await SendAsync();
        await disposed.Body.DisposeAsync();
        Assert.Throws<StreamClosedException>(() => disposed.Body.OpenRead(Token));

        var (read, _) = await SendAsync();
        _ = read.Body.ReadAsBytes(Token);
        read.Dispose();
        Assert.Throws<StreamClosedException>(() => read.Body.OpenRead(Token));
    }

    [Fact]
    public async Task ReadValue_decodes_the_transport_body_synchronously()
    {
        // Phase 7a's synchronous typed reader over the reference transport: it needs the OpenRead above (7a handed it to 8b).
        using var transport = new SystemNetHttpClient(new SystemHttpClient(new TextHandler("ok:widget")));
        using var response = await transport.ExecuteAsync(Request.Get("https://example.test/"), Token);
        var serde = new Utf8LiteralSerde();

        var value = response.Body.ReadValue<string>(serde, Token);

        Assert.Equal("widget", value);
        Assert.Equal(1, serde.StreamReads);
        Assert.Throws<StreamClosedException>(() => response.Body.OpenRead(Token));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("array")]
    public async Task Disposing_the_body_cancels_an_in_flight_async_read_before_disposing_the_native_message(string overload)
    {
        var events = new List<string>();
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = new OrderingContent(events, readEntered);
        using var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        using var body = new HttpResponseMessageBody(message);

        var stream = await body.OpenReadAsync(Token);
#pragma warning disable CA1835 // The byte[] ReadAsync overload is explicitly under test beside the Memory<byte> overload.
        var read = overload == "memory"
            ? stream.ReadAsync(new byte[4].AsMemory(), Token).AsTask()
            : stream.ReadAsync(new byte[4], 0, 4, Token);
#pragma warning restore CA1835
        await readEntered.Task.WaitAsync(Token);

        body.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Token));
        Assert.Equal(["cancel", "content-dispose"], events);
    }

    private sealed class OrderingContent(List<string> events, TaskCompletionSource readEntered) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new RecordingCancelStream(events, readEntered));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (events)
                {
                    events.Add("content-dispose");
                }
            }

            base.Dispose(disposing);
        }
    }

    private sealed class RecordingCancelStream(List<string> events, TaskCompletionSource readEntered) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var reg = cancellationToken.Register(() =>
            {
                lock (events)
                {
                    events.Add("cancel");
                }
            });
            readEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
