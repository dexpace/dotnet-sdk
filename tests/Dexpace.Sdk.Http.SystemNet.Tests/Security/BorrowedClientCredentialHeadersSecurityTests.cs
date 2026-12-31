// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Net.Http.Headers;
using Dexpace.Sdk.Conformance.Wire;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Http.Response;
using Dexpace.Sdk.Core.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SystemHttpClient = System.Net.Http.HttpClient;

namespace Dexpace.Sdk.Http.SystemNet.Tests.Security;

/// <summary>
/// Issue #186 (phase 13; REDIR-7, REDIR-9, XCUT-17, XCUT-18, TRANSPORT-15, TRANSPORT-21, ASYNC-1): a borrowed
/// <c>HttpClient</c> stamps its <c>DefaultRequestHeaders</c> onto every request below <c>RedirectPolicy</c>, so a
/// credential header left there leaks on a cross-origin redirect. Every borrowed constructor refuses credential default
/// headers up front without mutating the client or echoing values, and both <c>ExecuteAsync</c> (faulted task) and
/// <c>Execute</c> re-check before each send so post-construction mutation cannot bypass the guard. Permanent.
/// </summary>
[Trait("Category", "Security")]
public sealed class BorrowedClientCredentialHeadersSecurityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string, string> CredentialHeaderCases => new()
    {
        { "auth-typed", "Authorization", "SECRET-TYPED-AUTH" },
        { "auth-raw", "Authorization", "SECRET-RAW-AUTH" },
        { "auth-lower", "Authorization", "SECRET-LOWER-AUTH" },
        { "auth-unparseable", "Authorization", "SECRET-UNPARSEABLE-AUTH" },
        { "proxy-typed", "Proxy-Authorization", "U0VDUkVULVBSWFlQ" },
        { "proxy-raw", "Proxy-Authorization", "SECRET-PROXY-RAW" },
        { "proxy-lower", "Proxy-Authorization", "SECRET-PROXY-LOWER" },
        { "cookie-raw", "Cookie", "SECRET-COOKIE-RAW" },
        { "cookie-lower", "Cookie", "SECRET-COOKIE-LOWER" },
    };

    [Theory]
    [InlineData("async")]
    [InlineData("sync")]
    public async Task Borrowed_client_with_default_authorization_is_refused_before_any_cross_origin_redirect_can_leak(string face)
    {
        await using var foreign = LoopbackServer.Start(LoopbackResponse.Ok("leaked"));
        await using var origin = LoopbackServer.Start(LoopbackResponse.Redirect(302, foreign.Url("/landing").AbsoluteUri));
        using var client = NewBorrowedClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer TOKEN");

        var ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using var transport = new SystemNetHttpClient(client);
            using var pipeline = DexpacePipeline.CreateDefault(transport);
            using var response = await SendAsync(pipeline, Request.Get(origin.Url("/start").AbsoluteUri), face);
        });

        Assert.Equal("client", ex.ParamName);
        AssertCredentialRefusalMessage(ex.Message, "Authorization", "TOKEN");
        Assert.Empty(origin.Requests);
        Assert.Empty(foreign.Requests);
        Assert.True(client.DefaultRequestHeaders.Contains("Authorization"), "TRANSPORT-15: must not mutate DefaultRequestHeaders");
        Assert.Equal("Bearer TOKEN", Assert.Single(client.DefaultRequestHeaders.GetValues("Authorization")));
    }

    [Theory]
    [MemberData(nameof(CredentialHeaderCases))]
    public void All_borrowed_constructors_reject_credential_default_headers_without_mutation_or_secret_echo(
        string headerKind,
        string expectedName,
        string secret)
    {
        using var client = NewBorrowedClient();
        var originalValue = AddCredentialHeader(client, headerKind, secret);
        if (headerKind == "auth-unparseable")
        {
            Assert.Null(client.DefaultRequestHeaders.Authorization);
        }

        var factories = new Func<SystemNetHttpClient>[]
        {
            () => new SystemNetHttpClient(client),
            () => new SystemNetHttpClient(client, NullLogger.Instance),
            () => new SystemNetHttpClient(client, new SystemNetHttpClientOptions()),
        };

        foreach (var create in factories)
        {
            var ex = Assert.Throws<ArgumentException>(create);
            Assert.Equal("client", ex.ParamName);
            AssertCredentialRefusalMessage(ex.Message, expectedName, secret);
            Assert.True(client.DefaultRequestHeaders.Contains(expectedName), "TRANSPORT-15: must not mutate DefaultRequestHeaders");
            Assert.Equal(originalValue, Assert.Single(client.DefaultRequestHeaders.GetValues(expectedName)));
        }
    }

    [Fact]
    public void Borrowed_constructor_names_every_present_credential_header_without_echoing_any_secret()
    {
        using var client = NewBorrowedClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "MULTI-AUTH-SECRET");
        client.DefaultRequestHeaders.ProxyAuthorization = new AuthenticationHeaderValue("Basic", "TVVMVEktUFJPWFk=");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "sid=MULTI-COOKIE-SECRET");

        var ex = Assert.Throws<ArgumentException>(() => new SystemNetHttpClient(client));

        Assert.Equal("client", ex.ParamName);
        AssertCredentialRefusalMessage(ex.Message, "Authorization", "MULTI-AUTH-SECRET");
        AssertCredentialRefusalMessage(ex.Message, "Proxy-Authorization", "TVVMVEktUFJPWFk=");
        AssertCredentialRefusalMessage(ex.Message, "Cookie", "MULTI-COOKIE-SECRET");
        Assert.True(client.DefaultRequestHeaders.Contains("Authorization"));
        Assert.True(client.DefaultRequestHeaders.Contains("Proxy-Authorization"));
        Assert.True(client.DefaultRequestHeaders.Contains("Cookie"));
    }

    [Theory]
    [MemberData(nameof(CredentialHeaderCases))]
    public async Task Post_construction_mutation_faults_ExecuteAsync_task_without_sync_throw_or_network_io(
        string headerKind,
        string expectedName,
        string secret)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok("should-not-reach"));
        using var client = NewBorrowedClient();
        await using var transport = new SystemNetHttpClient(client);
        var originalValue = AddCredentialHeader(client, headerKind, secret);

        Task<Response>? task = null;
        var syncThrown = Record.Exception(() =>
        {
            task = transport.ExecuteAsync(Request.Get(server.Url("/target").AbsoluteUri), RequestOptions.Empty, Ct);
        });

        Assert.Null(syncThrown);
        Assert.NotNull(task);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => task!);
        AssertCredentialRefusalMessage(ex.Message, expectedName, secret);
        Assert.Empty(server.Requests);
        Assert.Equal(originalValue, Assert.Single(client.DefaultRequestHeaders.GetValues(expectedName)));
    }

    [Theory]
    [MemberData(nameof(CredentialHeaderCases))]
    public async Task Post_construction_mutation_throws_InvalidOperationException_on_sync_Execute_without_network_io(
        string headerKind,
        string expectedName,
        string secret)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok("should-not-reach"));
        using var client = NewBorrowedClient();
        await using var transport = new SystemNetHttpClient(client);
        var originalValue = AddCredentialHeader(client, headerKind, secret);

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            using var response = transport.Execute(Request.Get(server.Url("/target").AbsoluteUri), RequestOptions.Empty, Ct);
        });

        AssertCredentialRefusalMessage(ex.Message, expectedName, secret);
        Assert.Empty(server.Requests);
        Assert.Equal(originalValue, Assert.Single(client.DefaultRequestHeaders.GetValues(expectedName)));
    }

    [Theory]
    [InlineData("async", false)]
    [InlineData("sync", false)]
    [InlineData("async", true)]
    [InlineData("sync", true)]
    public async Task Post_construction_mutation_blocks_cross_origin_redirect_without_contacting_foreign_origin(
        string face,
        bool mutateMidRedirect)
    {
        const string Secret = "POST-CTOR-REDIRECT-SECRET";
        await using var foreign = LoopbackServer.Start(LoopbackResponse.Ok("leaked"));
        using var client = NewBorrowedClient();
        await using var origin = LoopbackServer.Start(_ =>
        {
            if (mutateMidRedirect)
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {Secret}");
            }

            return LoopbackResponse.Redirect(302, foreign.Url("/landing").AbsoluteUri);
        });
        await using var transport = new SystemNetHttpClient(client);
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        if (!mutateMidRedirect)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var response = await SendAsync(pipeline, Request.Get(origin.Url("/start").AbsoluteUri), face);
        });

        AssertCredentialRefusalMessage(ex.Message, "Authorization", Secret);
        Assert.Empty(foreign.Requests);
        Assert.Equal(mutateMidRedirect ? 1 : 0, origin.Requests.Count);
        Assert.True(client.DefaultRequestHeaders.Contains("Authorization"));
    }

    [Theory]
    [InlineData("async")]
    [InlineData("sync")]
    public async Task Non_credential_default_headers_on_borrowed_client_are_accepted_and_sent(string face)
    {
        await using var server = LoopbackServer.Start(LoopbackResponse.Ok("ok"), LoopbackResponse.Ok("ok"));
        using var client = NewBorrowedClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "dexpace-borrowed-test/1.0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Custom", "custom-value");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        await using var viaLogger = new SystemNetHttpClient(client, NullLogger.Instance);
        await using var viaOptions = new SystemNetHttpClient(client, new SystemNetHttpClientOptions());
        await using var transport = new SystemNetHttpClient(client);

        // Direct transport send preserves User-Agent, X-Custom, and Accept from DefaultRequestHeaders.
        using (var direct = face == "async"
            ? await transport.ExecuteAsync(Request.Get(server.Url("/direct").AbsoluteUri), RequestOptions.Empty, Ct)
            : await Task.Run(() => transport.Execute(Request.Get(server.Url("/direct").AbsoluteUri), RequestOptions.Empty, Ct), Ct))
        {
            Assert.Equal(Status.Ok, direct.Status);
        }

        // Pipeline send also succeeds (UserAgentPolicy stamps its own User-Agent; X-Custom and Accept travel from defaults).
        using var pipeline = DexpacePipeline.CreateDefault(transport);
        using (var viaPipeline = await SendAsync(pipeline, Request.Get(server.Url("/pipeline").AbsoluteUri), face))
        {
            Assert.Equal(Status.Ok, viaPipeline.Status);
        }

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("dexpace-borrowed-test/1.0", server.Requests[0].Header("User-Agent"));
        Assert.Equal("custom-value", server.Requests[0].Header("X-Custom"));
        Assert.Equal("application/json", server.Requests[0].Header("Accept"));
        Assert.Equal("custom-value", server.Requests[1].Header("X-Custom"));
        Assert.Equal("application/json", server.Requests[1].Header("Accept"));
    }

    private static SystemHttpClient NewBorrowedClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false });

    private static string AddCredentialHeader(SystemHttpClient client, string kind, string secret)
    {
        switch (kind)
        {
            case "auth-typed":
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                return $"Bearer {secret}";
            case "auth-raw":
                var authRaw = $"Bearer {secret}";
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authRaw);
                return authRaw;
            case "auth-lower":
                var authLower = $"Bearer {secret}";
                client.DefaultRequestHeaders.TryAddWithoutValidation("authorization", authLower);
                return authLower;
            case "auth-unparseable":
                var unparseable = $":::invalid-scheme {secret}";
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", unparseable);
                return unparseable;
            case "proxy-typed":
                client.DefaultRequestHeaders.ProxyAuthorization = new AuthenticationHeaderValue("Basic", secret);
                return $"Basic {secret}";
            case "proxy-raw":
                var proxyRaw = $"Basic {secret}";
                client.DefaultRequestHeaders.TryAddWithoutValidation("Proxy-Authorization", proxyRaw);
                return proxyRaw;
            case "proxy-lower":
                var proxyLower = $"Basic {secret}";
                client.DefaultRequestHeaders.TryAddWithoutValidation("proxy-authorization", proxyLower);
                return proxyLower;
            case "cookie-raw":
                var cookieRaw = $"session={secret}";
                client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", cookieRaw);
                return cookieRaw;
            case "cookie-lower":
                var cookieLower = $"session={secret}";
                client.DefaultRequestHeaders.TryAddWithoutValidation("cookie", cookieLower);
                return cookieLower;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown header test case.");
        }
    }

    private static void AssertCredentialRefusalMessage(string message, string expectedHeader, string secretValue)
    {
        Assert.Contains(expectedHeader, message, StringComparison.Ordinal);
        Assert.Contains("RedirectPolicy", message, StringComparison.Ordinal);
        Assert.Contains("BearerTokenAuthPolicy", message, StringComparison.Ordinal);
        Assert.Contains("BasicAuthPolicy", message, StringComparison.Ordinal);
        Assert.Contains("ApiKeyAuthPolicy", message, StringComparison.Ordinal);
        Assert.Contains("MultiSchemeAuthPolicy", message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretValue, message, StringComparison.Ordinal);
    }

    private static async Task<Response> SendAsync(HttpPipeline pipeline, Request request, string face) =>
        face == "async"
            ? await pipeline.SendAsync(request, Ct)
            : await Task.Run(() => pipeline.Send(request, Ct), Ct);
}
