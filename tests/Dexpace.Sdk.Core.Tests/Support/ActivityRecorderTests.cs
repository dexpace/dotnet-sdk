// Copyright (c) 2026 dexpace and Omar Aljarrah.
// Licensed under the MIT License. See LICENSE in the repository root for details.

using System.Diagnostics;
using Dexpace.Sdk.TestSupport.Diagnostics;
using Xunit;

namespace Dexpace.Sdk.Core.Tests.Support;

/// <summary>
/// The test harness's <see cref="ActivityRecorder"/>: its listener is process-wide, so a scoped recorder under construction
/// must ignore an unrelated test's activity until its root exists. A recorder that did not once recorded such an activity as its own,
/// or threw <see cref="NullReferenceException"/> inside the unrelated test's <see cref="Activity.Stop"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ActivityRecorderTests
{
    private const string SourceName = "Dexpace.Sdk.Tests.RecorderWindow";

    // The recorder's own name for its root's source.
    private const string RootSourceName = "Dexpace.Sdk.Tests.Root";

    [Fact]
    public void A_foreign_activity_that_runs_while_a_scoped_recorder_is_built_is_not_recorded()
    {
        using var source = new ActivitySource(SourceName);
        using var window = new ConstructionWindow(source);
        using var recorder = window.Build(() => ActivityRecorder.Scoped(SourceName));

        // Both halves of the window were hit, by activities the recorder's listener was already sampling.
        Assert.Equal(["root source created", "root started"], window.Sampled);
        Assert.Empty(recorder.Started);
        Assert.Empty(recorder.Stopped);
    }

    [Fact]
    public void A_scoped_recorder_reports_its_own_trace_and_no_other()
    {
        using var source = new ActivitySource(SourceName);
        using var recorder = ActivityRecorder.Scoped(SourceName);

        RunForeign(source)?.Dispose();
        var own = source.StartActivity("own");
        own?.Dispose();

        Assert.NotNull(own);
        Assert.Same(own, Assert.Single(recorder.Started));
        Assert.Same(own, Assert.Single(recorder.Stopped));
    }

    // An activity in a trace of its own, started and stopped; null when nothing sampled it. A default parent context falls back to
    // Activity.Current, so that is cleared for the start and put back.
    private static Activity? RunForeign(ActivitySource source)
    {
        var current = Activity.Current;
        Activity.Current = null;
        try
        {
            var activity = source.StartActivity("foreign", ActivityKind.Internal, parentContext: default);
            activity?.Stop();
            return activity;
        }
        finally
        {
            Activity.Current = current;
        }
    }

    /// <summary>
    /// Runs a foreign activity inside a recorder's constructor, after its listener is registered and before its root is assigned, with no
    /// second thread to time: the runtime calls every listener back, on the constructing thread, when the root's source is created and
    /// again when the root starts. The callbacks are process-wide too, so those of a recorder built by a parallel test are ignored, and so
    /// is every source but the root's: the runtime creates one inside <see cref="Activity"/>'s own type initializer, where no activity can run.
    /// </summary>
    private sealed class ConstructionWindow : IDisposable
    {
        private readonly ActivitySource _source;
        private readonly ActivityListener _listener;
        private readonly List<string> _sampled = [];
        private int _buildingThread;

        public ConstructionWindow(ActivitySource source)
        {
            _source = source;
            _listener = new ActivityListener
            {
                ShouldListenTo = created => created.Name == RootSourceName && Run("root source created"),
                ActivityStarted = _ => Run("root started"),
            };
            ActivitySource.AddActivityListener(_listener);
        }

        /// <summary>The points in the window at which a foreign activity ran and was sampled, in order.</summary>
        public IReadOnlyList<string> Sampled => _sampled;

        public ActivityRecorder Build(Func<ActivityRecorder> build)
        {
            Volatile.Write(ref _buildingThread, Environment.CurrentManagedThreadId);
            try
            {
                return build();
            }
            finally
            {
                Volatile.Write(ref _buildingThread, 0);
            }
        }

        public void Dispose() => _listener.Dispose();

        // Whether the callback belongs to the recorder being built here, in which case a foreign activity has run.
        private bool Run(string point)
        {
            if (Volatile.Read(ref _buildingThread) != Environment.CurrentManagedThreadId)
            {
                return false;
            }

            if (RunForeign(_source) is not null)
            {
                _sampled.Add(point);
            }

            return true;
        }
    }
}
