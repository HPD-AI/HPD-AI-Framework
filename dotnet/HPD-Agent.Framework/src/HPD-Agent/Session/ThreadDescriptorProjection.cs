namespace HPD.Agent;

internal static class ThreadDescriptorProjection
{
    /// <summary>The descriptor after an event. <paramref name="addsMessage"/> says that it is the first of its message.</summary>
    public static ThreadDescriptor Apply(
        ThreadKey key,
        ThreadDescriptor? current,
        AgentEvent evt,
        long head,
        bool addsMessage)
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
                parent = AgentEventRoutes.ValidateParent(created.ParentThread);
                preparation = created.Preparation;
                break;

            case ThreadUpdatedEvent updated:
                name = updated.Name;
                description = updated.Description;
                tags = updated.Tags?.ToArray() ?? [];
                metadata = CopyMetadata(updated.ThreadMetadata);
                fork = CreateFork(updated.ForkedFrom, updated.ForkedAtMessageId, updated.ForkedAtMessageIndex);
                parent = AgentEventRoutes.ValidateParent(updated.ParentThread);
                break;

        }

        return new ThreadDescriptor(
            key,
            name,
            description,
            tags,
            createdAt,
            evt.Timestamp,
            head,
            (current?.MessageCount ?? 0) + (addsMessage ? 1 : 0),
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

    /// <summary>The message an event is counted for, or null. A message counts once, whatever number of events it has.</summary>
    public static string? MessageId(AgentEvent evt)
    {
        var id = evt switch
        {
            SubAgentContextReceivedEvent context => context.MessageId,
            ContentAddedEvent content => content.MessageId,
            TextMessageStartEvent text => text.MessageId,
            ReasoningMessageStartEvent reasoning => reasoning.MessageId,
            ToolCallStartEvent tool => tool.MessageId,
            ToolCallResultEvent result => result.MessageId,
            _ => null
        };
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static ThreadForkDescriptor? CreateFork(string? source, string? messageId, int? messageIndex)
        => string.IsNullOrWhiteSpace(source) ? null : new ThreadForkDescriptor(source, messageId, messageIndex);
}
