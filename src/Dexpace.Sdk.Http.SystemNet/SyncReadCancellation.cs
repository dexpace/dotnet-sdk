// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

namespace Dexpace.Sdk.Http.SystemNet;

/// <summary>
/// Thread-local carrier connecting <see cref="DisposalAwareStream"/>'s synchronous read call to the underlying
/// <see cref="FirstResponseByteStream"/> on the same thread during an HTTP/1.x read (<c>TRANSPORT-7</c>, #148, #185).
/// </summary>
/// <remarks>
/// <c>SocketsHttpHandler</c>'s synchronous HTTP/1.x response streams call <see cref="Stream.Read(Span{byte})"/> on the
/// connection's plaintext stream directly on the calling thread, with no <see cref="CancellationToken"/> parameter.
/// Using a scoped <see cref="ThreadStaticAttribute"/> field (never <c>AsyncLocal&lt;T&gt;</c>, which is banned for
/// ambient per-call state) keeps the token strictly scoped to the active synchronous read frame and restores any prior
/// token on exit.
/// </remarks>
internal static class SyncReadCancellation
{
#pragma warning disable IDE1006 // Styleguide 2.3: [ThreadStatic] fields use the t_ prefix (.editorconfig cannot express ThreadStatic).
    [ThreadStatic]
    private static CancellationToken t_current;
#pragma warning restore IDE1006

    internal static CancellationToken Current => t_current;

    internal static Scope Enter(CancellationToken cancellationToken)
    {
        var previous = t_current;
        t_current = cancellationToken;
        return new Scope(previous);
    }

    internal readonly struct Scope(CancellationToken previous) : IDisposable
    {
        public void Dispose() => t_current = previous;
    }
}
