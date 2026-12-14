using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Carries on a plan that ran as a background operation when the process that ran it stopped (048 9.10, 6.7c). The scope is built by
/// the agent (<c>Agent.ResumePlanOperationsAsync</c>) the way an operation's own scope is: a context for the operation's thread, the
/// agent's current tool list, the original call as the parent of the steps. This is the part that does not depend on how it was built.
/// </summary>
internal static class ToolGraphResume
{
    /// <summary>Resumes the plan of <paramref name="ledger"/> and returns its result as the operation's completion, the way a plan that ran to the end returns it.</summary>
    public static async Task<AgentOperationCompletion> RunAsync(
        BodyInvocationScope scope, ToolGraphPlanLedger ledger, IReadOnlyList<IGraphFunction> hostFunctions, AgentOperationRegistry operations,
        CancellationToken cancellationToken)
    {
        var record = ledger.Record;
        var result = await ToolGraphRun.ResumeAsync(
            new BodyToolGraphCatalog(scope), scope,
            new ToolGraphRunOptions
            {
                Compile = new ToolGraphCompileOptions { Config = record.ReadPolicy(), Registry = ToolGraphTool.RegistryOf(hostFunctions) },
                PlanId = record.PlanId,
                IsTerminated = () => scope.IsTerminated,
                ApprovalWaiting = ToolGraphTool.ApprovalWaitingOf(record.OperationId, operations),
                Durable = new ToolGraphDurability
                {
                    Store = ToolGraphJournals.For(scope.SessionStore),
                    Ledger = ledger,
                    OwnerKey = $"{record.SessionId}/{record.ThreadId}"
                }
            }, cancellationToken).ConfigureAwait(false);
        var normalized = await ToolResultNormalizer.NormalizeAsync(
            result.ToJson(), declaredResultType: null, HPDToolArgumentBinder.DefaultSerializerOptions, cancellationToken).ConfigureAwait(false);
        return new AgentOperationCompletion(normalized.ToSummary(), ResultPayload: normalized.ToPayload());
    }
}
