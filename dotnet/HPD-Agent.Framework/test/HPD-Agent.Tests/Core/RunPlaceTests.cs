using HPD.Environment.Contracts;

namespace HPD.Agent.Tests.Core;

/// <summary>Where a run works, when its agent and the run that caused it may each say so.</summary>
public sealed class RunPlaceTests
{
    [Fact]
    public void TheAgentsOwnPlaceComesFirst_ThenItsCallers_ThenTheDefault()
    {
        var caller = RunPlace.Of(new() { Name = "gpu", Sandbox = "train" }, null);

        Assert.Equal(new("docs"), RunPlace.Of(new() { Name = "docs" }, caller));
        Assert.Equal(new("default", "closed"), RunPlace.Of(new() { Sandbox = "closed" }, caller));
        Assert.Equal(new("gpu", "train"), RunPlace.Of(null, caller));
        Assert.Equal(new("default"), RunPlace.Of(null, null));
        // A run without files is limited, not placed.
        Assert.Equal(new("gpu", "train"), RunPlace.Of(new() { Files = AgentFileAccess.None }, caller));
    }
}
