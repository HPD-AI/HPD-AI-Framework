using HPD.Agent.TUI.Threads;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Ported from typescript/hpd-agent-headless-ui/__tests__/thread-extensions.test.ts.</summary>
public sealed class ThreadExtensionTests
{
    private sealed record AnalysisState(int LatestPercent, int ReplayCount);

    private sealed record AnalysisProgressEvent(string Namespace, int? Percent) : AgentEvent;

    private sealed class AnalysisExtension() : ThreadEventExtension<AnalysisState>("acme:analysis-progress@1", new AnalysisState(0, 0))
    {
        public override bool Matches(AgentEvent @event) => @event is AnalysisProgressEvent;

        public override AnalysisState Reduce(AnalysisState state, AgentEvent @event, ThreadEventContext context)
        {
            var progress = (AnalysisProgressEvent)@event;
            if (progress.Namespace != "acme")
                return state;
            return new AnalysisState(progress.Percent ?? state.LatestPercent,
                state.ReplayCount + (context.Phase == ThreadEventPhase.Rehydrate ? 1 : 0));
        }
    }

    [Fact]
    public void KnownEvents_AreReducedIntoApplicationState()
    {
        var extension = new AnalysisExtension();
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [extension] });
        var changes = new List<ThreadChangeSet>();
        projection.Changed += changes.Add;

        projection.Apply(new AnalysisProgressEvent("acme", 40), new ThreadEventContext
        {
            Phase = ThreadEventPhase.Live,
            Thread = new ThreadKey("s1", "main")
        });

        Assert.Equal(new AnalysisState(40, 0), projection.GetExtensionState(extension));
        Assert.Equal(new AnalysisState(40, 0), projection.GetExtensionState<AnalysisState>("acme:analysis-progress@1"));
        var change = Assert.Single(changes);
        Assert.True(change.State.HasFlag(ThreadStateChanges.Extensions));
    }

    [Fact]
    public void Rehydrate_UsesTheSameReducer_AndResetRestoresTheInitialState()
    {
        var extension = new AnalysisExtension();
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [extension] });

        projection.Rehydrate(Snapshot(new AnalysisProgressEvent("acme", 40)));

        Assert.Equal(new AnalysisState(40, 1), projection.GetExtensionState(extension));

        projection.Reset();

        Assert.Equal(new AnalysisState(0, 0), projection.GetExtensionState(extension));
    }

    [Fact]
    public void DuplicateKeys_AreRejected()
    {
        var exception = Assert.Throws<ArgumentException>(() => new ThreadProjection(new ThreadProjectionOptions
        {
            Extensions = [new AnalysisExtension(), new AnalysisExtension()]
        }));

        Assert.StartsWith("Duplicate thread event extension 'acme:analysis-progress@1'.", exception.Message);
    }

    [Fact]
    public void ThrowingReducer_IsDisabled_AndReported()
    {
        var calls = 0;
        var broken = ThreadEventExtension.Create<int>("broken", 0, (state, _, _) =>
        {
            calls++;
            throw new InvalidOperationException("boom");
        });
        var counter = ThreadEventExtension.Create<int>("counter", 0, (state, _, _) => state + 1);
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [broken, counter] });
        var faults = new List<(ThreadEventExtension, Exception)>();
        projection.ExtensionFaulted += (extension, exception) => faults.Add((extension, exception));

        projection.Project(Start("a1"), Delta("a1", "x"));

        Assert.Equal(1, calls);
        Assert.Equal(2, projection.GetExtensionState(counter));
        var fault = Assert.Single(faults);
        Assert.Same(broken, fault.Item1);
        Assert.Equal("boom", fault.Item2.Message);
    }
}
