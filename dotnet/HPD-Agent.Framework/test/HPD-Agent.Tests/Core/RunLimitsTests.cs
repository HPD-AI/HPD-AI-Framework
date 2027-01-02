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

    private static bool? Requires(AgentSecuritySettings security, string function, string? action = null, string? authority = null) =>
        PermissionOverrideRegistry.Resolve(security.PermissionOverrides, new(function, action, authority));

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
    public void ACheckOnAFunction_HoldsAlsoWhereTheOtherAgentWaivesAnAuthority()
    {
        PermissionOverride waiver = new(new(Authority: "files/write"), false);
        var security = Effective(Security(Decide("Write", true)), Security(waiver));
        bool? Of(string function) => PermissionOverrideRegistry.Resolve(security.PermissionOverrides, new(function, null, "files/write"));

        Assert.True(Of("Write"));
        // The waiver stays for what the run said nothing of.
        Assert.False(Of("Append"));

        // An action that both waive stays waived, and the others of the function do not.
        var files = Effective(Security(Decide("Files", true), Decide("Files", false, "list")), Security(new PermissionOverride(new(Authority: "files/read"), false)));
        Assert.False(Requires(files, "Files", "list", "files/read"));
        Assert.True(Requires(files, "Files", "read", "files/read"));

        // The other way round, and where the run itself waives a part of what it checks.
        Assert.True(Requires(Effective(Security(new PermissionOverride(new(Authority: "files/write"), true)), Security(Decide("Write", false))), "Write", null, "files/write"));
        Assert.False(Requires(Effective(Security(Decide("Files", true), Decide("Files", false, "list")), Security(Decide("Files", false, "list"))), "Files", "list"));
    }

    [Fact]
    public void ALayer_CannotWaiveAnAuthority_WhereTheOneBeneathChecksTheFunction()
    {
        PermissionOverride check = Decide("Write", true), waiver = new(new(Authority: "files/write"), false);
        AgentSecuritySettings Layer(params PermissionOverride[] run) =>
            RunSections.Security.Resolve(Security(check), new AgentRunConfig { Security = Security(run) });

        Assert.Contains("switch off", Assert.ThrowsAny<Exception>(() => Layer(check, waiver)).Message, StringComparison.Ordinal);
        Assert.Equal(3, Layer(check, waiver, new(new("Write", null, "files/write"), true)).PermissionOverrides.Length);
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

    [Fact]
    public void TwoLimits_TogetherAllowOnlyWhatBothDo_WhicheverComesFirst()
    {
        // Review and ask are what an agent has when it says nothing; here they are said, so they must not get lost.
        var one = RunLimits.Of(new AgentRunConfig
        {
            Security = Security(Decide("Write", true), Decide("Send", false)) with { Approval = AgentApprovalPolicy.ReviewProtectedActions },
            Environment = new() { Files = AgentFileAccess.ReadOnly }
        })!;
        var other = RunLimits.Of(new AgentRunConfig
        {
            Security = Security(Decide("Send", true)) with { Approval = AgentApprovalPolicy.AutoApprove, Sandbox = new() { Escape = AgentSandboxEscapePolicy.Deny } },
            Environment = new() { Commands = false },
            Evaluations = new Evaluation(off: true)
        })!;

        foreach (var both in new[] { one.And(other), other.And(one) })
        {
            var run = new AgentRunConfig();
            both.ApplyTo(run, new() { Approval = AgentApprovalPolicy.AutoApprove });
            Assert.Equal((AgentApprovalPolicy.ReviewProtectedActions, AgentSandboxEscapePolicy.Deny), (run.Security!.Approval, run.Security.Sandbox.Escape));
            Assert.True(Requires(run.Security, "Write"));
            Assert.True(Requires(run.Security, "Send"));
            Assert.Equal((AgentFileAccess.ReadOnly, false), (run.Environment!.Files, run.Environment.Commands));
            Assert.True(run.EvaluationOff);
        }

        var empty = RunLimits.Of(new AgentRunConfig { Security = new() { Sandbox = new() { Escape = AgentSandboxEscapePolicy.Deny } } })!;
        Assert.Equal(one.Security!.PermissionOverrides.AsEnumerable(), empty.And(one).Security!.PermissionOverrides);
        Assert.Equal(one.Security.PermissionOverrides.AsEnumerable(), one.And(empty).Security!.PermissionOverrides);
        Assert.Same(one, one.And(null));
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
