using HPD.Environment.Contracts;

namespace HPD.Agent.Tests.Core;

/// <summary>Where a run works, when its agent, its session and the run that caused it may each say so.</summary>
public sealed class RunPlaceTests
{
    [Fact]
    public void TheAgentsOwnPlaceComesFirst_ThenItsCallers_ThenItsSessions()
    {
        var session = new HPD.Agent.Session("s") { Place = new("gpu", "train") };
        var caller = RunPlace.Of(new() { Name = "vm" }, null, session);

        Assert.Equal(("docs", null), Where(RunPlace.Of(new() { Name = "docs" }, caller, session)));
        Assert.Equal(("default", "closed"), Where(RunPlace.Of(new() { Sandbox = "closed" }, caller, session)));
        Assert.Equal(("vm", null), Where(RunPlace.Of(null, caller, session)));
        Assert.Equal(("gpu", "train"), Where(RunPlace.Of(null, null, session)));
        Assert.Equal(("default", null), Where(RunPlace.Of(null, null, new HPD.Agent.Session("t"))));
        // A run without files is limited, not placed.
        Assert.Equal(("gpu", "train"), Where(RunPlace.Of(new() { Files = AgentFileAccess.None }, null, session)));
    }

    [Fact]
    public void WorkReportedAfterItsSessionMoved_DoesNotBringTheAgentBack()
    {
        var session = new HPD.Agent.Session("s") { Place = new("gpu") };
        var before = RunPlace.Of(null, null, session);

        session.Place = new("vm");

        Assert.Equal(("vm", null), Where(RunPlace.Of(null, before, session)));
    }

    [Fact]
    public void InAnotherSession_ItsOwnPlaceComesBeforeTheCallers()
    {
        var caller = RunPlace.Of(null, null, new HPD.Agent.Session("s") { Place = new("gpu") });

        Assert.Equal(("vm", null), Where(RunPlace.Of(null, caller, new HPD.Agent.Session("other") { Place = new("vm") })));
        var other = new HPD.Agent.Session("other");
        var there = RunPlace.Of(null, caller, other);
        Assert.Equal(("gpu", null), Where(there));
        // The turn that reports that run's background work stays with it.
        Assert.Equal(("gpu", null), Where(RunPlace.Of(null, there, other)));
    }

    private static (string, string?) Where(RunPlace place) => (place.Environment, place.Sandbox);
}
