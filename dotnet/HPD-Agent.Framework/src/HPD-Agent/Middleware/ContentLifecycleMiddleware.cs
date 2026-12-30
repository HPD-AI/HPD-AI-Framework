#pragma warning disable MEAI001
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>Runtime transport for a stored attachment before provider materialization.</summary>
public sealed class StoredContentReferenceContent : AIContent
{
    /// <summary>Creates a stored-content transport part.</summary>
    public StoredContentReferenceContent(ContentAddress address, string mediaType, string? name)
    {
        Address = address;
        MediaType = mediaType;
        Name = name;
    }

    /// <summary>Gets the exact stored address.</summary>
    public ContentAddress Address { get; }
    /// <summary>Gets the media type.</summary>
    public string MediaType { get; }
    /// <summary>Gets the optional filename.</summary>
    public string? Name { get; }
    /// <summary>
    /// Gets how many stored media the tool that made this one asks to have kept in the requests
    /// (<see cref="FunctionContentOutputs.OffloadAsync"/>); null when it asks for nothing.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? KeepNewest { get; init; }
}

/// <summary>Owns attachment upload and provider-boundary content materialization.</summary>
public sealed class ContentLifecycleMiddleware : IAgentMiddleware
{
    private readonly IContentStore? _store;

    /// <summary>Creates the content lifecycle middleware.</summary>
    public ContentLifecycleMiddleware(IContentStore? store = null) => _store = store;

    /// <inheritdoc />
    public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        if (context.Session is null ||
            _store is null &&
            context.ClientSet is null &&
            context.RunConfig.Clients.HostedFiles?.Override?.Client is null)
            return;
        var strategy = context.RunConfig.UploadStrategy;
        for (var messageIndex = 0; messageIndex < context.UserInputMessages.Count; messageIndex++)
        {
            var message = context.UserInputMessages[messageIndex];
            if (!message.Contents.Any(static content => content is DataContent { Data.Length: > 0 })) continue;
            var contents = new List<AIContent>(message.Contents.Count);
            foreach (var content in message.Contents)
                contents.Add(content is DataContent { Data.Length: > 0 } data
                    ? await UploadAsync(context, data, strategy, cancellationToken).ConfigureAwait(false)
                    : content);
            context.UserInputMessages[messageIndex] = Copy(message, contents);
        }
    }

    /// <inheritdoc />
    public async Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
    {
        if (_store is null || context.Session is null) return;
        // Stored media in tool results (FunctionContentOutputs.OffloadAsync), oldest first: only the newest are sent.
        var media = context.Messages.Sum(static m => m.Contents.Sum(static c => c is FunctionResultContent f ? StoredIn(f).Count() : 0));
        var keep = Kept(media, Window(ToolOutputResolution.Resolve(context.AgentConfig?.ToolOutputs, context.RunConfig), context.Messages));
        var seen = 0;
        for (var messageIndex = 0; messageIndex < context.Messages.Count; messageIndex++)
        {
            var message = context.Messages[messageIndex];
            if (!message.Contents.Any(static content => content is StoredContentReferenceContent || content is FunctionResultContent f && StoredIn(f).Any())) continue;
            var contents = new List<AIContent>(message.Contents.Count);
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case StoredContentReferenceContent stored:
                        contents.Add(await MaterializeAsync(context, stored, cancellationToken).ConfigureAwait(false));
                        break;
                    case FunctionResultContent result when result.Result is IEnumerable<AIContent> parts && StoredIn(result).Any():
                    {
                        var resolved = new List<AIContent>();
                        foreach (var part in parts)
                        {
                            if (part is not StoredContentReferenceContent stored) { resolved.Add(part); continue; }
                            resolved.Add(seen++ < media - keep
                                ? new TextContent($"[{stored.MediaType}{(stored.Name is null ? "" : " " + stored.Name)} from an earlier tool result, not sent again: content {stored.Address.ContentId}]")
                                : await MaterializeAsync(context, stored, cancellationToken).ConfigureAwait(false));
                        }
                        contents.Add(new FunctionResultContent(result.CallId, resolved)
                        {
                            Exception = result.Exception,
                            AdditionalProperties = result.AdditionalProperties,
                            RawRepresentation = result.RawRepresentation,
                        });
                        break;
                    }
                    default:
                        contents.Add(content);
                        break;
                }
            }
            context.Messages[messageIndex] = Copy(message, contents);
        }
    }

    private static IEnumerable<StoredContentReferenceContent> StoredIn(FunctionResultContent result) =>
        result.Result is IEnumerable<AIContent> parts ? parts.OfType<StoredContentReferenceContent>() : [];

    /// <summary>
    /// The window of stored media: what the agent or the run set; when neither did, the most any tool asked for, and never
    /// less than the default. The most, not the latest: a window that shrank would change old messages.
    /// </summary>
    internal static int Window(ToolOutputSettings settings, IEnumerable<ChatMessage> messages)
    {
        var window = settings.MaxModelMedia;
        if (Settings.IsSet(settings, "maxModelMedia")) return window;
        foreach (var message in messages)
            foreach (var content in message.Contents)
                if (content is FunctionResultContent result)
                    foreach (var stored in StoredIn(result)) window = Math.Max(window, stored.KeepNewest ?? 0);
        return window;
    }

    /// <summary>
    /// How many of <paramref name="total"/> stored media to send: all up to <paramref name="window"/>, then between
    /// window and twice the window less one. The oldest sent moves forward a window at a time, so a request repeats the
    /// one before it except at those steps, and the provider's prompt cache holds between them.
    /// </summary>
    internal static int Kept(int total, int window) =>
        total <= window ? total : window + (total - window) % window;

    private async Task<AIContent> UploadAsync(
        BeforeMessageTurnContext context,
        DataContent data,
        UploadStrategy strategy,
        CancellationToken cancellationToken)
    {
        var mediaType = data.MediaType ?? "application/octet-stream";
        var hosted = await ResolveHostedClientAsync(context.RunConfig, context.ClientSet, cancellationToken).ConfigureAwait(false);
        var useHosted = strategy == UploadStrategy.Hosted || strategy == UploadStrategy.Auto && hosted is not null;
        if (strategy == UploadStrategy.Hosted && hosted is null)
        {
            await context.PublishAsync(new HostedFileUploadFailedEvent(
                "UploadStrategy.Hosted requested but no HostedFileClient is available.")).ConfigureAwait(false);
            return data;
        }
        if (strategy == UploadStrategy.Local && _store is null)
        {
            await context.PublishAsync(new ContentUploadFailedEvent(
                "UploadStrategy.Local requested but no content store is configured.")).ConfigureAwait(false);
            return data;
        }
        if (useHosted && hosted is not null)
        {
            try
            {
                await using var source = new MemoryStream(data.Data.ToArray());
                var uploaded = await hosted.UploadAsync(
                    source,
                    mediaType,
                    data.Name ?? $"upload_{Guid.NewGuid():N}",
                    HostedFileOperationOptionsCompiler.Compile(context.RunConfig, context.ClientSet, "assistants"),
                    cancellationToken).ConfigureAwait(false);
                await context.PublishAsync(new HostedFileUploadedEvent(
                    uploaded.FileId, mediaType, data.Data.Length)).ConfigureAwait(false);
                return uploaded;
            }
            catch (Exception exception) when (strategy == UploadStrategy.Auto && _store is not null)
            {
                await context.PublishAsync(new HostedFileUploadFailedEvent(
                    $"Hosted upload failed: {exception.Message}")).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await context.PublishAsync(new HostedFileUploadFailedEvent(
                    $"Hosted upload failed: {exception.Message}")).ConfigureAwait(false);
                return data;
            }
        }
        if (_store is null) return data;
        try
        {
            var info = await _store.WriteBytesAsync(
                ContentScope.Create(context.SessionId ?? throw new InvalidOperationException("content_session_required")),
                data.Data.ToArray(),
                new ContentMetadata
                {
                    ContentType = mediaType,
                    Name = data.Name,
                    Origin = ContentSource.User,
                    Tags = context.ThreadId is { } threadId
                        ? new Dictionary<string, string> { ["kind"] = "upload", ["thread-id"] = threadId }
                        : new Dictionary<string, string> { ["kind"] = "upload" }
                },
                new ContentWriteOptions { Mode = ContentWriteMode.Create },
                cancellationToken).ConfigureAwait(false);
            await context.PublishAsync(new ContentUploadedEvent(
                info.Address.ContentId, mediaType, checked((int)info.SizeBytes))).ConfigureAwait(false);
            return new StoredContentReferenceContent(info.Address, mediaType, data.Name);
        }
        catch (Exception exception)
        {
            await context.PublishAsync(new ContentUploadFailedEvent(
                $"Local upload failed: {exception.Message}")).ConfigureAwait(false);
            return data;
        }
    }

    private async Task<AIContent> MaterializeAsync(
        BeforeIterationContext context,
        StoredContentReferenceContent stored,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(context.SessionId) ||
                !string.Equals(stored.Address.Scope.Value, context.SessionId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Content is outside the current session.");
            var info = await _store!.StatAsync(stored.Address, cancellationToken).ConfigureAwait(false)
                ?? throw new FileNotFoundException($"Content '{stored.Address.ContentId}' was not found.");
            var ownerThreadId = info.Tags?.GetValueOrDefault("thread-id");
            if (ownerThreadId is null ||
                !string.Equals(ownerThreadId, context.ThreadId, StringComparison.Ordinal) &&
                !string.Equals(ownerThreadId, context.Thread?.ForkedFrom, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Content is outside the current thread.");
            var direct = await _store.CreateReadUriAsync(info.Address, TimeSpan.FromMinutes(15), cancellationToken)
                .ConfigureAwait(false);
            if (direct is not null)
            {
                await context.PublishAsync(new ContentReferenceResolvedEvent(
                    new Uri($"stored-content://{stored.Address.ContentId}"),
                    ContentReferenceResolutionKind.DirectUri,
                    info.ContentType,
                    info.SizeBytes)).ConfigureAwait(false);
                return new UriContent(direct, info.ContentType);
            }
            var hosted = await ResolveHostedClientAsync(context.RunConfig, context.ClientSet, cancellationToken).ConfigureAwait(false);
            if (hosted is not null)
            {
                await using var opened = await _store.OpenReadAsync(info.Address, cancellationToken).ConfigureAwait(false)
                    ?? throw new FileNotFoundException();
                var hostedContent = await hosted.UploadAsync(
                    opened.Content,
                    info.ContentType,
                    info.Name,
                    HostedFileOperationOptionsCompiler.Compile(context.RunConfig, context.ClientSet, "assistants"),
                    cancellationToken).ConfigureAwait(false);
                await context.PublishAsync(new ContentReferenceResolvedEvent(
                    new Uri($"stored-content://{stored.Address.ContentId}"),
                    ContentReferenceResolutionKind.HostedFile,
                    info.ContentType,
                    info.SizeBytes)).ConfigureAwait(false);
                return hostedContent;
            }
            await using var result = await _store.OpenReadAsync(info.Address, cancellationToken).ConfigureAwait(false)
                ?? throw new FileNotFoundException();
            using var memory = new MemoryStream();
            await result.Content.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
            await context.PublishAsync(new ContentReferenceResolvedEvent(
                new Uri($"stored-content://{stored.Address.ContentId}"),
                ContentReferenceResolutionKind.BufferedData,
                info.ContentType,
                info.SizeBytes)).ConfigureAwait(false);
            return new DataContent(memory.ToArray(), info.ContentType) { Name = info.Name };
        }
        catch (Exception exception)
        {
            await context.PublishAsync(new ContentReferenceResolutionFailedEvent(
                new Uri($"stored-content://{stored.Address.ContentId}"),
                $"Resolution failed: {exception.Message}")).ConfigureAwait(false);
            return new TextContent($"[content unavailable: {stored.Address.ContentId}]");
        }
    }

    private static async ValueTask<IHostedFileClient?> ResolveHostedClientAsync(
        AgentRunConfig runConfig,
        AgentClientSet? clientSet,
        CancellationToken cancellationToken)
    {
        if (runConfig.Clients.HostedFiles?.Override?.Client is { } client) return client;
        return clientSet is null ? null : await clientSet.GetHostedFilesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ChatMessage Copy(ChatMessage source, IReadOnlyList<AIContent> contents) => new(source.Role, contents.ToList())
    {
        AuthorName = source.AuthorName,
        AdditionalProperties = source.AdditionalProperties,
        CreatedAt = source.CreatedAt,
        MessageId = source.MessageId,
        RawRepresentation = source.RawRepresentation
    };
}
