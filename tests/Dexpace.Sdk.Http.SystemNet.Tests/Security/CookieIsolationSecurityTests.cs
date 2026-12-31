// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using Dexpace.Sdk.Conformance.Wire;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Pipeline;
using Xunit;

namespace Dexpace.Sdk.Http.SystemNet.Tests.Security;

/// <summary>
/// Issue #182 (phase 13; TRANSPORT-29, TRANSPORT-15): a client shared across callers must never keep a cookie jar that leaks
/// one caller's <c>Set-Cookie</c> onto another caller's request. Every wire assertion reads the raw bytes the loopback server
/// received on both <c>SendAsync</c> and <c>Send</c>. Permanent.
/// </summary>
[Trait("Category", "Security")]
public sealed class CookieIsolationSecurityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("async")]
    [InlineData("sync")]
    public async Task Owned_client_does_not_store_or_replay_set_cookie_across_calls_and_preserves_caller_cookies(string face)
    {
        var replies = new Queue<LoopbackResponse>(
        [
            LoopbackResponse.Status(200, "OK", [new("Set-Cookie", "session=ALICE; Path=/")], body: "alice", keepAlive: true),
            LoopbackResponse.Ok("bob", keepAlive: true),
            LoopbackResponse.Ok("carol", keepAlive: true),
        ]);
        await using var server = LoopbackServer.Start(_ => replies.Dequeue());
        await using var transport = new SystemNetHttpClient();
        using var pipeline = DexpacePipeline.CreateDefault(transport);
        var url = server.Url("/session").AbsoluteUri;

        using (await SendAsync(pipeline, Request.Get(url).WithHeader("X-User", "alice"), face))
        {
        }

        using (await SendAsync(pipeline, Request.Get(url).WithHeader("X-User", "bob"), face))
        {
        }

        using (await SendAsync(pipeline, Request.Get(url).WithHeader("X-User", "carol").WithHeader("Cookie", "caller=1"), face))
        {
        }

        Assert.Equal(3, server.Requests.Count);

        var bob = server.Requests[1];
        Assert.Equal("bob", bob.Header("X-User"));
        Assert.Empty(bob.HeaderValues("Cookie"));
        Assert.DoesNotContain("session=ALICE", bob.RawText, StringComparison.Ordinal);

        var carol = server.Requests[2];
        Assert.Equal("carol", carol.Header("X-User"));
        Assert.Equal("caller=1", carol.Header("Cookie"));
        Assert.DoesNotContain("session=ALICE", carol.RawText, StringComparison.Ordinal);
    }

    [Fact]
    public void Handler_constructor_rejects_sockets_handler_with_use_cookies_enabled_without_mutating_it()
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };

        var ex = Assert.Throws<ArgumentException>(() => new SystemNetHttpClient(handler));

        Assert.Equal("handler", ex.ParamName);
        Assert.Contains("UseCookies", ex.Message, StringComparison.Ordinal);
        Assert.True(handler.UseCookies, "the check must not mutate the caller's handler");
    }

    [Fact]
    public void Handler_constructor_rejects_http_client_handler_with_use_cookies_enabled_without_mutating_it()
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };

        var ex = Assert.Throws<ArgumentException>(() => new SystemNetHttpClient(handler));

        Assert.Equal("handler", ex.ParamName);
        Assert.Contains("UseCookies", ex.Message, StringComparison.Ordinal);
        Assert.True(handler.UseCookies, "the check must not mutate the caller's handler");
    }

    [Fact]
    public async Task Handler_constructor_accepts_cookie_storing_handlers_when_AllowCookies_is_true_and_replays_set_cookie()
    {
        var replies = new Queue<LoopbackResponse>(
        [
            LoopbackResponse.Status(200, "OK", [new("Set-Cookie", "session=OPTEDIN; Path=/")], body: "first", keepAlive: true),
            LoopbackResponse.Ok("second", keepAlive: true),
        ]);
        await using var server = LoopbackServer.Start(_ => replies.Dequeue());
        var optIn = new SystemNetHttpClientOptions { AllowCookies = true };
        using var socketsHandler = SystemNetHttpClient.CreatePrimaryHandler(optIn);
        using var clientHandler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = true };

        Assert.True(socketsHandler.UseCookies);
        await using var viaClientHandler = new SystemNetHttpClient(clientHandler, optIn);
        await using var viaSockets = new SystemNetHttpClient(socketsHandler, optIn);
        using var pipeline = DexpacePipeline.CreateDefault(viaSockets);
        var url = server.Url("/opt-in").AbsoluteUri;

        using (await pipeline.SendAsync(Request.Get(url), Ct))
        {
        }

        using (await pipeline.SendAsync(Request.Get(url), Ct))
        {
        }

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("session=OPTEDIN", server.Requests[1].Header("Cookie"));
    }

    [Fact]
    public async Task Owned_client_replays_set_cookie_when_AllowCookies_is_true()
    {
        var replies = new Queue<LoopbackResponse>(
        [
            LoopbackResponse.Status(200, "OK", [new("Set-Cookie", "session=OWNED; Path=/")], body: "first", keepAlive: true),
            LoopbackResponse.Ok("second", keepAlive: true),
        ]);
        await using var server = LoopbackServer.Start(_ => replies.Dequeue());
        await using var transport = new SystemNetHttpClient(new SystemNetHttpClientOptions { AllowCookies = true });
        using var pipeline = DexpacePipeline.CreateDefault(transport);
        var url = server.Url("/owned-opt-in").AbsoluteUri;

        using (await pipeline.SendAsync(Request.Get(url), Ct))
        {
        }

        using (await pipeline.SendAsync(Request.Get(url), Ct))
        {
        }

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("session=OWNED", server.Requests[1].Header("Cookie"));
    }

    [Fact]
    public void Borrowed_http_client_rejects_AllowCookies_true()
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

        var ex = Assert.Throws<ArgumentException>(() => new SystemNetHttpClient(client, new SystemNetHttpClientOptions { AllowCookies = true }));

        Assert.Equal("options", ex.ParamName);
        Assert.Contains("AllowCookies", ex.Message, StringComparison.Ordinal);
        Assert.Contains("TRANSPORT-15", ex.Message, StringComparison.Ordinal);
    }

    private static async Task<Dexpace.Sdk.Core.Http.Response.Response> SendAsync(HttpPipeline pipeline, Request request, string face) =>
        face == "async"
            ? await pipeline.SendAsync(request, Ct)
            : await Task.Run(() => pipeline.Send(request, Ct), Ct);
}
