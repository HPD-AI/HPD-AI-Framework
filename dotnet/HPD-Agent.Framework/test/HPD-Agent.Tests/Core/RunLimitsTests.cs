using HPD.Agent.Permissions;
using HPD.Agent.Serialization;
using HPD.Environment.Contracts;

namespace HPD.Agent.Tests.Core;

/// <summary>What a run was limited to holds for the runs it causes.</summary>
public sealed class RunLimitsTests
{
    private static PermissionOverride Decide(string function, bool requires, string? action = null) => new(new(function, action), requires);

    private static AgentSecuritySettings Security(params PermissionOverride[] decisions) => new() { PermissionOverrides = [.. decisions] };

    private static AgentSecuritySettings Effective(AgentSecuritySettings limits, AgentSecuritySettings definition, AgentSecuritySettings? run = null)
    {
        var config = new AgentRunConfig { Security = run };
        var given = RunLimits.Of(new AgentRunConfig { Security = limits })!;
        given.ApplyTo(config, definition);
        var once = config.Security;
        given.ApplyTo(config, definition);
        Assert.Equal(once, config.Security);
        return RunSections.Security.Resolve(definition, config);
    }

    private static bool? Requires(AgentSecuritySettings security, string function, string? action = null) =>
        PermissionOverrideRegistry.Resolve(security.PermissionOverrides, new(function, action));

    [Fact]
    public void AnotherAgent_KeepsItsOwnDecisions_AndGetsTheRuns()
    {
        var security = Effective(Security(Decide("Write", true)), Security(Decide("Read", false), Decide("Send", true)));

        Assert.True(Requires(security, "Write"));
        Assert.False(Requires(security, "Read"));
        Assert.True(Requires(security, "Send"));
    }

    [Fact]
    public void ACheckTheRunRequires_IsNotWaivedByTheOtherAgent()
    {
        var security = Effective(Security(Decide("Files", true)), Security(Decide("Files", false, "delete")), Security(Decide("Files", false, "delete"), Decide("Files", false)));

        Assert.True(Requires(security, "Files"));
        Assert.True(Requires(security, "Files", "delete"));
    }

    [Fact]
    public void AWaiverOfTheRun_IsNotPassedOn()
    {
        var security = Effective(Security(Decide("Files", false, "delete"), Decide("Send", false)), Security(Decide("Files", true)));

        Assert.True(Requires(security, "Files", "delete"));
        Assert.Null(Requires(security, "Send"));
    }

    [Fact]
    public void TheStricterSandboxRuleHolds()
    {
        var ask = new AgentSecuritySettings { Sandbox = new() { Escape = AgentSandboxEscapePolicy.Ask } };
        var deny = new AgentSecuritySettings { Sandbox = new() { Escape = AgentSandboxEscapePolicy.Deny } };

        Assert.Equal(AgentSandboxEscapePolicy.Deny, Effective(deny, ask, ask).Sandbox.Escape);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, Effective(ask, deny).Sandbox.Escape);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, Effective(ask, ask, deny).Sandbox.Escape);
    }

    [Fact]
    public void ARunThatAsks_MakesTheNewRunAsk_AndOneThatApprovesItselfDoesNotPassThatOn()
    {
        var auto = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove };
        var review = new AgentSecuritySettings { Approval = AgentApprovalPolicy.ReviewProtectedActions };

        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, Effective(review, auto).Approval);
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, Effective(review, review, auto).Approval);
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, Effective(auto, review).Approval);
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, Effective(auto, auto, review).Approval);
    }

    [Fact]
    public void TheEnvironment_IsWhatBothAllow_EvenIfTheNewRunResetsIt()
    {
        var limits = RunLimits.Of(new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadOnly } })!;
        var asksForMore = new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadWrite, Commands = false } };
        var resets = new AgentRunConfig { Resets = ["/environment/files"] };

        limits.ApplyTo(asksForMore, null);
        limits.ApplyTo(resets, null);

        Assert.Equal((AgentFileAccess.ReadOnly, false), (asksForMore.Environment!.Files, asksForMore.Environment.Commands));
        Assert.Equal(AgentFileAccess.ReadOnly, RunSections.Environment.Resolve(null, resets).Files);
    }

    [Fact]
    public async Task Limits_HoldWhileTheFunctionRuns_AndNotForALoopItLeavesBehind()
    {
        var limited = new AgentRunConfig { Environment = new() { Commands = false } };
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<RunLimits?> loop;
        using (RunLimits.Enter(limited))
        {
            loop = Task.Run(async () => { await ended.Task; return RunLimits.Current; });
            Assert.False((await Task.Run(() => RunLimits.Current))!.Environment!.Commands);
            // A run without limits inside is not limited by what is around the function that started it.
            using (RunLimits.Enter(new AgentRunConfig()))
                Assert.Null(RunLimits.Current);
            Assert.NotNull(RunLimits.Current);
        }

        ended.SetResult();
        Assert.Null(await loop);
        Assert.Null(RunLimits.Current);
    }

    [Fact]
    public void WhatATurnWasLimitedTo_IsReadBackFromItsEvent_AndAnEventWithoutItHasNone()
    {
        var codec = CoreAgentEventComposition.Instance.Codec;
        var run = new AgentRunConfig
        {
            Security = Security(Decide("Files", true, "delete")) with { Sandbox = new() { Escape = AgentSandboxEscapePolicy.Deny } },
            Environment = new() { Files = AgentFileAccess.ReadOnly, Internet = AgentInternetAccess.Blocked }
        };
        RunLimits? ReadBack(MessageTurnStartedEvent started, out string json)
        {
            json = codec.Serialize(started);
            return RunLimits.Of([codec.DeserializeStoredEvent(json)], "run");
        }
        var turn = new MessageTurnStartedEvent("turn", "agent", "Agent") { ThreadExecutionId = "run" };

        var limits = ReadBack(turn with { Security = run.Security, Environment = run.Environment }, out _);
        Assert.Equal(RunLimits.Of(run)!.Environment, limits!.Environment);
        Assert.Equal(run.Security.Sandbox, limits.Security!.Sandbox);
        Assert.Equal(run.Security.PermissionOverrides.AsEnumerable(), limits.Security.PermissionOverrides);
        Assert.False(Settings.IsSet(limits.Security, "approval"));

        var elsewhere = ReadBack(turn with { Place = new("gpu", "train") }, out _)!.Place;
        Assert.Equal(new RunPlace("gpu", "train"), elsewhere);

        Assert.Null(ReadBack(turn, out var json));
        Assert.DoesNotContain("security", json, StringComparison.OrdinalIgnoreCase);
        Assert.Null(RunLimits.Of([turn with { Security = run.Security }], "another run"));
    }

    private sealed class Evaluation(bool off) : IAgentRunEvaluationConfig
    {
        public bool IsOff => off;
        public IAgentRunEvaluationConfig Snapshot() => this;
    }

    [Fact]
    public void ARunThatIsNotEvaluated_CausesNoneThatIs()
    {
        Assert.Null(RunLimits.Of(new AgentRunConfig { Evaluations = new Evaluation(off: false) }));
        var limits = RunLimits.Of(new AgentRunConfig { Evaluations = new Evaluation(off: true) })!;

        var caused = new AgentRunConfig { Evaluations = new Evaluation(off: false) };
        limits.ToContinue().ApplyTo(caused, definition: null);
        Assert.True(caused.EvaluationOff);

        // What that run causes is off too, also after its configuration was copied or layered.
        var copy = AgentRunConfigSnapshot.Capture(caused, composition: null);
        Assert.True(RunLimits.Of(copy)!.EvaluationOff);
        Assert.True(AgentRunConfig.Layer(new AgentRunConfig(), caused, new AgentRunConfig { Evaluations = new Evaluation(off: false) }).EvaluationOff);
    }

    [Fact]
    public void ThatARunIsNotEvaluated_IsKeptWithItsTurn()
    {
        var turn = new MessageTurnStartedEvent("turn", "agent", "Agent") { ThreadExecutionId = "run" };

        Assert.True(RunLimits.Of([turn with { EvaluationOff = true }], "run")!.EvaluationOff);
        Assert.Null(RunLimits.Of([turn], "run"));
    }
}
