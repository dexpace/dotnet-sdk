// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using Dexpace.Sdk.Core.Auth;
using Dexpace.Sdk.Core.Configuration;
using Dexpace.Sdk.Http.SystemNet;

namespace Dexpace.Sdk.Extensions.DependencyInjection;

/// <summary>What the reader built from a client's section: the records, the handler's pooled-connection lifetime and every failure (P9-9).</summary>
/// <param name="Options">The client options.</param>
/// <param name="Transport">The transport options, without logger or clock; <see cref="SystemNetHttpClientOptions.Proxy"/> carries the explicit proxy.</param>
/// <param name="ConfiguredPooledConnectionLifetime">
/// The configured primary-handler pooled-connection lifetime override (<see cref="Timeout.InfiniteTimeSpan"/> for <c>none</c>),
/// or <see langword="null"/> when omitted so the handler inherits <see cref="SystemNetHttpClient.CreatePrimaryHandler"/>'s default (P9-13, #150).
/// </param>
/// <param name="Credentials">The credentials read from <c>Auth:*</c>, or <see langword="null"/> when no such key is present.</param>
/// <param name="Failures">Every key that failed, in table order.</param>
internal sealed record ClientConfiguration(
    DexpaceClientOptions Options,
    SystemNetHttpClientOptions Transport,
    TimeSpan? ConfiguredPooledConnectionLifetime,
    AuthCredentials? Credentials,
    IReadOnlyList<ConfigurationFailure> Failures)
{
    // Single source of truth (#150): lazily read from CreatePrimaryHandler only when the effective default is observed
    // directly (NamedClient leaves CreatePrimaryHandler's default untouched when ConfiguredPooledConnectionLifetime is null).
    private static readonly Lazy<TimeSpan> s_defaultPooledConnectionLifetime = new(ReadDefaultPooledConnectionLifetime);

    /// <summary>The effective pooled-connection lifetime: the configured override, or <see cref="SystemNetHttpClient.CreatePrimaryHandler"/>'s default (P9-13, #150).</summary>
    internal TimeSpan PooledConnectionLifetime => ConfiguredPooledConnectionLifetime ?? s_defaultPooledConnectionLifetime.Value;

    private static TimeSpan ReadDefaultPooledConnectionLifetime()
    {
        using var handler = SystemNetHttpClient.CreatePrimaryHandler(new SystemNetHttpClientOptions());
        return handler.PooledConnectionLifetime;
    }
}
