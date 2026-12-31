// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

namespace Dexpace.Sdk.TestSupport.Threading;

/// <summary>
/// Runs one piece of work on several threads at the same instant. Each contender has a thread of its own: a barrier parks every contender
/// until the last one arrives, and parking thread-pool workers stalls everything else in the test process (the loopback servers and the
/// conformance kit's time bounds included) until the pool has grown past the contenders, which took over 30 s on a loaded CI host.
/// </summary>
public static class Contention
{
    /// <summary>Runs <paramref name="work"/> once per contender, released together, and waits for them all.</summary>
    /// <param name="contenders">How many threads contend.</param>
    /// <param name="work">The work, given the contender's index; it runs on the contender's thread up to its first incomplete await.</param>
    /// <param name="cancellationToken">Cancels the wait for the release.</param>
    public static Task RaceAsync(int contenders, Func<int, Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RaceAsync(
            contenders,
            async contender =>
            {
                await work(contender);
                return true;
            },
            cancellationToken);
    }

    /// <summary>Runs <paramref name="work"/> once per contender, released together, and returns their results by contender index.</summary>
    /// <typeparam name="T">The result of one contender.</typeparam>
    /// <param name="contenders">How many threads contend.</param>
    /// <param name="work">The work, given the contender's index; it runs on the contender's thread up to its first incomplete await.</param>
    /// <param name="cancellationToken">Cancels the wait for the release.</param>
    public static async Task<T[]> RaceAsync<T>(int contenders, Func<int, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var barrier = new Barrier(contenders);
        return await Task.WhenAll(Enumerable.Range(0, contenders).Select(contender => Task.Factory.StartNew(
            () =>
            {
                barrier.SignalAndWait(cancellationToken);
                return work(contender);
            },
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap()));
    }
}
