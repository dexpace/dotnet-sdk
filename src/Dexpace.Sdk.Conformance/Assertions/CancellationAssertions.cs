// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Text;
using Dexpace.Sdk.Conformance.Wire;
using Dexpace.Sdk.Core.Configuration;
using Dexpace.Sdk.Core.Errors;
using Dexpace.Sdk.Core.Http.Request;
using Dexpace.Sdk.Core.Pipeline;
using static Dexpace.Sdk.Conformance.AssertionBuilder;

namespace Dexpace.Sdk.Conformance;

/// <summary>
/// Cancellation: it is terminal and not retryable (<c>TRANSPORT-3</c>, <c>XCUT-1</c>), it reaches the exchange and releases it
/// (<c>TRANSPORT-7</c>), cancelling a blocked body read ends promptly with the caller's token and leaves the transport usable
/// (<c>TRANSPORT-7</c>, #148), the pipeline's per-attempt deadline rides the same token (the phase 6a hand-off), and a cancel after
/// delivery leaves the response readable (<c>ASYNC-20</c>).
/// </summary>
internal static class CancellationAssertions
{
    private const int LateCancelBytes = 1024 * 1024;
    private const string NextAfterCancelBody = "next-after-cancel";

    internal static IEnumerable<ConformanceAssertion> Assertions()
    {
        yield return Define(
            "transport-3.cancel-is-terminal",
            ["TRANSPORT-3", "SEAM-13", "XCUT-1"],
            RequirementLevel.Must,
            Both,
            CancelIsTerminalAsync);
        yield return Define(
            "transport-7.cancel-releases-exchange",
            ["TRANSPORT-7"],
            RequirementLevel.Must,
            AsyncOnly,
            CancelReleasesExchangeAsync);
        yield return Define(
            "transport-7.attempt-timeout-aborts",
            ["TRANSPORT-7"],
            RequirementLevel.Must,
            AsyncOnly,
            AttemptTimeoutAbortsAsync);
        yield return Define(
            "transport-7.body-read-cancel",
            ["TRANSPORT-7"],
            RequirementLevel.Must,
            AsyncOnly,
            BodyReadCancelAsync);
        yield return Define(
            "async-20.late-cancel-leaves-response-open",
            ["ASYNC-20", "SEAM-16"],
            RequirementLevel.Must,
            AsyncOnly,
            LateCancelLeavesResponseOpenAsync);
    }

    // Starts a call against a server that never answers, waits until the server has the request, and cancels.
    private static async Task<(LoopbackServer Server, Exception? Failure, CancellationTokenSource Cancelled)> CancelledHangAsync(
        SuiteContext context,
        CancellationToken cancellationToken)
    {
        var server = context.StartServer(LoopbackResponse.Hang());
        var transport = context.CreateTransport();
        var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var call = transport.SendAsync(Request.Get(server.Url("/hang").AbsoluteUri), cancelled.Token);
        await Bounded.WaitAsync(server.WaitForRequestAsync(0, cancellationToken), context.ReleaseTimeout, "the server to receive the request", cancellationToken).ConfigureAwait(false);

        await cancelled.CancelAsync().ConfigureAwait(false);
        var failure = await Outcome.OfAsync(call, context.ReleaseTimeout, "the call to end after its token was signalled", cancellationToken).ConfigureAwait(false);
        return (server, failure, cancelled);
    }

    // TRANSPORT-3, XCUT-1, SEAM-13: a cancelled call ends in a cancellation that carries the caller's own token (a caller that
    // filters on ex.CancellationToken must recognise it), the flag stays set, and it is never retryable.
    private static async Task CancelIsTerminalAsync(SuiteContext context, CancellationToken cancellationToken)
    {
        var (_, failure, cancelled) = await CancelledHangAsync(context, cancellationToken).ConfigureAwait(false);
        using var scope = cancelled;

        Check.True(failure is OperationCanceledException, "a cancelled call must end in an OperationCanceledException, not in a transport failure", "OperationCanceledException", Outcome.Name(failure));
        Check.True(
            Outcome.FindCancellationOf(failure, cancelled.Token) is not null,
            "the OperationCanceledException must carry the caller's own token (or one in its cause chain must), so a caller that filters on ex.CancellationToken still recognises its own cancellation (TRANSPORT-3, XCUT-1)",
            "a cancellation whose CancellationToken is the caller's token",
            failure is OperationCanceledException { CancellationToken.CanBeCanceled: true } ? "a cancellation carrying some other token" : "a cancellation carrying no token");
        Check.True(cancelled.Token.IsCancellationRequested, "the caller's cancellation flag must still be set after the call ended (XCUT-1)");
        Check.True(failure is not IRetryableError { IsRetryable: true }, "a cancellation must never be a retryable failure (XCUT-1)", "a non-retryable cancellation", Outcome.Name(failure));
    }

    // TRANSPORT-7: the cancel reaches the exchange, which the client releases: the server sees the connection go.
    private static async Task CancelReleasesExchangeAsync(SuiteContext context, CancellationToken cancellationToken)
    {
        var (server, failure, cancelled) = await CancelledHangAsync(context, cancellationToken).ConfigureAwait(false);
        using var scope = cancelled;

        Check.True(failure is OperationCanceledException, "the call must end cancelled before its exchange can be judged released", "OperationCanceledException", Outcome.Name(failure));
        await Check.ReleasedAsync(context, server, 0, probe: null, cancellationToken).ConfigureAwait(false);
        Check.NoFaults(server);
    }

    // TRANSPORT-7, phase 6a hand-off: a pipeline attempt deadline is the attempt token firing, and the transport honours it as a
    // timeout: the failure is an SDK exception that is, or whose causes or trail hold, a timeout (not any SDK failure).
    private static async Task AttemptTimeoutAbortsAsync(SuiteContext context, CancellationToken cancellationToken)
    {
        var server = context.StartServer(LoopbackResponse.Hang());
        var transport = context.CreateAsyncTransport();
        using var pipeline = DexpacePipeline.CreateDefault(transport.Client);
        var options = new DexpaceClientOptions
        {
            AttemptTimeout = TimeSpan.FromMilliseconds(300),
            Retry = new RetryOptions { MaxRetryAttempts = 0 },
        };

        var call = pipeline.SendAsync(Request.Get(server.Url("/hang").AbsoluteUri), options, cancellationToken).AsTask();
        var failure = await Outcome.OfAsync(call, context.ReleaseTimeout, "the attempt to end after its 300 ms deadline", cancellationToken).ConfigureAwait(false);

        Check.True(
            failure is SdkException or (IOException and IRetryableError),
            "an attempt that outlives its deadline must fail with an SDK exception or the transport-failure type (an IOException that reports retryability, not a raw platform exception escaping unmapped), not hang or surface a bare cancellation",
            "an SdkException, or an IOException that is an IRetryableError",
            Outcome.Name(failure));
        Check.True(
            Outcome.FindTimeout(failure) is not null,
            "the transport must honour the attempt-linked token as a timeout: the failure, its cause chain or its trail must hold a timeout, not an unrelated SDK failure (the phase 6a hand-off, XCUT-2)",
            "an OperationTimeoutException, ServiceRequestTimeoutException or TimeoutException on the failure, its causes or its trail",
            Outcome.Name(failure));
        Check.True(!cancellationToken.IsCancellationRequested, "the caller's own token must not be signalled by an attempt deadline (XCUT-2)");
        await Check.ReleasedAsync(context, server, 0, probe: null, cancellationToken).ConfigureAwait(false);
    }

    // TRANSPORT-7 (#148): cancelling a blocked body read ends promptly with OperationCanceledException carrying the caller's
    // token, and leaves the transport usable for subsequent requests.
    private static async Task BodyReadCancelAsync(SuiteContext context, CancellationToken cancellationToken)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = context.StartServer(request => request.Target == "/next"
            ? LoopbackResponse.Ok(NextAfterCancelBody, keepAlive: true)
            : LoopbackResponse.Streamed([new("Content-Type", "text/plain")], GatedChunks(gate.Task, cancellationToken), keepAlive: true));
        var transport = context.CreateTransport();

        var first = await transport.ExpectResponseAsync(
            Request.Get(server.Url("/stream").AbsoluteUri),
            "a streamed GET whose body read will be cancelled",
            cancellationToken).ConfigureAwait(false);
        try
        {
            var stream = await BodyIo.OpenAsync(first, TransportFace.Async, cancellationToken).ConfigureAwait(false);
            await ReadExactAsync(stream, 6, context.ReleaseTimeout, cancellationToken).ConfigureAwait(false);

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var readTask = stream.ReadAsync(new byte[64].AsMemory(), readCts.Token).AsTask();
            await TimeProvider.System.DelayAsync(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            await readCts.CancelAsync().ConfigureAwait(false);

            var failure = await ReadOutcomeAsync(
                readTask,
                context.ReleaseTimeout,
                "the blocked body read to end after its token was signalled (TRANSPORT-7)",
                cancellationToken).ConfigureAwait(false);

            Check.True(
                failure is OperationCanceledException,
                "cancelling a blocked body read must end in OperationCanceledException (TRANSPORT-7)",
                "OperationCanceledException",
                Outcome.Name(failure));
            Check.True(
                Outcome.FindCancellationOf(failure, readCts.Token) is not null,
                "the OperationCanceledException from a cancelled body read must carry the caller's own token (TRANSPORT-7, XCUT-1)",
                "a cancellation whose CancellationToken is the caller's token",
                failure is OperationCanceledException { CancellationToken.CanBeCanceled: true } ? "a cancellation carrying some other token" : "a cancellation carrying no token");

            gate.TrySetResult();
            await Bounded.DisposeAsync(first, context.ReleaseTimeout, "disposing the response after cancelling its body read", cancellationToken).ConfigureAwait(false);

            var nextCall = transport.SendAsync(Request.Get(server.Url("/next").AbsoluteUri), cancellationToken);
            await Bounded.WaitAsync(nextCall, context.ReleaseTimeout, "the next request on the same transport after cancelling a body read (TRANSPORT-7)", cancellationToken).ConfigureAwait(false);
            using var next = await Check.GuardAsync(() => nextCall, "the next request after a cancelled body read", cancellationToken).ConfigureAwait(false);
            Check.Equal(next.Status.Code, 200, "the status code of the next request");
            var actualNext = Encoding.UTF8.GetString(await next.ReadBodyAsync("the body of the next request", cancellationToken).ConfigureAwait(false));
            Check.Equal(actualNext, NextAfterCancelBody, "the body of the next request");
            Check.NoFaults(server);
        }
        finally
        {
            gate.TrySetResult();
            first.Dispose();
        }
    }

    private static async IAsyncEnumerable<byte[]> GatedChunks(
        Task gate,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return "first-"u8.ToArray();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        yield return "second"u8.ToArray();
    }

    private static async Task ReadExactAsync(Stream stream, int count, TimeSpan bound, CancellationToken cancellationToken)
    {
        var remaining = count;
        while (remaining > 0)
        {
            var slice = new byte[remaining];
            var read = await BodyIo.ReadAsync(stream, slice, TransportFace.Async, bound, "the initial chunk before the pause", cancellationToken).ConfigureAwait(false);
            Check.True(read > 0, "the initial chunk must arrive before the pause", "at least 1 byte", "0 bytes");
            remaining -= read;
        }
    }

    private static async Task<Exception?> ReadOutcomeAsync(Task<int> readTask, TimeSpan bound, string what, CancellationToken cancellationToken)
    {
        await Bounded.WaitAsync(SettledAsync(readTask), bound, what, cancellationToken).ConfigureAwait(false);
        try
        {
            _ = await readTask.ConfigureAwait(false);
            return null;
        }
#pragma warning disable CA1031 // The point of the helper: capture whatever failure ended the read.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return ex;
        }
    }

    private static async Task SettledAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Settling is all that is asked here; the outcome is read afterwards.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    // ASYNC-20: cancelling after the response was delivered leaves it open and readable.
    private static async Task LateCancelLeavesResponseOpenAsync(SuiteContext context, CancellationToken cancellationToken)
    {
        var server = context.StartServer(LoopbackResponse.Large(LateCancelBytes, seed: 20));
        var transport = context.CreateTransport();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using var response = await transport.ExpectResponseAsync(Request.Get(server.Url("/late").AbsoluteUri), "a GET to cancel after delivery", cancelled.Token).ConfigureAwait(false);
        await cancelled.CancelAsync().ConfigureAwait(false);
        var body = await response.ReadBodyAsync("the body after the call's token was cancelled", cancellationToken).ConfigureAwait(false);

        Check.True(
            System.Security.Cryptography.SHA256.HashData(body).AsSpan().SequenceEqual(LargeBody.Sha256(LateCancelBytes, 20)),
            "the body read after a late cancel must be the whole body",
            LateCancelBytes + " bytes",
            body.Length + " bytes");
    }
}
