// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Buffers;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Internal;
using Dexpace.Sdk.Core.IO;
using Microsoft.Extensions.Logging;

namespace Dexpace.Sdk.Core.Http.Response;

/// <summary>
/// The one error-body capture in core (RECOV-16, BODY-30, P4b-16, #185): drains at most
/// <see cref="Response.MaxBufferedErrorBytes"/> of the body within an absolute time bound
/// (<see cref="DefaultDrainTimeout"/>) into a replayable copy and releases the original.
/// </summary>
/// <remarks>
/// <para>
/// The truncation at the size cap is hard and markerless. A stalled or trickling error body is also bounded by an
/// absolute deadline so a failing or hostile server cannot hold calling threads indefinitely: when that deadline fires
/// while the caller's token is still unsignalled, the bytes already read are kept, the original response is disposed on
/// the calling flow (never from a timer thread; #181), and the caller still reports the <see cref="HttpResponseException"/>
/// with that partial body.
/// </para>
/// <para>
/// After a completed or time-capped drain the original is disposed with a plain <c>Dispose</c>, so a failure there
/// propagates (the behaviour <see cref="Response.EnsureSuccessAsync"/> always had), unless a <c>logger</c> is supplied
/// (the retry engine), in which case it is reported and suppressed. After a caller cancellation or genuine I/O failure
/// the original is disposed through <see cref="Disposal"/> with the drain's exception as primary: a dispose failure lands
/// on the drain exception's trail and never replaces it.
/// </para>
/// </remarks>
internal static class ErrorBodyBuffer
{
    /// <summary>
    /// The absolute time bound on draining an error response body (BODY-30, #185). Caps both stalled and trickling
    /// error bodies rather than resetting per chunk.
    /// </summary>
    internal static TimeSpan DefaultDrainTimeout { get; } = TimeSpan.FromSeconds(5);

    /// <summary>Buffers the error body of <paramref name="response"/> and disposes it.</summary>
    /// <param name="response">The error response; disposed before this returns, whether or not the drain completed.</param>
    /// <param name="cancellationToken">A token that stops the drain.</param>
    /// <param name="logger">When set, a failure to dispose the original after a completed drain is reported to it and suppressed (the retry engine); when <see langword="null"/> it propagates.</param>
    /// <param name="timeProvider">The clock that arms the absolute drain limit; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="drainTimeout">The absolute drain limit; defaults to <see cref="DefaultDrainTimeout"/>.</param>
    /// <returns>A new response over a replayable copy of the (possibly truncated) body.</returns>
    internal static Response Capture(
        Response response,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        TimeProvider? timeProvider = null,
        TimeSpan? drainTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        var contentType = response.Body.ContentType;
        if (response.Body.IsEmptyReplayable)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                var cancelled = new OperationCanceledException(cancellationToken);
                Disposal.DisposeQuietly(response, cancelled);
                throw cancelled;
            }

            DisposeOriginal(response, logger);
            return response.WithBody(ResponseBody.FromReplayableBytes([], contentType));
        }

        var writer = new ArrayBufferWriter<byte>();
        byte[] bytes;
        try
        {
            using var drainLimit = new CancellationTokenSource(drainTimeout ?? DefaultDrainTimeout, timeProvider ?? TimeProvider.System);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, drainLimit.Token);
            try
            {
                using var stream = response.Body.OpenRead(linked.Token);
                StreamCopy.DrainUpTo(stream, writer, Response.MaxBufferedErrorBytes, linked.Token);
                bytes = writer.WrittenSpan.ToArray();
            }
            catch (Exception ex) when (!ExceptionFacts.IsFatal(ex) && IsDrainLimitExceeded(ex, drainLimit, cancellationToken))
            {
                bytes = writer.WrittenSpan.ToArray();
            }
        }
        catch (Exception ex) when (!ExceptionFacts.IsFatal(ex))
        {
            var failure = NormalizeCallerCancellation(ex, cancellationToken);
            Disposal.DisposeQuietly(response, failure);
            if (ReferenceEquals(failure, ex))
            {
                throw;
            }

            throw failure;
        }

        DisposeOriginal(response, logger);
        return response.WithBody(ResponseBody.FromReplayableBytes(bytes, contentType));
    }

    /// <summary>Buffers the error body of <paramref name="response"/> and disposes it, asynchronously.</summary>
    /// <param name="response">The error response; disposed before this returns, whether or not the drain completed.</param>
    /// <param name="cancellationToken">A token that stops the drain.</param>
    /// <param name="logger">When set, a failure to dispose the original after a completed drain is reported to it and suppressed (the retry engine); when <see langword="null"/> it propagates.</param>
    /// <param name="timeProvider">The clock that arms the absolute drain limit; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="drainTimeout">The absolute drain limit; defaults to <see cref="DefaultDrainTimeout"/>.</param>
    /// <returns>A new response over a replayable copy of the (possibly truncated) body.</returns>
    internal static async ValueTask<Response> CaptureAsync(
        Response response,
        CancellationToken cancellationToken,
        ILogger? logger = null,
        TimeProvider? timeProvider = null,
        TimeSpan? drainTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        var contentType = response.Body.ContentType;
        if (response.Body.IsEmptyReplayable)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                var cancelled = new OperationCanceledException(cancellationToken);
                await Disposal.DisposeQuietlyAsync(response, cancelled).ConfigureAwait(false);
                throw cancelled;
            }

            await DisposeOriginalAsync(response, logger).ConfigureAwait(false);
            return response.WithBody(ResponseBody.FromReplayableBytes([], contentType));
        }

        var writer = new ArrayBufferWriter<byte>();
        byte[] bytes;
        try
        {
            using var drainLimit = new CancellationTokenSource(drainTimeout ?? DefaultDrainTimeout, timeProvider ?? TimeProvider.System);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, drainLimit.Token);
            try
            {
                var stream = await response.Body.OpenReadAsync(linked.Token).ConfigureAwait(false);
                await using var streamScope = stream.ConfigureAwait(false);
                await StreamCopy.DrainUpToAsync(stream, writer, Response.MaxBufferedErrorBytes, linked.Token)
                    .ConfigureAwait(false);
                bytes = writer.WrittenSpan.ToArray();
            }
            catch (Exception ex) when (!ExceptionFacts.IsFatal(ex) && IsDrainLimitExceeded(ex, drainLimit, cancellationToken))
            {
                bytes = writer.WrittenSpan.ToArray();
            }
        }
        catch (Exception ex) when (!ExceptionFacts.IsFatal(ex))
        {
            var failure = NormalizeCallerCancellation(ex, cancellationToken);
            await Disposal.DisposeQuietlyAsync(response, failure).ConfigureAwait(false);
            if (ReferenceEquals(failure, ex))
            {
                throw;
            }

            throw failure;
        }

        await DisposeOriginalAsync(response, logger).ConfigureAwait(false);
        return response.WithBody(ResponseBody.FromReplayableBytes(bytes, contentType));
    }

    private static bool IsDrainLimitExceeded(Exception ex, CancellationTokenSource drainLimit, CancellationToken callerToken) =>
        !callerToken.IsCancellationRequested
        && drainLimit.IsCancellationRequested
        && ex is OperationCanceledException or IOException;

    private static Exception NormalizeCallerCancellation(Exception ex, CancellationToken callerToken)
    {
        if (!callerToken.IsCancellationRequested)
        {
            return ex;
        }

        return ex is OperationCanceledException oce && oce.CancellationToken == callerToken
            ? oce
            : new OperationCanceledException("The error-body read was cancelled.", ex, callerToken);
    }

    private static void DisposeOriginal(Response response, ILogger? logger)
    {
        if (logger is null)
        {
            response.Dispose();
        }
        else
        {
            // 6a (P6a-21): the retry engine drains a discarded response, and a failure to release it after a successful
            // drain is reported (dexpace.dispose.suppressed), never raised or kept as the failure.
            Disposal.DisposeQuietly(response, logger: logger);
        }
    }

    private static ValueTask DisposeOriginalAsync(Response response, ILogger? logger) =>
        logger is null
            ? response.DisposeAsync()
            : Disposal.DisposeQuietlyAsync(response, logger: logger);
}
