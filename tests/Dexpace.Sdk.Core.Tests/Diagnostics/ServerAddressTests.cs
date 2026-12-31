// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Diagnostics;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Pipeline;
using Dexpace.Sdk.TestSupport.Diagnostics;
using Dexpace.Sdk.TestSupport.Transports;
using Xunit;

namespace Dexpace.Sdk.Core.Tests.Diagnostics;

/// <summary>
/// Regression tests for issue #159: <c>server.address</c> strips brackets from IPv6 literals across operation spans,
/// attempt spans and metrics, while leaving IPv4, ASCII DNS and international domain names unchanged.
/// </summary>
[Collection("Instrumentation")]
[Trait("Category", "Unit")]
public sealed class ServerAddressTests
{
    private const string Duration = "http.client.request.duration";
    private const string Active = "http.client.active_requests";

    [Theory]
    [InlineData("http://[::1]:8080/w", "::1")]
    [InlineData("https://[2001:db8::1]:8443/x", "2001:db8::1")]
    [InlineData("http://[fe80::1%25eth0]:8080/x", "fe80::1")]
    [InlineData("http://127.0.0.1:8080/x", "127.0.0.1")]
    [InlineData("https://api.example.com/x", "api.example.com")]
    [InlineData("https://bücher.example/x", "bücher.example")]
    public async Task SendAsync_sets_server_address_on_operation_span(string url, string expected)
    {
        using var recorder = ActivityRecorder.Scoped("Dexpace.Sdk");
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = await pipeline.SendAsync(Request.Get(url), TestContext.Current.CancellationToken);

        var operation = Assert.Single(recorder.StartedOfKind(ActivityKind.Internal));
        Assert.Equal(expected, operation.GetTagItem("server.address"));
    }

    [Theory]
    [InlineData("http://[::1]:8080/w", "::1")]
    [InlineData("https://[2001:db8::1]:8443/x", "2001:db8::1")]
    [InlineData("http://[fe80::1%25eth0]:8080/x", "fe80::1")]
    [InlineData("http://127.0.0.1:8080/x", "127.0.0.1")]
    [InlineData("https://api.example.com/x", "api.example.com")]
    [InlineData("https://bücher.example/x", "bücher.example")]
    public async Task SendAsync_sets_server_address_on_attempt_span(string url, string expected)
    {
        using var recorder = ActivityRecorder.Scoped("Dexpace.Sdk");
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = await pipeline.SendAsync(Request.Get(url), TestContext.Current.CancellationToken);

        var attempt = Assert.Single(recorder.StartedOfKind(ActivityKind.Client));
        Assert.Equal(expected, attempt.GetTagItem("server.address"));
    }

    [Theory]
    [InlineData("http://[::1]:8080/w", "::1")]
    [InlineData("https://[2001:db8::1]:8443/x", "2001:db8::1")]
    [InlineData("http://[fe80::1%25eth0]:8080/x", "fe80::1")]
    [InlineData("http://127.0.0.1:8080/x", "127.0.0.1")]
    [InlineData("https://api.example.com/x", "api.example.com")]
    [InlineData("https://bücher.example/x", "bücher.example")]
    public void Send_sets_server_address_on_operation_span(string url, string expected)
    {
        using var recorder = ActivityRecorder.Scoped("Dexpace.Sdk");
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = pipeline.Send(Request.Get(url), TestContext.Current.CancellationToken);

        var operation = Assert.Single(recorder.StartedOfKind(ActivityKind.Internal));
        Assert.Equal(expected, operation.GetTagItem("server.address"));
    }

    [Theory]
    [InlineData("http://[::1]:8080/w", "::1")]
    [InlineData("https://[2001:db8::1]:8443/x", "2001:db8::1")]
    [InlineData("http://[fe80::1%25eth0]:8080/x", "fe80::1")]
    [InlineData("http://127.0.0.1:8080/x", "127.0.0.1")]
    [InlineData("https://api.example.com/x", "api.example.com")]
    [InlineData("https://bücher.example/x", "bücher.example")]
    public void Send_sets_server_address_on_attempt_span(string url, string expected)
    {
        using var recorder = ActivityRecorder.Scoped("Dexpace.Sdk");
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = pipeline.Send(Request.Get(url), TestContext.Current.CancellationToken);

        var attempt = Assert.Single(recorder.StartedOfKind(ActivityKind.Client));
        Assert.Equal(expected, attempt.GetTagItem("server.address"));
    }

    [Theory]
    [InlineData("http://[::1]:8080/w", "::1")]
    [InlineData("https://[2001:db8::1]:8443/x", "2001:db8::1")]
    [InlineData("http://[fe80::1%25eth0]:8080/x", "fe80::1")]
    [InlineData("http://127.0.0.1:8080/x", "127.0.0.1")]
    [InlineData("https://api.example.com/x", "api.example.com")]
    [InlineData("https://bücher.example/x", "bücher.example")]
    public async Task SendAsync_records_server_address_on_metrics(string url, string expected)
    {
        var request = Request.Get(url);
        using var metrics = new MetricRecorder("Dexpace.Sdk", Duration, Active);
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = await pipeline.SendAsync(request, TestContext.Current.CancellationToken);

        AssertMetricsServerAddress(metrics, request.Url.Host, expected);
    }

    [Theory]
    [InlineData("http://[::1]:8080/w", "::1")]
    [InlineData("https://[2001:db8::1]:8443/x", "2001:db8::1")]
    [InlineData("http://[fe80::1%25eth0]:8080/x", "fe80::1")]
    [InlineData("http://127.0.0.1:8080/x", "127.0.0.1")]
    [InlineData("https://api.example.com/x", "api.example.com")]
    [InlineData("https://bücher.example/x", "bücher.example")]
    public void Send_records_server_address_on_metrics(string url, string expected)
    {
        var request = Request.Get(url);
        using var metrics = new MetricRecorder("Dexpace.Sdk", Duration, Active);
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = pipeline.Send(request, TestContext.Current.CancellationToken);

        AssertMetricsServerAddress(metrics, request.Url.Host, expected);
    }

    [Fact]
    public async Task SendAsync_ipv6_loopback_metrics_match_ForServer_without_brackets()
    {
        using var metrics = MetricRecorder.ForServer("Dexpace.Sdk", "::1", Duration, Active);
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = await pipeline.SendAsync(Request.Get("http://[::1]:8080/w"), TestContext.Current.CancellationToken);

        Assert.Equal("::1", Assert.Single(metrics.For(Duration)).Tag("server.address"));
        Assert.Equal([1d, -1d], metrics.For(Active).Select(m => m.Value));
    }

    [Fact]
    public void Send_ipv6_loopback_metrics_match_ForServer_without_brackets()
    {
        using var metrics = MetricRecorder.ForServer("Dexpace.Sdk", "::1", Duration, Active);
        using var transport = new RecordingTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport);

        using var response = pipeline.Send(Request.Get("http://[::1]:8080/w"), TestContext.Current.CancellationToken);

        Assert.Equal("::1", Assert.Single(metrics.For(Duration)).Tag("server.address"));
        Assert.Equal([1d, -1d], metrics.For(Active).Select(m => m.Value));
    }

    private static void AssertMetricsServerAddress(MetricRecorder metrics, string rawHost, string expected)
    {
        var durations = metrics.For(Duration)
            .Where(m => MatchesHost(m, rawHost, expected))
            .ToList();
        var active = metrics.For(Active)
            .Where(m => MatchesHost(m, rawHost, expected))
            .ToList();

        Assert.NotEmpty(durations);
        Assert.All(durations, m => Assert.Equal(expected, m.Tag("server.address")));
        Assert.NotEmpty(active);
        Assert.All(active, m => Assert.Equal(expected, m.Tag("server.address")));
    }

    private static bool MatchesHost(RecordedMeasurement measurement, string rawHost, string expected) =>
        measurement.Tag("server.address") is string address
        && (string.Equals(address, expected, StringComparison.Ordinal)
            || string.Equals(address, rawHost, StringComparison.Ordinal));
}
