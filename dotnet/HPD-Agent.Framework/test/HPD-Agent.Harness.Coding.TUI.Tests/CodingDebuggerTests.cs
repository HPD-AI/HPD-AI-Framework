using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.ToolHarness.Coding.Debugging;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

public sealed class CodingDebuggerTests
{
    [Fact]
    public void DebugPage_AndCommand_OpenTheDebugPage()
    {
        var navigation = new HPD.TUI.Models.PageNavigation();
        var command = DebugStatusPage.Command(navigation);

        command.Name.Should().Be("debug");
        DebugStatusPage.PageId.Should().Be("hpd.coding.debug");
        LanguageServerStatusPage.Command(navigation).Name.Should().Be("lsp");
    }

    [Fact]
    public void LaunchCall_BecomesOneLifecycleRow()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("launch-1", "Debug", "message"),
            new ToolCallArgsEvent("launch-1", """{"request":{"action":"launch","target":{"targetKind":"test","path":"Tests.csproj"}}}"""));
        coding.Render().Should().Contain("Debug · launch").And.Contain("Running…");

        coding.Apply(
            new DebugExecutionPlannedEvent
            {
                DebugTreeId = "tree",
                DebugSessionId = "debug-session",
                AdapterId = "netcoredbg",
                ToolCallId = "launch-1",
                SemanticStartKind = DebugSemanticStartKind.HostedLaunchAttach,
                AdapterStartMethod = DebugAdapterStartMethod.Attach,
                ExecutionPlannerId = "dotnet-test"
            },
            TreeStarted());

        coding.Rows().Should().ContainSingle().Which.Id.Should().Be("lifecycle:start:tree");
        coding.Tool("launch-1").IsClaimed.Should().BeTrue();
        var rendered = coding.Render();
        rendered.Should().Contain("Debugging started");
        rendered.Should().Contain("netcoredbg");
        rendered.Should().NotContain("Running…");
    }

    [Fact]
    public void LateExecutionEvent_ReplacesTheFallbackRow()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("step-1", "Debug", "message"),
            new ToolCallArgsEvent("step-1", """{"request":{"action":"stepOver","debugTreeId":"tree","threadId":7}}"""),
            Result("step-1", """<debug tool="Debug" action="stepOver" success="true" status="Stopped" />"""));
        coding.Render().Should().Contain("Debug · step over");

        coding.Apply(new DebugExecutionCommandAppliedEvent
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "netcoredbg",
            ToolCallId = "step-1",
            Command = DebugExecutionCommand.StepOver,
            AdapterThreadId = 7
        });

        var rendered = coding.Render();
        rendered.Should().Contain("Stepped over");
        rendered.Should().Contain("Thread 7");
        rendered.Split("Stepped over").Should().HaveCount(2);
        rendered.Should().NotContain("Debug · step over");
    }

    [Fact]
    public void StateMutation_IsShownWithItsValue()
    {
        var coding = new CodingProjection();

        coding.Apply(new DebugStateMutationAppliedEvent
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "netcoredbg",
            ToolCallId = "mutation-1",
            MutationKind = DebugStateMutationKind.Variable,
            SafeTargetName = "total",
            SafeNewValue = "20"
        });

        coding.Render().Should().Contain("Changed variable").And.Contain("total = 20");
    }

    [Fact]
    public void LifecycleRow_ShowsTheMissingStoppingStrategyWarning()
    {
        var coding = new CodingProjection();

        coding.Apply(
            TreeStarted(DebugSemanticStartKind.DirectLaunch),
            Result("launch-1", """<debug tool="Debug" action="launch" success="true" warning="no_initial_stop_strategy" />"""));

        coding.Render().Should().Contain("No stopping strategy was configured");
    }

    [Fact]
    public void EveryDebugAction_HasExactlyOnePresentationPolicy()
    {
        var actions = typeof(DebugOperation)
            .GetCustomAttributes<JsonDerivedTypeAttribute>()
            .Select(static attribute => attribute.TypeDiscriminator)
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray();
        var policies = DebugActionPresentationPolicy.All
            .Select(static policy => policy.Action)
            .Order(StringComparer.Ordinal)
            .ToArray();

        actions.Should().HaveCount(49);
        policies.Should().Equal(actions);
        policies.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void FailedResult_WithNoDebuggerEvent_EndsAsAFallbackRow()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("debug-1", "Debug", "message"),
            new ToolCallArgsEvent("debug-1", """{"request":{"action":"getModules","debugTreeId":"tree"}}"""),
            Result("debug-1", """<error tool="Debug" action="getModules" success="false" kind="capability_unavailable">The adapter does not support modules.</error>"""));

        var row = coding.Payloads<CodingDebugActivityRow>().Should().ContainSingle().Subject;
        row.IsError.Should().BeTrue();
        row.IsActive.Should().BeFalse();
        var rendered = coding.Render();
        rendered.Should().Contain("Debug failed · get modules");
        rendered.Should().Contain("The adapter does not support modules.");
        rendered.Should().NotContain("debugTreeId");
    }

    [Fact]
    public void FailedDisposition_IsAFailureEvenWithASuccessfulBody()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("debug-1", "Debug", "message"),
            new ToolCallArgsEvent("debug-1", """{"request":{"action":"snapshot"}}"""),
            Result("debug-1", """<debug tool="Debug" action="snapshot" success="true" />""", FunctionInvocationDisposition.Failed));

        coding.Render().Should().Contain("Debug failed · snapshot");
    }

    [Fact]
    public void SuccessfulFoldingAction_LeavesNoRow()
    {
        var coding = new CodingProjection();
        var folding = DebugActionPresentationPolicy.All.First(static policy => policy.FoldOnSuccess).Action;

        coding.Apply(
            new ToolCallStartEvent("debug-1", "Debug", "message"),
            new ToolCallArgsEvent("debug-1", "{\"request\":{\"action\":\"" + folding + "\"}}"));
        coding.Rows().Should().ContainSingle();

        coding.Apply(Result("debug-1", $"""<debug tool="Debug" action="{folding}" success="true" />"""));

        coding.Rows().Should().BeEmpty();
        coding.Tool("debug-1").IsClaimed.Should().BeTrue();
    }

    [Fact]
    public void EmptyResult_IsShown()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("debug-1", "Debug", "message"),
            new ToolCallArgsEvent("debug-1", """{"request":{"action":"launch"}}"""),
            Result("debug-1", ""));

        coding.Render().Should().Contain("Debug failed · launch").And.Contain("empty result");
    }

    [Fact]
    public void NonObjectRequest_IsAnInvalidRequest()
    {
        var coding = new CodingProjection();
        coding.Apply(new ToolCallStartEvent("debug-1", "Debug", "message"));

        var apply = () => coding.Apply(new ToolCallArgsEvent("debug-1", """{"request":"launch"}"""));

        apply.Should().NotThrow();
        coding.Apply(Result("debug-1", ""));
        coding.Render().Should().Contain("Debug failed · invalid request").And.Contain("empty result");
    }

    [Fact]
    public void MalformedValidationError_IsShownWithoutRawJson()
    {
        var coding = new CodingProjection();
        coding.Apply(
            new ToolCallStartEvent("debug-1", "Debug", "message"),
            new ToolCallArgsEvent("debug-1", """{"request":{"action":"launch"}}"""));

        var apply = () => coding.Apply(JsonResult("debug-1", new { error_type = "validation_error", errors = new[] { "malformed error entry" } }));

        apply.Should().NotThrow();
        coding.Render().Should().Contain("The debugger request is invalid.").And.NotContain("\"error_type\"");
    }

    [Fact]
    public void CallEnd_WaitsForTheResult()
    {
        var coding = new CodingProjection();
        const string args = """{"request":{"action":"snapshot","debugTreeId":"tree"}}""";

        coding.Apply(
            new ToolCallStartEvent("snapshot-1", "Debug", "message"),
            new ToolCallArgsEvent("snapshot-1", args),
            new ToolCallEndEvent("snapshot-1", "message", "Debug", args));
        coding.Render().Should().Contain("Running…").And.NotContain("Debug failed");

        coding.Apply(Result("snapshot-1", """<debug tool="Debug" action="snapshot" success="true" status="Stopped" />"""));

        coding.Render().Should().NotContain("Debug failed");
    }

    [Fact]
    public void SuccessfulCompletion_IsNotRewrittenByALateFault()
    {
        var coding = new CodingProjection();

        coding.Apply(
            TreeStarted(),
            Completed(),
            new DebugTreeFaultedEvent
            {
                DebugTreeId = "tree",
                DebugSessionId = "debug-session",
                AdapterId = "netcoredbg",
                ToolCallId = "launch-1",
                SafeReasonCode = "TRANSPORT_EOF"
            });

        var rendered = coding.Render();
        rendered.Should().Contain("Debug session completed");
        rendered.Should().NotContain("Debugging failed");
        rendered.Should().NotContain("Transport eof");
        coding.Rows().Select(static row => row.Id).Should().Equal("lifecycle:start:tree", "lifecycle:complete:tree");
    }

    [Fact]
    public void ValidationError_IsShownWithoutRawJson()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("debug-1", "Debug", "message"),
            new ToolCallArgsEvent("debug-1", """{"request":{"action":"launch","project":"Tests.csproj"}}"""),
            JsonResult("debug-1", new
            {
                error_type = "validation_error",
                errors = new[] { new { property = "request.target", error_message = "Required property 'target' is missing." } }
            }));

        var rendered = coding.Render();
        rendered.Should().Contain("Debug failed · launch");
        rendered.Should().Contain("request.target: Required property 'target' is missing.");
        rendered.Should().NotContain("\"error_type\"");
    }

    [Fact]
    public void SourceBreakpoint_ShowsItsMarkerConditionAndChange()
    {
        var item = new DebugBreakpointSelectionEventItem
        {
            ClientBreakpointId = "client",
            Kind = DebugBreakpointKind.Source,
            DisplayPath = "Program.cs",
            RequestedLine = 2,
            ResolvedLine = 2,
            Condition = "price < 0",
            Acknowledged = true,
            Verified = true
        };
        var row = new CodingDebugBreakpointsRow(
            "• Breakpoints +1 · 1/1 resolved",
            DebugBreakpointKind.Source,
            [],
            [item],
            [new("client", DebugBreakpointSelectionDeltaKind.Added)],
            new(1, 1, 1, 0),
            new HashSet<string>(),
            [new DebugSourcePreview
            {
                DisplayPath = "Program.cs",
                Language = "csharp",
                Hunks = [new(1, ["var total = 0;", "total += price;", "return total;"])],
                Truncated = false
            }],
            false);

        var rendered = CodingCells.Plain(CodingDebugViews.Breakpoints(row, CodingHarnessTuiTheme.Default), 80, 20);

        rendered.Should().Contain("2 ◆ total += price;");
        rendered.Should().Contain("added · when price < 0");
    }

    [Fact]
    public void NonSourceBreakpoint_DoesNotShowTheAdapterIdentity()
    {
        var item = new DebugBreakpointSelectionEventItem
        {
            ClientBreakpointId = "digest",
            Kind = DebugBreakpointKind.Data,
            SafeDisplayName = "Data breakpoint",
            Acknowledged = false,
            Verified = false
        };
        var row = new CodingDebugBreakpointsRow(
            "• Breakpoints +1 · 0/1 resolved",
            DebugBreakpointKind.Data,
            [],
            [item],
            [new("digest", DebugBreakpointSelectionDeltaKind.Added)],
            new(1, 0, 0, 1),
            new HashSet<string>(),
            [],
            false);

        var rendered = CodingCells.Plain(CodingDebugViews.Breakpoints(row, CodingHarnessTuiTheme.Default), 80, 20);

        rendered.Should().Contain("Data: Data breakpoint");
        rendered.Should().Contain("not acknowledged");
        rendered.Should().NotContain("digest");
        rendered.Should().NotMatchRegex(@"^\s*1\s", "non-source breakpoints must not look like source lines");
    }

    [Fact]
    public void BreakpointRow_FollowsRelocationAndHitsByClientId()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new DebugBreakpointSelectionAppliedEvent
            {
                DebugTreeId = "tree",
                DebugSessionId = "debug-session",
                AdapterId = "adapter",
                ToolCallId = "breakpoints-1",
                Action = "setSourceBreakpoints",
                BreakpointKind = DebugBreakpointKind.Source,
                Before = [],
                After =
                [
                    new DebugBreakpointSelectionEventItem
                    {
                        ClientBreakpointId = "client-1",
                        Kind = DebugBreakpointKind.Source,
                        DisplayPath = "Program.cs",
                        RequestedLine = 32,
                        Acknowledged = false,
                        Verified = false
                    }
                ],
                Changes = [new("client-1", DebugBreakpointSelectionDeltaKind.Added)],
                Counts = new(1, 0, 0, 1),
                DetailsTruncated = false
            },
            new DebugBreakpointChangedEvent
            {
                DebugTreeId = "tree",
                DebugSessionId = "debug-session",
                AdapterId = "adapter",
                ClientBreakpointId = "client-1",
                BreakpointKind = DebugBreakpointKind.Source,
                Change = DebugBreakpointChangeKind.Changed,
                Acknowledged = true,
                Verified = true,
                DisplayPath = "Program.cs",
                ResolvedLine = 34
            },
            Stopped(epoch: 2),
            Summary(epoch: 2, frame: "Run", line: 34) with { HitBreakpointClientIds = ["client-1"] });

        var rendered = coding.Render();
        rendered.Should().Contain("Breakpoints · 1/1 resolved · 1 hit");
        rendered.Should().Contain("● Source · resolved");
        coding.DebugState.BreakpointSelections.Single().Counts.Hit.Should().Be(1);
    }

    [Fact]
    public void AnEventReadAgain_ChangesNoCounts()
    {
        var coding = new CodingProjection();
        var thread = new DebugThreadChangedEvent
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "adapter",
            Reason = "started",
            AdapterThreadId = 7
        };
        var output = new DebugOutputAvailableEvent
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "adapter",
            FirstSequence = 1,
            LastSequence = 1,
            Category = "stdout",
            InlineText = "hello"
        };
        var selection = Selection(DebugBreakpointKind.Source, "call-1", "source");
        var stop = Summary(epoch: 1, frame: "Run") with { HitBreakpointClientIds = ["source"] };
        AgentEvent[] events = [thread, output, selection, Stopped(epoch: 1), stop];

        coding.Apply(events).Apply(thread, output, stop).Replay(events);

        var tree = coding.DebugState.Trees["tree"];
        tree.ThreadCount.Should().Be(1);
        tree.Output.Should().Equal("hello");
        coding.DebugState.BreakpointSelections.Single().Counts.Hit.Should().Be(1);
        coding.Rows().Select(static row => row.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void UnidentifiedStop_IsCountedOnceAcrossBreakpointKinds()
    {
        var state = new CodingDebuggerState();
        state.Apply(Selection(DebugBreakpointKind.Source, "source-call", "source"));
        state.Apply(Selection(DebugBreakpointKind.Exception, "exception-call", "exception"));

        var changed = state.ObserveHits(new DebugPrimaryStopAvailableEvent
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "adapter",
            AdapterThreadId = 7,
            SuspensionEpoch = 1,
            Reason = "breakpoint",
            SourcePreview = new DebugSourcePreview { DisplayPath = "Program.cs", Hunks = [], Truncated = false },
            InspectionSucceeded = true,
            HitBreakpointIdentityUnknown = true
        });

        changed.Should().ContainSingle().Which.Kind.Should().Be(DebugBreakpointKind.Source);
        state.BreakpointSelections.Sum(static selection => selection.UnknownHitCount).Should().Be(1);
    }

    [Fact]
    public void StopSummary_UpdatesOnlyItsOwnStop()
    {
        var coding = new CodingProjection();

        coding.Apply(Stopped(epoch: 3), Summary(epoch: 2, frame: "stale"));
        coding.Render().Should().Contain("Collecting top frame").And.NotContain("stale");

        coding.Apply(Summary(epoch: 3, frame: "CalculateTotal"));
        coding.Render().Should().Contain("CalculateTotal");
        coding.Payloads<CodingDebugStoppedRow>().Single().IsActive.Should().BeTrue();

        coding.Apply(new DebugSessionContinuedEvent
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "adapter",
            AdapterThreadId = 7
        });
        coding.Render().Should().Contain("CalculateTotal");
        coding.Payloads<CodingDebugStoppedRow>().Single().IsActive.Should().BeFalse();
    }

    [Fact]
    public void StopWithASourcePreview_MarksTheCurrentLine()
    {
        var coding = new CodingProjection();

        coding.Apply(
            Stopped(epoch: 1),
            Summary(epoch: 1, frame: "CalculateTotal", line: 2) with
            {
                SourcePreview = new DebugSourcePreview
                {
                    DisplayPath = "Program.cs",
                    Language = "csharp",
                    Hunks = [new(1, ["var total = 0;", "total += price;", "return total;"])],
                    Truncated = false
                }
            });

        var rendered = coding.Render();
        rendered.Should().Contain("Stopped · breakpoint at Program.cs:2");
        rendered.Should().Contain("2 ▶ total += price;");
    }

    [Fact]
    public void ReplayedEvents_RebuildTheState_AndEvictionClearsIt()
    {
        var coding = new CodingProjection();

        coding.Replay(TreeStarted(DebugSemanticStartKind.DirectLaunch), Stopped(epoch: 1, threadId: 1, reason: "entry"));

        coding.DebugState.Trees.Should().ContainKey("tree");
        coding.DebugState.Trees["tree"].Status.Should().Be("Stopped");
        coding.DebugState.ActiveTreeId.Should().Be("tree");

        coding.Apply(new DebugTerminalRecordEvictedEvent
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "netcoredbg",
            SafeReasonCode = "capacity"
        });

        coding.DebugState.Trees.Should().NotContainKey("tree");
        coding.DebugState.ActiveTreeId.Should().BeNull();
    }

    [Fact]
    public void DebugStatusPage_ShowsTreesSessionsAndOutput()
    {
        var coding = new CodingProjection();
        coding.Apply(
            TreeStarted(),
            Stopped(epoch: 1),
            Summary(epoch: 1, frame: "Run", line: 18),
            new DebugOutputAvailableEvent
            {
                DebugTreeId = "tree",
                DebugSessionId = "debug-session",
                AdapterId = "netcoredbg",
                FirstSequence = 1,
                LastSequence = 1,
                Category = "stdout",
                InlineText = "price: 12"
            });

        var rendered = CodingCells.Plain(new DebugStatusPage(coding.Projection, coding.Debugger));

        rendered.Should().Contain("Debugger");
        rendered.Should().Contain("• stopped  netcoredbg  tree");
        rendered.Should().Contain("session debug-se · stopped · Program.cs:18");
        rendered.Should().Contain("price: 12");
    }

    [Fact]
    public void DebugStatusPage_SaysWhenNothingIsKept()
    {
        var coding = new CodingProjection();

        CodingCells.Plain(new DebugStatusPage(coding.Projection, coding.Debugger))
            .Should().Contain("No debugger sessions are retained.");
    }

    private static DebugTreeStartedEvent TreeStarted(DebugSemanticStartKind kind = DebugSemanticStartKind.HostedLaunchAttach)
        => new()
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "netcoredbg",
            ToolCallId = "launch-1",
            EnvironmentId = "local",
            SemanticStartKind = kind,
            AdapterStartMethod = kind == DebugSemanticStartKind.DirectLaunch ? DebugAdapterStartMethod.Launch : DebugAdapterStartMethod.Attach,
            ExecutionPlannerId = "dotnet-test"
        };

    private static DebugTreeCompletedEvent Completed()
        => new()
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "netcoredbg",
            ToolCallId = "launch-1",
            FinalStatus = "Terminated",
            ExitCode = 0,
            DurationMilliseconds = 100,
            SessionCount = 1,
            ChildSessionCount = 0,
            Breakpoints = new(0, 0, 0, 0),
            BreakpointStopCount = 0,
            RetainedOutputBytes = 0,
            DroppedOutputRecords = 0,
            DroppedOutputBytes = 0,
            ProjectionFailures = 0
        };

    private static DebugSessionStoppedEvent Stopped(long epoch, int threadId = 7, string reason = "breakpoint")
        => new()
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "adapter",
            AdapterThreadId = threadId,
            Reason = reason,
            SuspensionEpoch = epoch
        };

    private static DebugPrimaryStopAvailableEvent Summary(long epoch, string frame, long line = 18)
        => new()
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "adapter",
            AdapterThreadId = 7,
            SuspensionEpoch = epoch,
            Reason = "breakpoint",
            FrameName = frame,
            DisplayPath = "Program.cs",
            Line = line,
            Column = 5,
            InspectionSucceeded = true,
            HitBreakpointIdentityUnknown = false
        };

    private static DebugBreakpointSelectionAppliedEvent Selection(DebugBreakpointKind kind, string callId, string clientId)
        => new()
        {
            DebugTreeId = "tree",
            DebugSessionId = "debug-session",
            AdapterId = "adapter",
            ToolCallId = callId,
            Action = "launch",
            BreakpointKind = kind,
            Before = [],
            After =
            [
                new DebugBreakpointSelectionEventItem
                {
                    ClientBreakpointId = clientId,
                    Kind = kind,
                    SafeDisplayName = kind.ToString(),
                    Acknowledged = true,
                    Verified = true
                }
            ],
            Changes = [new(clientId, DebugBreakpointSelectionDeltaKind.Added)],
            Counts = new(1, 1, 1, 0),
            DetailsTruncated = false
        };

    private static ToolCallResultEvent Result(
        string callId,
        string text,
        FunctionInvocationDisposition disposition = FunctionInvocationDisposition.Success)
        => new(callId, new ToolResultPayload(Text: text), Name: "Debug") { Disposition = disposition };

    private static ToolCallResultEvent JsonResult(string callId, object json)
        => new(callId, new ToolResultPayload(Json: JsonSerializer.SerializeToElement(json)), Name: "Debug")
        {
            Disposition = FunctionInvocationDisposition.Success
        };
}
