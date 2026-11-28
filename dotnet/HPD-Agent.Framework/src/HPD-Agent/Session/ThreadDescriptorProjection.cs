namespace HPD.Agent;

internal static class ThreadDescriptorProjection
{
    public static ThreadDescriptor Apply(
        ThreadKey key,
        ThreadDescriptor? current,
        ISet<string> messageIds,
        AgentEvent evt,
        long head)
    {
        var createdAt = current?.CreatedAt ?? evt.Timestamp;
        var name = current?.Name;
        var description = current?.Description;
        IReadOnlyList<string> tags = current?.Tags ?? [];
        var fork = current?.Fork;
        var parent = current?.Parent;
        var preparation = current?.Preparation;
        IReadOnlyDictionary<string, object> metadata = current?.Metadata
            ?? new Dictionary<string, object>(StringComparer.Ordinal);

        switch (evt)
        {
            case ThreadCreatedEvent created:
                createdAt = new DateTimeOffset(created.CreatedAt, TimeSpan.Zero);
                name = created.Name;
                description = created.Description;
                tags = created.Tags?.ToArray() ?? [];
                metadata = CopyMetadata(created.ThreadMetadata);
                fork = CreateFork(created.ForkedFrom, created.ForkedAtMessageId, created.ForkedAtMessageIndex);
                parent = AgentEventRoutes.ValidateParentPair(created.ParentSessionId, created.ParentThreadId);
                preparation = created.Preparation;
                break;

            case ThreadUpdatedEvent updated:
                name = updated.Name;
                description = updated.Description;
                tags = updated.Tags?.ToArray() ?? [];
                metadata = CopyMetadata(updated.ThreadMetadata);
                fork = CreateFork(updated.ForkedFrom, updated.ForkedAtMessageId, updated.ForkedAtMessageIndex);
                parent = AgentEventRoutes.ValidateParentPair(updated.ParentSessionId, updated.ParentThreadId);
                break;

        }

        TrackMessage(messageIds, evt);
        return new ThreadDescriptor(
            key,
            name,
            description,
            tags,
            createdAt,
            evt.Timestamp,
            head,
            messageIds.Count,
            fork,
            parent,
            metadata)
        {
            Preparation = preparation
        };
    }

    private static IReadOnlyDictionary<string, object> CopyMetadata(Dictionary<string, object>? metadata)
        => metadata is null
            ? new Dictionary<string, object>(StringComparer.Ordinal)
            : new Dictionary<string, object>(metadata, StringComparer.Ordinal);

    private static void TrackMessage(ISet<string> messageIds, AgentEvent evt)
    {
        switch (evt)
        {
            case SubAgentContextReceivedEvent context:
                messageIds.Add(context.MessageId);
                break;
            case ContentAddedEvent content when !string.IsNullOrWhiteSpace(content.MessageId):
                messageIds.Add(content.MessageId);
                break;
            case TextMessageStartEvent text when !string.IsNullOrWhiteSpace(text.MessageId):
                messageIds.Add(text.MessageId);
                break;
            case ReasoningMessageStartEvent reasoning when !string.IsNullOrWhiteSpace(reasoning.MessageId):
                messageIds.Add(reasoning.MessageId);
                break;
            case ToolCallStartEvent tool when !string.IsNullOrWhiteSpace(tool.MessageId):
                messageIds.Add(tool.MessageId);
                break;
            case ToolCallResultEvent result when !string.IsNullOrWhiteSpace(result.MessageId):
                messageIds.Add(result.MessageId);
                break;
            case ThreadHistoryCompactionCheckpointEvent compaction:
                break;
        }
    }

    private static ThreadForkDescriptor? CreateFork(string? source, string? messageId, int? messageIndex)
        => string.IsNullOrWhiteSpace(source) ? null : new ThreadForkDescriptor(source, messageId, messageIndex);
}
