using HPD.Agent.ToolHarness.Coding.Debugging.Protocol.Generated;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

internal static class DebugBreakpointProtocolApplier
{
    /// <param name="entryFunction">Where the program stops at its start. It is no breakpoint of the agent's, and is not kept as one.</param>
    public static async Task ApplyAllAsync(
        DebugSession session,
        DebugDesiredBreakpointSnapshot desired,
        CancellationToken cancellationToken,
        string? entryFunction = null)
    {
        foreach (var group in desired.Source.GroupBy(x => x.Path, StringComparer.Ordinal))
        {
            var response = await session.Protocol.SendAsync(DebugProtocolDescriptors.SetBreakpointsRequest,
                new SetBreakpointsArguments
                {
                    Source = new Source { Path = group.Key },
                    Breakpoints = group.Select(x => new SourceBreakpoint
                    {
                        Line = x.Line,
                        Column = x.Column,
                        Condition = x.Condition,
                        HitCondition = x.HitCondition,
                        LogMessage = x.LogMessage
                    }).ToList()
                }, cancellationToken).ConfigureAwait(false);
            session.AdapterBreakpoints.ReplaceSource(group.Key, group.ToArray(), response.Breakpoints);
        }

        if (!desired.Function.IsEmpty || entryFunction is not null)
        {
            var entry = entryFunction is null || desired.Function.Any(x => x.Name == entryFunction && x.Condition is null && x.HitCondition is null)
                ? []
                : new[] { new DebugFunctionBreakpoint(entryFunction) };
            Require(session.Capabilities?.SupportsFunctionBreakpoints == true, "function");
            var response = await session.Protocol.SendAsync(DebugProtocolDescriptors.SetFunctionBreakpointsRequest,
                new SetFunctionBreakpointsArguments
                {
                    Breakpoints = desired.Function.Concat(entry).Select(x => new FunctionBreakpoint
                    {
                        Name = x.Name,
                        Condition = x.Condition,
                        HitCondition = x.HitCondition
                    }).ToList()
                }, cancellationToken).ConfigureAwait(false);
            session.AdapterBreakpoints.ReplaceFunction(desired.Function, [.. response.Breakpoints.Take(desired.Function.Length)]);
        }

        if (!desired.Exception.IsEmpty)
        {
            var breakpoints = await DebugExceptionBreakpointProtocol.ApplyAsync(
                session, desired.Exception, cancellationToken).ConfigureAwait(false);
            session.AdapterBreakpoints.ReplaceException(desired.Exception, breakpoints);
        }

        if (!desired.Instruction.IsEmpty)
        {
            Require(session.Capabilities?.SupportsInstructionBreakpoints == true, "instruction");
            var response = await session.Protocol.SendAsync(DebugProtocolDescriptors.SetInstructionBreakpointsRequest,
                new SetInstructionBreakpointsArguments
                {
                    Breakpoints = desired.Instruction.Select(x => new InstructionBreakpoint
                    {
                        InstructionReference = x.InstructionReference,
                        Offset = x.Offset,
                        Condition = x.Condition,
                        HitCondition = x.HitCondition
                    }).ToList()
                }, cancellationToken).ConfigureAwait(false);
            session.AdapterBreakpoints.ReplaceInstruction(desired.Instruction, response.Breakpoints);
        }

        if (!desired.Data.IsEmpty)
        {
            Require(session.Capabilities?.SupportsDataBreakpoints == true, "data");
            foreach (var breakpoint in desired.Data)
            {
                if (breakpoint.OriginSessionId is { } owner &&
                    !string.Equals(owner, session.SessionId, StringComparison.Ordinal))
                    throw new InvalidOperationException("Session-bound data breakpoint IDs must be rediscovered for a child session.");
            }
            var response = await session.Protocol.SendAsync(DebugProtocolDescriptors.SetDataBreakpointsRequest,
                new SetDataBreakpointsArguments
                {
                    Breakpoints = desired.Data.Select(x => new DataBreakpoint
                    {
                        DataId = x.DataId,
                        AccessType = x.AccessType is null ? null : new(x.AccessType),
                        Condition = x.Condition,
                        HitCondition = x.HitCondition
                    }).ToList()
                }, cancellationToken).ConfigureAwait(false);
            session.AdapterBreakpoints.ReplaceData(desired.Data, response.Breakpoints);
        }
    }

    private static void Require(bool supported, string family)
    {
        if (!supported)
            throw new InvalidOperationException($"The adapter does not support requested {family} breakpoints.");
    }
}
