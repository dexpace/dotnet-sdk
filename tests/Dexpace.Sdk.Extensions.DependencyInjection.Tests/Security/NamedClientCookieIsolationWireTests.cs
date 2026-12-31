// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using Dexpace.Sdk.Conformance.Wire;
using Dexpace.Sdk.Core.Client;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dexpace.Sdk.Extensions.DependencyInjection.Tests.Security;

/// <summary>
/// Issue #182 (phase 13; TRANSPORT-29): the named client built by <c>AddDexpaceClient</c> disables cookies on its primary
/// handler by default so a <c>Set-Cookie</c> answered to one caller is never sent with another caller's request, on both
/// <c>SendAsync</c> and <c>Send</c>. Every assertion reads the raw bytes the loopback server received. Permanent.
/// </summary>
[Trait("Category", "Security")]
public sealed class NamedClientCookieIsolationWireTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("async")]
    [InlineData("sync")]
    public async Task Named_client_does_not_store_or_replay_set_cookie_across_calls_and_preserves_caller_cookies(string face)
    {
        var replies = new Queue<LoopbackResponse>(
        [
            LoopbackResponse.Status(200, "OK", [new("Set-Cookie", "session=ALICE; Path=/")], body: "alice", keepAlive: true),
            LoopbackResponse.Ok("bob", keepAlive: true),
            LoopbackResponse.Ok("carol", keepAlive: true),
        ]);
        await using var server = LoopbackServer.Start(_ => replies.Dequeue());
        var services = new ServiceCollection();
        _ = TestClients.Add(services, "kit");
        await using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredKeyedService<HttpPipeline>("kit");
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
    public async Task A_substituted_cookie_storing_primary_fails_resolution_and_contacts_no_server()
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok("ok"));
        var services = new ServiceCollection();
        var builder = TestClients.Add(services, "kit");
        _ = builder.HttpClient.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        await using var provider = services.BuildServiceProvider();

        var failure = Assert.Throws<ArgumentException>(() => provider.GetRequiredKeyedService<IAsyncHttpClient>("kit"));

        Assert.Contains("UseCookies", failure.Message, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Named_client_replays_set_cookie_when_opted_in_via_ConfigureTransport()
    {
        var replies = new Queue<LoopbackResponse>(
        [
            LoopbackResponse.Status(200, "OK", [new("Set-Cookie", "session=DIOPT; Path=/")], body: "first", keepAlive: true),
            LoopbackResponse.Ok("second", keepAlive: true),
        ]);
        await using var server = LoopbackServer.Start(_ => replies.Dequeue());
        var services = new ServiceCollection();
        _ = TestClients.Add(services, "kit").ConfigureTransport(o => o with { AllowCookies = true });
        await using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredKeyedService<HttpPipeline>("kit");
        var url = server.Url("/di-opt-in").AbsoluteUri;

        using (await pipeline.SendAsync(Request.Get(url), Ct))
        {
        }

        using (await pipeline.SendAsync(Request.Get(url), Ct))
        {
        }

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("session=DIOPT", server.Requests[1].Header("Cookie"));
    }

    private static async Task<Dexpace.Sdk.Core.Http.Response.Response> SendAsync(HttpPipeline pipeline, Request request, string face) =>
        face == "async"
            ? await pipeline.SendAsync(request, Ct)
            : await Task.Run(() => pipeline.Send(request, Ct), Ct);
}
