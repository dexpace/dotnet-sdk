// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using Dexpace.Sdk.Core.Configuration;
using Dexpace.Sdk.Core.Diagnostics;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Common;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Http.Response;
using Dexpace.Sdk.Core.Operations;
using Dexpace.Sdk.Core.Serialization;
using Dexpace.Sdk.TestSupport.Serialization;
using Dexpace.Sdk.TestSupport.Transports;
using Xunit;

namespace Dexpace.Sdk.Core.Tests.Security;

/// <summary>
/// Issue #184 (OBS-11, OBS-15, OBS-16, XCUT-19): an authority-less scheme-prefixed URL such as
/// <c>https:/user:PASSWORD@h.example/x</c> or <c>https:user:PASSWORD@h.example/x</c> has no <c>//</c> delimiter, so
/// <see cref="UrlRedactor"/> and <c>SuccessDeserializingHandler</c> must never return or resolve its credentials
/// verbatim. Permanent: never delete or loosen a test in this class.
/// </summary>
[Trait("Category", "Security")]
public sealed class UrlRedactionAuthoritylessTests
{
    private const string Sentinel = "[malformed url]";

    private static readonly UrlRedactor s_default = new();

    public static TheoryData<string> LeakyUrls =>
    [
        "https:/user:PASSWORD@h.example/x",
        "https:user:PASSWORD@h.example/x",
        "http:/u:PASSWORD@h?q=1",
        "http:u:PASSWORD@h?q=1",
        "https:/u:PASSWORD@h#frag",
        "ftp:/u:PASSWORD@h",
        "ftp:u:PASSWORD@h",
        "foo:user:PASSWORD@h.example/x",
        "foo:/user:PASSWORD@h.example/x",
        "mailto:user:PASSWORD@example.com",
        "HTTPS:/user:PASSWORD@h.example/x",
    ];

    public static TheoryData<string> LeakyHeaderValues =>
    [
        "https:/user:PASSWORD@h.example/x",
        "https:user:PASSWORD@h.example/x",
        "http:/u:PASSWORD@h?q=SECRET",
        "http:u:PASSWORD@h?q=SECRET",
        "https:/u:PASSWORD@h#frag=SECRET",
        "ftp:/u:PASSWORD@h",
        "ftp:u:PASSWORD@h",
        "foo:user:PASSWORD@h.example/x",
        "foo:/user:PASSWORD@h.example/x",
        "https:\\user:PASSWORD@h.example/x",
        " https:/user:PASSWORD@h.example/x",
        "\thttps:/user:PASSWORD@h.example/x",
        "htt\tps:/user:PASSWORD@h.example/x",
    ];

    public static TheoryData<string, string> LeakyRedirectLocations => new()
    {
        { "https://base.example/start", "https:/user:PASSWORD@h.example/x" },
        { "https://base.example/start", "https:user:PASSWORD@h.example/x" },
        { "http://base.example/start", "http:/u:PASSWORD@h?q=1" },
        { "http://base.example/start", "http:u:PASSWORD@h?q=1" },
        { "https://base.example/start", "foo:user:PASSWORD@h.example/x" },
        { "https://base.example/start", "\thttps:/user:PASSWORD@h.example/x" },
        { "https://base.example/start", "htt\tps:/user:PASSWORD@h.example/x" },
        { "https://base.example/start", "https:\\user:PASSWORD@h.example/x" },
    };

    [Theory]
    [MemberData(nameof(LeakyUrls))]
    public void Redact_string_returns_sentinel_for_authorityless_scheme_urls(string input)
    {
        var redacted = s_default.Redact(input);

        Assert.Equal(Sentinel, redacted);
        Assert.DoesNotContain("PASSWORD", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https:/h.example/x")]
    [InlineData("http:h.example/x")]
    [InlineData("ftp:/h.example/x")]
    public void Redact_string_returns_sentinel_for_authorityless_hierarchical_schemes_without_at(string input) =>
        Assert.Equal(Sentinel, s_default.Redact(input));

    [Theory]
    [InlineData("https:/user:PASSWORD@h.example/x", UriKind.Relative)]
    [InlineData("https:user:PASSWORD@h.example/x", UriKind.Relative)]
    [InlineData("http:/u:PASSWORD@h?q=1", UriKind.Relative)]
    [InlineData("http:u:PASSWORD@h?q=1", UriKind.Relative)]
    [InlineData("ftp:/u:PASSWORD@h", UriKind.Relative)]
    [InlineData("https:/u:PASSWORD@h#frag", UriKind.Relative)]
    [InlineData("foo:user:PASSWORD@h.example/x", UriKind.Absolute)]
    [InlineData(" foo:user:PASSWORD@h.example/x", UriKind.Absolute)]
    public void Redact_uri_returns_sentinel_for_authorityless_scheme_urls(string input, UriKind kind)
    {
        var redacted = s_default.Redact(new Uri(input, kind));

        Assert.Equal(Sentinel, redacted);
        Assert.DoesNotContain("PASSWORD", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(LeakyHeaderValues))]
    public void RedactHeaderValue_masks_credentials_without_returning_sentinel(string input)
    {
        var redacted = s_default.RedactHeaderValue(input);

        Assert.NotEqual(Sentinel, redacted);
        Assert.DoesNotContain("PASSWORD", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https:alice@h.example/x")]
    [InlineData("htt\tps:alice@h.example/x")]
    public void RedactHeaderValue_masks_username_only_authorityless_http_scheme(string input)
    {
        var redacted = s_default.RedactHeaderValue(input);

        Assert.NotEqual(Sentinel, redacted);
        Assert.DoesNotContain("alice", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https:/user:PASSWORD@h.example/x")]
    [InlineData("https:user:PASSWORD@h.example/x")]
    [InlineData("foo:user:PASSWORD@h.example/x")]
    public void Request_Get_exception_message_does_not_leak_password(string input)
    {
        var ex = Assert.Throws<ArgumentException>(() => Request.Get(input));

        Assert.DoesNotContain("PASSWORD", ex.Message, StringComparison.Ordinal);
        Assert.Contains(Sentinel, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https:/user:PASSWORD@h.example/x", UriKind.Relative)]
    [InlineData("https:user:PASSWORD@h.example/x", UriKind.Relative)]
    [InlineData("foo:user:PASSWORD@h.example/x", UriKind.Absolute)]
    public void OperationUrlComposer_and_BaseAddress_exceptions_do_not_leak_password(string input, UriKind kind)
    {
        var baseAddress = new Uri(input, kind);
        var descriptor = new OperationDescriptor { Method = Method.Get, PathTemplate = "/items" };

        var composerEx = Assert.Throws<ArgumentException>(() => descriptor.BuildRequest(baseAddress));
        var optionsEx = Assert.Throws<ArgumentException>(() => _ = new DexpaceClientOptions { BaseAddress = baseAddress });
        var requestEx = Assert.Throws<ArgumentException>(() => _ = new Request(Method.Get, baseAddress));

        foreach (var ex in new[] { composerEx, optionsEx, requestEx })
        {
            Assert.DoesNotContain("PASSWORD", ex.Message, StringComparison.Ordinal);
            Assert.Contains(Sentinel, ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(LeakyRedirectLocations))]
    public async Task SuccessDeserializingHandler_does_not_leak_password_from_authorityless_location(
        string requestUrl,
        string location)
    {
        var headers = new Headers.Builder().AddInbound("Location", location).Build();
        var request = Request.Get(requestUrl);
        var response = TestResponses.Create(Status.Found, request, headers, new CountingPayloadBody([]));

        var ex = await Assert.ThrowsAsync<DeserializationException>(
            async () => await ResponseHandlers.DeserializeOnSuccess<string>(new Utf8LiteralSerde())
                .HandleAsync(response, TestContext.Current.CancellationToken));

        Assert.DoesNotContain("PASSWORD", ex.Message, StringComparison.Ordinal);

        var built = SuccessDeserializingHandler<string>.BuildMessage(302, "Found", null, location, request.Url);
        Assert.DoesNotContain("PASSWORD", built, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mailto:support@example.com", "mailto:support@example.com")]
    [InlineData("mailto:a@b.com", "mailto:a@b.com")]
    [InlineData("mailto:support@example.com?subject=SECRET", "mailto:support@example.com?subject=***")]
    [InlineData("mailto:a@b?x=1&api-version=1#frag", "mailto:a@b?x=***&api-version=1#frag")]
    [InlineData("/users/alice@example.com/profile", "/users/alice@example.com/profile")]
    [InlineData("users/alice@example.com/profile", "users/alice@example.com/profile")]
    [InlineData("https://h.example/path/@alice", "https://h.example/path/@alice")]
    public void Safe_at_bearing_urls_and_relative_paths_are_preserved(string input, string expected)
    {
        Assert.Equal(expected, s_default.Redact(input));
        Assert.Equal(expected, s_default.Redact(new Uri(input, UriKind.RelativeOrAbsolute)));
        Assert.Equal(expected, s_default.RedactHeaderValue(input));
    }
}
