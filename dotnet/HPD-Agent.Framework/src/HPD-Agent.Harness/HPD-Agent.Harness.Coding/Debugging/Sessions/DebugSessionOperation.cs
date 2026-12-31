using HPD.Agent;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

/// <summary>Observes one debug tree through the unified operation lifecycle.</summary>
internal sealed class DebugSessionOperation(
    DebugSessionManager manager,
    DebugTreeLookupScope scope,
    DebugSessionTree tree)
{
    private readonly string _treeId = tree.Ownership.DebugTreeId;
    private int _publicationState;

    public IReadOnlyDictionary<string, string> Metadata =>
        new Dictionary<string, string>(StringComparer.Ordinal) { ["debugTreeId"] = _treeId };

    public void CommitLive()
    {
        if (Interlocked.CompareExchange(ref _publicationState, 1, 0) != 0)
            throw new InvalidOperationException("The debug operation publication state is already settled.");
    }

    public void MarkPublicationFailed() => Interlocked.CompareExchange(ref _publicationState, 2, 0);

    public async ValueTask<AgentOperationCompletion> ObserveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WaitForEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (Interlocked.Exchange(ref _publicationState, 2) != 2)
                await manager.RemoveAndDisposeAsync(scope, _treeId).ConfigureAwait(false);
            throw;
        }

        Interlocked.Exchange(ref _publicationState, 2);
        if (!manager.TryResolveTerminal(scope, _treeId, out var record))
            return await CompletedAsync([], cancellationToken).ConfigureAwait(false);
        if (record.FinalStatus == "Faulted")
            throw new InvalidOperationException($"The debugger '{record.AdapterId}' ended unexpectedly. {record.AdapterErrors}".Trim());
        var artifacts = record.Artifacts
            .Select(static artifact => artifact.ContentId)
            .Where(static contentId => !string.IsNullOrWhiteSpace(contentId))
            .ToArray();
        return await CompletedAsync(artifacts, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AgentOperationCompletion> CompletedAsync(string[] artifacts, CancellationToken cancellationToken) =>
        new("Debug session terminated.", artifacts) { AlreadyAnswered = await tree.End.IsAnsweredAsync(cancellationToken).ConfigureAwait(false) };

    /// <summary>Until the tree is gone and what is kept of it is there.</summary>
    private async Task WaitForEndAsync(CancellationToken cancellationToken)
    {
        // Its last session has ended: what is left takes a moment.
        for (var ended = 0; ended < 40;)
        {
            try
            {
                if (DebugSnapshotProjector.Project(manager.ResolveTree(scope, _treeId)).Status is "Terminated" or "Faulted")
                    ended++;
            }
            catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException)
            {
                await manager.WaitForEndingAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
    }
}
