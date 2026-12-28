using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Events.Core;
using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Xunit;
using SessionModel = global::HPD.Agent.Session;

#pragma warning disable MEAI001

namespace HPD.Agent.Tests.Middleware;

public class ContentLifecycleMiddlewareTests
{
    [Fact]
    public async Task BeforeMessageTurnAsync_NoDataContent_DoesNothing()
    {
        var middleware = new ContentLifecycleMiddleware();
        var session = new SessionModel("test-session");
        var message = new ChatMessage(ChatRole.User, "Hello");
        using var capture = new EventCapture();
        var context = CreateBeforeMessageTurnContext(session, message, capture.Coordinator);

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        Assert.Equal("Hello", context.UserInputMessages[0].Text);
        Assert.Empty(capture.Events);
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_StrategyLocal_WithContentStore_UploadsToStore()
    {
        var contentStore = new InMemoryContentStore();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var message = new ChatMessage(ChatRole.User, [
            new TextContent("Analyze:"),
            new DataContent(imageBytes, "image/png") { Name = "image.png" }
        ]);
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig { UploadStrategy = UploadStrategy.Local };
        var context = CreateBeforeMessageTurnContext(session, message, capture.Coordinator, runConfig);

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        Assert.Equal(2, context.UserInputMessages[0].Contents.Count);
        Assert.IsType<TextContent>(context.UserInputMessages[0].Contents[0]);
        var storedContent = Assert.IsType<StoredContentReferenceContent>(context.UserInputMessages[0].Contents[1]);
        Assert.Equal("image/png", storedContent.MediaType);

        var stored = await contentStore.ReadBytesAsync(storedContent.Address);
        Assert.NotNull(stored);
        Assert.Equal(imageBytes, stored);
        Assert.Single(await capture.WaitForAsync<ContentUploadedEvent>());
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_TransformedMessage_PreservesMessageIdentity()
    {
        var contentStore = new InMemoryContentStore();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var createdAt = new DateTimeOffset(2026, 6, 2, 12, 0, 0, TimeSpan.Zero);
        var raw = new object();
        var message = new ChatMessage(ChatRole.User, [
            new DataContent(new byte[] { 1, 2, 3 }, "application/pdf") { Name = "report.pdf" }
        ])
        {
            AuthorName = "ewoof",
            CreatedAt = createdAt,
            MessageId = "message-1",
            RawRepresentation = raw
        };
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig { UploadStrategy = UploadStrategy.Local };
        var context = CreateBeforeMessageTurnContext(session, message, capture.Coordinator, runConfig);

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        Assert.NotSame(message, context.UserInputMessages[0]);
        Assert.Equal("message-1", context.UserInputMessages[0].MessageId);
        Assert.Equal(createdAt, context.UserInputMessages[0].CreatedAt);
        Assert.Equal("ewoof", context.UserInputMessages[0].AuthorName);
        Assert.Same(raw, context.UserInputMessages[0].RawRepresentation);
        Assert.IsType<StoredContentReferenceContent>(Assert.Single(context.UserInputMessages[0].Contents));
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_StrategyHosted_UsesRunConfigHostedClient()
    {
        var hostedClient = new FakeHostedFileClient();
        var middleware = new ContentLifecycleMiddleware(store: null);
        var session = new SessionModel("test-session");
        var data = new DataContent(new byte[] { 1, 2, 3 }, "application/pdf") { Name = "report.pdf" };
        var message = new ChatMessage(ChatRole.User, [data]);
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig
        {
            UploadStrategy = UploadStrategy.Hosted,
            Clients = new ClientsSettings
            {
                HostedFiles = new HostedFilesClientSettings
                {
                    Override = ClientOverride<IHostedFileClient>.Borrow(
                        hostedClient,
                        "test",
                        "local",
                        "test.hosted-files")
                }
            }
        };
        var context = CreateBeforeMessageTurnContext(session, message, capture.Coordinator, runConfig);

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        var hosted = Assert.IsType<HostedFileContent>(Assert.Single(context.UserInputMessages[0].Contents));
        Assert.Equal("file-1", hosted.FileId);
        Assert.Equal("application/pdf", hosted.MediaType);
        Assert.Equal("report.pdf", hosted.Name);
        Assert.Equal("report.pdf", hostedClient.Uploads.Single().FileName);
        Assert.Single(await capture.WaitForAsync<HostedFileUploadedEvent>());
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_Auto_UsesResolvedHostedClientBeforeLocalStore()
    {
        var contentStore = new InMemoryContentStore();
        var hostedClient = new FakeHostedFileClient();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var message = new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "image/png")]);
        using var capture = new EventCapture();
        var context = CreateBeforeMessageTurnContext(
            session,
            message,
            capture.Coordinator,
            clientSet: CreateHostedClientSet(hostedClient));

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        Assert.IsType<HostedFileContent>(Assert.Single(context.UserInputMessages[0].Contents));
        Assert.Single(hostedClient.Uploads);
        Assert.Empty(await contentStore.QueryAsync(ContentScope.Create(session.Id)));
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_Hosted_CompilesResolvedFamilyOptions()
    {
        var hostedClient = new FakeHostedFileClient();
        var middleware = new ContentLifecycleMiddleware();
        var session = new SessionModel("test-session");
        var message = new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "image/png")]);
        using var capture = new EventCapture();
        var context = CreateBeforeMessageTurnContext(
            session,
            message,
            capture.Coordinator,
            new AgentRunConfig { UploadStrategy = UploadStrategy.Hosted },
            new AgentClientSet
            {
                ResolvedConfigs = new Dictionary<ProviderClientFamily, IProviderClientSettings>
                {
                    [ProviderClientFamily.HostedFiles] = new HostedFilesClientSettings
                    {
                        Scope = "project-7",
                        Purpose = "vision",
                        Limit = 25
                    }
                },
                ExecutionIdentities = HostedExecutionIdentities()
            }.WithClient(ProviderClientFamily.HostedFiles, hostedClient));

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        var options = Assert.Single(hostedClient.Uploads).Options;
        Assert.NotNull(options);
        Assert.Equal("project-7", options.Scope);
        Assert.Equal("vision", options.Purpose);
        Assert.Equal(25, options.Limit);
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_Auto_HostedFailureFallsBackToLocal()
    {
        var contentStore = new InMemoryContentStore();
        var hostedClient = new FakeHostedFileClient { ThrowOnUpload = true };
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var bytes = new byte[] { 9, 8, 7 };
        var message = new ChatMessage(ChatRole.User, [new DataContent(bytes, "image/png")]);
        using var capture = new EventCapture();
        var context = CreateBeforeMessageTurnContext(
            session,
            message,
            capture.Coordinator,
            clientSet: CreateHostedClientSet(hostedClient));

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        var storedContent = Assert.IsType<StoredContentReferenceContent>(Assert.Single(context.UserInputMessages[0].Contents));
        var stored = await contentStore.ReadBytesAsync(storedContent.Address);
        Assert.NotNull(stored);
        Assert.Equal(bytes, stored);
        Assert.Single(await capture.WaitForAsync<HostedFileUploadFailedEvent>());
        Assert.Single(await capture.WaitForAsync<ContentUploadedEvent>());
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_StrategyHosted_NoHostedClient_EmitsFailureKeepsOriginal()
    {
        var contentStore = new InMemoryContentStore();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var data = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var message = new ChatMessage(ChatRole.User, [data]);
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig { UploadStrategy = UploadStrategy.Hosted };
        var context = CreateBeforeMessageTurnContext(session, message, capture.Coordinator, runConfig);

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        Assert.Same(data, Assert.Single(context.UserInputMessages[0].Contents));
        Assert.Single(await capture.WaitForAsync<HostedFileUploadFailedEvent>());
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_MultipleDataContents_AllTransformed()
    {
        var contentStore = new InMemoryContentStore();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var message = new ChatMessage(ChatRole.User, [
            new TextContent("Compare:"),
            new DataContent(new byte[] { 0x89, 0x50, 0x4E }, "image/png"),
            new TextContent("and"),
            new DataContent(new byte[] { 0xFF, 0xD8, 0xFF }, "image/jpeg")
        ]);
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig { UploadStrategy = UploadStrategy.Local };
        var context = CreateBeforeMessageTurnContext(session, message, capture.Coordinator, runConfig);

        await middleware.BeforeMessageTurnAsync(context, CancellationToken.None);

        Assert.Equal(4, context.UserInputMessages[0].Contents.Count);
        Assert.IsType<TextContent>(context.UserInputMessages[0].Contents[0]);
        Assert.IsType<StoredContentReferenceContent>(context.UserInputMessages[0].Contents[1]);
        Assert.IsType<TextContent>(context.UserInputMessages[0].Contents[2]);
        Assert.IsType<StoredContentReferenceContent>(context.UserInputMessages[0].Contents[3]);
        Assert.Equal(2, (await capture.WaitForAsync<ContentUploadedEvent>(2)).Count);
    }

    private static BeforeMessageTurnContext CreateBeforeMessageTurnContext(
        SessionModel session,
        ChatMessage userMessage,
        EventCoordinator coordinator,
        AgentRunConfig? runConfig = null,
        AgentClientSet? clientSet = null)
    {
        var context = CreateAgentContext(session, coordinator, clientSet);
        return context.AsBeforeMessageTurn([userMessage], new List<ChatMessage>(), runConfig ?? new AgentRunConfig());
    }

    private static AgentClientSet CreateHostedClientSet(IHostedFileClient hostedClient) => new AgentClientSet
    {
        ExecutionIdentities = HostedExecutionIdentities()
    }.WithClient(ProviderClientFamily.HostedFiles, hostedClient);

    private static IReadOnlyDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> HostedExecutionIdentities() =>
        new Dictionary<ProviderClientFamily, ProviderClientExecutionIdentity>
        {
            [ProviderClientFamily.HostedFiles] = new()
            {
                ProviderKey = "test",
                BackendKey = "local",
                Family = ProviderClientFamily.HostedFiles,
                OperationAdapterKey = "test.hosted-files",
                UsageSemanticsKey = "test/default",
                SafeConfigurationFingerprint = "test-hosted-files"
            }
        };

    private static AgentContext CreateAgentContext(
        SessionModel session,
        EventCoordinator coordinator,
        AgentClientSet? clientSet = null)
    {
        var state = AgentLoopState.InitialSafe(
            new List<ChatMessage>(),
            "test-run",
            "TestAgent");

        return new AgentContext(
            "TestAgent",
            state,
            coordinator,
            session,
            new Thread(session.Id, "main"),
            CancellationToken.None,
            clientSet: clientSet);
    }

    private sealed class FakeHostedFileClient : IHostedFileClient
    {
        public List<(string? MediaType, string? FileName, HostedFileClientOptions? Options, byte[] Data)> Uploads { get; } = new();

        public bool ThrowOnUpload { get; init; }

        public Task<HostedFileContent> UploadAsync(
            Stream content,
            string? mediaType = null,
            string? fileName = null,
            HostedFileClientOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnUpload)
                throw new InvalidOperationException("upload failed");

            using var memory = new MemoryStream();
            content.CopyTo(memory);
            var data = memory.ToArray();
            Uploads.Add((mediaType, fileName, options, data));

            return Task.FromResult(new HostedFileContent($"file-{Uploads.Count}")
            {
                MediaType = mediaType,
                Name = fileName,
                SizeInBytes = data.Length,
                Purpose = options?.Purpose
            });
        }

        public Task<HostedFileDownloadStream> DownloadAsync(
            string fileId,
            HostedFileClientOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<HostedFileContent?> GetFileInfoAsync(
            string fileId,
            HostedFileClientOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<HostedFileContent?>(null);

        public IAsyncEnumerable<HostedFileContent> ListFilesAsync(
            HostedFileClientOptions? options = null,
            CancellationToken cancellationToken = default)
            => EmptyFiles();

        public Task<bool> DeleteAsync(
            string fileId,
            HostedFileClientOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }

        private static async IAsyncEnumerable<HostedFileContent> EmptyFiles()
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}

public class ContentLifecycleMaterializationTests
{
    [Fact]
    public async Task BeforeMessageTurnAsync_NoContentUris_DoesNothing()
    {
        var contentStore = new InMemoryContentStore();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var message = new ChatMessage(ChatRole.User, [
            new TextContent("Hello"),
            new UriContent(new Uri("https://example.com/image.png"), "image/png")
        ]);
        using var capture = new EventCapture();
        var context = CreateBeforeIterationContext(session, message, capture.Coordinator);

        await middleware.BeforeIterationAsync(context, CancellationToken.None);

        Assert.Equal(2, context.Messages[0].Contents.Count);
        Assert.IsType<TextContent>(context.Messages[0].Contents[0]);
        Assert.IsType<UriContent>(context.Messages[0].Contents[1]);
        Assert.Empty(capture.Events);
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_WithContentReference_ResolvesToDataContent()
    {
        var contentStore = new InMemoryContentStore();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var contentInfo = await contentStore.WriteBytesAsync(
            ContentScope.Create(session.Id),
            imageBytes,
            "image/png",
            new ContentMetadata
            {
                Origin = ContentSource.User,
                Tags = new Dictionary<string, string> { ["thread-id"] = "main" }
            });
        var storedContent = new StoredContentReferenceContent(
            contentInfo.Address, "image/png", "image.png");
        var message = new ChatMessage(ChatRole.User, [new TextContent("Analyze:"), storedContent]);
        using var capture = new EventCapture();
        var context = CreateBeforeIterationContext(session, message, capture.Coordinator);

        await middleware.BeforeIterationAsync(context, CancellationToken.None);

        var resolved = Assert.IsType<DataContent>(context.Messages[0].Contents[1]);
        Assert.Equal(imageBytes, resolved.Data.ToArray());
        Assert.Equal("image/png", resolved.MediaType);
        Assert.Equal(contentInfo.Address.ContentId, (await capture.WaitForAsync<ContentReferenceResolvedEvent>()).Single().ContentUri.Host);
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_ContentReferenceNotFound_KeepsOriginal()
    {
        var contentStore = new InMemoryContentStore();
        var middleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var storedContent = new StoredContentReferenceContent(
            ContentAddress.Create(ContentScope.Create(session.Id), "non-existent-id"),
            "image/png",
            "image.png");
        var message = new ChatMessage(ChatRole.User, [storedContent]);
        using var capture = new EventCapture();
        var context = CreateBeforeIterationContext(session, message, capture.Coordinator);

        await middleware.BeforeIterationAsync(context, CancellationToken.None);

        var unavailable = Assert.IsType<TextContent>(Assert.Single(context.Messages[0].Contents));
        Assert.Contains("content unavailable", unavailable.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await capture.WaitForAsync<ContentReferenceResolutionFailedEvent>());
    }

    [Fact]
    public async Task BeforeMessageTurnAsync_NoContentStore_DoesNothing()
    {
        var middleware = new ContentLifecycleMiddleware(store: null);
        var session = new SessionModel("test-session");
        var storedContent = new StoredContentReferenceContent(
            ContentAddress.Create(ContentScope.Create(session.Id), "any-id"),
            "image/png",
            "image.png");
        var message = new ChatMessage(ChatRole.User, [storedContent]);
        using var capture = new EventCapture();
        var context = CreateBeforeIterationContext(session, message, capture.Coordinator);

        await middleware.BeforeIterationAsync(context, CancellationToken.None);

        Assert.Same(storedContent, Assert.Single(context.Messages[0].Contents));
        Assert.Empty(capture.Events);
    }

    [Fact]
    public async Task OffloadAsync_StoresToolMediaAndReturnsTheReference_OrTheContentWithoutAStore()
    {
        var store = new InMemoryContentStore();
        var outputs = new FunctionContentOutputs(store, "test-session", "main", "call-7", "Capture");
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var reference = Assert.IsType<StoredContentReferenceContent>(
            await outputs.OffloadAsync(new DataContent(bytes, "image/png") { Name = "cap-1" }));
        Assert.Equal("image/png", reference.MediaType);
        Assert.Equal("cap-1", reference.Name);
        Assert.Equal(bytes, await store.ReadBytesAsync(reference.Address));
        var info = await store.StatAsync(reference.Address);
        Assert.Equal("tool-media", info!.Tags!["kind"]);
        Assert.Equal("main", info.Tags["thread-id"]);
        Assert.Equal("call-7", info.Tags["call-id"]);

        var inline = new DataContent(bytes, "image/png");
        Assert.Same(inline, await new FunctionContentOutputs().OffloadAsync(inline));
    }

    [Fact]
    public async Task BeforeIterationAsync_MaterializesStoredMediaInToolResults_AndSendsOnlyTheNewest()
    {
        var store = new InMemoryContentStore();
        var session = new SessionModel("test-session");
        var outputs = new FunctionContentOutputs(store, session.Id, "main", "call-1", "Capture");
        var parts = new List<AIContent> { new TextContent("{\"ok\":true}") };
        for (byte i = 0; i < 5; i++) parts.Add(await outputs.OffloadAsync(new DataContent(new byte[] { 0x89, i }, "image/png") { Name = $"cap-{i}" }));
        var result = new FunctionResultContent("call-1", parts) { AdditionalProperties = new() { ["kept"] = "yes" } };
        var message = new ChatMessage(ChatRole.Tool, [result]);
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxModelMedia = 2 } };
        var context = CreateBeforeIterationContext(session, message, capture.Coordinator, runConfig);

        await new ContentLifecycleMiddleware(store).BeforeIterationAsync(context, CancellationToken.None);

        var resolved = Assert.IsType<FunctionResultContent>(Assert.Single(context.Messages[0].Contents));
        Assert.Equal("yes", resolved.AdditionalProperties!["kept"]);
        var sent = Assert.IsAssignableFrom<IEnumerable<AIContent>>(resolved.Result).ToArray();
        Assert.IsType<TextContent>(sent[0]);
        // 5 media with a window of 2: 2 + (5 - 2) % 2 = 3 newest sent, the 2 oldest as notes.
        Assert.Contains("not sent again", Assert.IsType<TextContent>(sent[1]).Text);
        Assert.Contains("not sent again", Assert.IsType<TextContent>(sent[2]).Text);
        Assert.Equal(new byte[] { 0x89, 2 }, Assert.IsType<DataContent>(sent[3]).Data.ToArray());
        Assert.Equal(new byte[] { 0x89, 4 }, Assert.IsType<DataContent>(sent[5]).Data.ToArray());
    }

    [Theory]
    [InlineData(null, null, null, 3)]   // nobody asks: the default
    [InlineData(null, null, 10, 10)]    // a tool asks
    [InlineData(null, null, 2, 3)]      // never less than the default
    [InlineData(5, null, 10, 5)]        // the agent's own number is final
    [InlineData(3, null, 10, 3)]        // also when it is the default's
    [InlineData(null, 4, 10, 4)]        // and a run's
    public async Task The_media_window_is_what_is_set_else_the_most_a_tool_asks_for(int? agent, int? run, int? asked, int window)
    {
        static ToolOutputSettings? Set(int? n) => n is { } max ? new ToolOutputSettings { MaxModelMedia = max } : null;
        var outputs = new FunctionContentOutputs(new InMemoryContentStore(), "test-session", "main", "call-1", "Capture");
        async Task<ChatMessage> Shot(int? keep) => new(ChatRole.Tool, [new FunctionResultContent("call-1", new List<AIContent> { await outputs.OffloadAsync(new DataContent(new byte[] { 1 }, "image/png"), keep) })]);
        ChatMessage[] messages = [await Shot(asked), await Shot(null), await Shot(asked is null ? null : 1)];
        var settings = ToolOutputResolution.Resolve(Set(agent), run is null ? null : new AgentRunConfig { ToolOutputs = Set(run)! });
        Assert.Equal(window, ContentLifecycleMiddleware.Window(settings, messages));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await outputs.OffloadAsync(new DataContent(new byte[] { 1 }, "image/png"), 0));
    }

    [Theory]
    [InlineData(1, 3, 1)]
    [InlineData(3, 3, 3)]
    [InlineData(4, 3, 4)]
    [InlineData(5, 3, 5)]
    [InlineData(6, 3, 3)]
    [InlineData(7, 3, 4)]
    public void The_media_window_moves_a_window_at_a_time(int total, int window, int kept) =>
        Assert.Equal(kept, ContentLifecycleMiddleware.Kept(total, window));

    [Fact]
    public async Task RoundTrip_Upload_Then_Resolve()
    {
        var contentStore = new InMemoryContentStore();
        var uploadMiddleware = new ContentLifecycleMiddleware(contentStore);
        var resolveMiddleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var originalMessage = new ChatMessage(ChatRole.User, [new DataContent(imageBytes, "image/png")]);
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig { UploadStrategy = UploadStrategy.Local };
        var context = CreateBeforeMessageTurnContext(session, originalMessage, capture.Coordinator, runConfig);

        await uploadMiddleware.BeforeMessageTurnAsync(context, CancellationToken.None);
        var uploadedMessage = context.UserInputMessages[0];
        Assert.IsType<StoredContentReferenceContent>(uploadedMessage.Contents[0]);

        var iterationContext = CreateBeforeIterationContext(session, uploadedMessage, capture.Coordinator, runConfig);
        await resolveMiddleware.BeforeIterationAsync(iterationContext, CancellationToken.None);

        var resolved = Assert.IsType<DataContent>(iterationContext.Messages[0].Contents[0]);
        Assert.Equal(imageBytes, resolved.Data.ToArray());
        Assert.Equal("image/png", resolved.MediaType);
    }

    [Fact]
    public async Task RoundTrip_ContentReference_DoesNotResolveFromOtherThreadScope()
    {
        var contentStore = new InMemoryContentStore();
        var uploadMiddleware = new ContentLifecycleMiddleware(contentStore);
        var resolveMiddleware = new ContentLifecycleMiddleware(contentStore);
        var session = new SessionModel("test-session");
        var imageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var originalMessage = new ChatMessage(ChatRole.User, [new DataContent(imageBytes, "image/png")]);
        using var capture = new EventCapture();
        var runConfig = new AgentRunConfig { UploadStrategy = UploadStrategy.Local };
        var context = CreateBeforeMessageTurnContext(session, originalMessage, capture.Coordinator, runConfig, "main");

        await uploadMiddleware.BeforeMessageTurnAsync(context, CancellationToken.None);
        var uploadedMessage = context.UserInputMessages[0];
        var contentReference = Assert.IsType<StoredContentReferenceContent>(uploadedMessage.Contents[0]);

        var siblingContext = CreateBeforeIterationContext(session, uploadedMessage, capture.Coordinator, runConfig, "alternate");
        await resolveMiddleware.BeforeIterationAsync(siblingContext, CancellationToken.None);

        Assert.IsType<TextContent>(Assert.Single(siblingContext.Messages[0].Contents));
        Assert.Single(await capture.WaitForAsync<ContentReferenceResolutionFailedEvent>());
    }

    [Fact]
    public async Task DurableStore_RestartAndDirectForkMaterializeStoredAttachment()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hpd-lifecycle-{Guid.NewGuid():N}");
        try
        {
            var session = new SessionModel("test-session");
            var bytes = new byte[] { 1, 2, 3, 4 };
            using (var capture = new EventCapture())
            {
                var upload = new ContentLifecycleMiddleware(new LocalFileContentStore(root));
                var context = CreateBeforeMessageTurnContext(
                    session,
                    new ChatMessage(ChatRole.User, [new DataContent(bytes, "application/pdf")]),
                    capture.Coordinator,
                    new AgentRunConfig { UploadStrategy = UploadStrategy.Local });
                await upload.BeforeMessageTurnAsync(context, CancellationToken.None);
            }

            StoredContentReferenceContent stored;
            using (var capture = new EventCapture())
            {
                var reopened = new ContentLifecycleMiddleware(new LocalFileContentStore(root));
                var upload = CreateBeforeMessageTurnContext(
                    session,
                    new ChatMessage(ChatRole.User, [new DataContent(bytes, "application/pdf")]),
                    capture.Coordinator,
                    new AgentRunConfig { UploadStrategy = UploadStrategy.Local });
                await reopened.BeforeMessageTurnAsync(upload, CancellationToken.None);
                stored = Assert.IsType<StoredContentReferenceContent>(
                    Assert.Single(upload.UserInputMessages[0].Contents));
            }

            using (var capture = new EventCapture())
            {
                var reopened = new ContentLifecycleMiddleware(new LocalFileContentStore(root));
                var context = CreateBeforeIterationContext(
                    session,
                    new ChatMessage(ChatRole.User, [stored]),
                    capture.Coordinator,
                    threadId: "fork",
                    forkedFrom: "main");
                await reopened.BeforeIterationAsync(context, CancellationToken.None);
                var materialized = Assert.IsType<DataContent>(
                    Assert.Single(context.Messages[0].Contents));
                Assert.Equal(bytes, materialized.Data.ToArray());
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void StoredContentReference_RoundTripsThroughDurableAIContentContract()
    {
        var content = new StoredContentReferenceContent(
            ContentAddress.Create(
                ContentScope.Create("test-session"),
                "content-1",
                "version-1",
                "abcdef"),
            "application/pdf",
            "report.pdf") { KeepNewest = 10 };
        var message = new ChatMessage(ChatRole.User, [content])
        {
            MessageId = "message-1",
            AuthorName = "user"
        };
        var typeInfo = (JsonTypeInfo<ChatMessage>)SessionJsonContext.CombinedOptions.GetTypeInfo(
            typeof(ChatMessage));
        var json = JsonSerializer.Serialize(message, typeInfo);
        Assert.Contains("hpd:stored-content-reference", json, StringComparison.Ordinal);
        var restored = JsonSerializer.Deserialize(json, typeInfo)!;
        var stored = Assert.IsType<StoredContentReferenceContent>(Assert.Single(restored.Contents));

        Assert.Equal("test-session", stored.Address.Scope.Value);
        Assert.Equal("content-1", stored.Address.ContentId);
        Assert.Equal("version-1", stored.Address.Version);
        Assert.Equal("application/pdf", stored.MediaType);
        Assert.Equal("report.pdf", stored.Name);
        Assert.Equal(10, stored.KeepNewest);
        Assert.Equal("message-1", restored.MessageId);
        Assert.Equal("user", restored.AuthorName);
    }

    private static BeforeIterationContext CreateBeforeIterationContext(
        SessionModel session,
        ChatMessage userMessage,
        EventCoordinator coordinator,
        AgentRunConfig? runConfig = null,
        string threadId = "main",
        string? forkedFrom = null)
    {
        var state = AgentLoopState.InitialSafe(
            new List<ChatMessage>(),
            "test-run",
            "TestAgent");

        var thread = new Thread(session.Id, threadId) { ForkedFrom = forkedFrom };
        var context = new AgentContext(
            "TestAgent",
            state,
            coordinator,
            session,
            thread,
            CancellationToken.None);

        return context.AsBeforeIteration(
            0,
            new List<ChatMessage> { userMessage },
            new ChatOptions(),
            runConfig ?? new AgentRunConfig());
    }

    private static BeforeMessageTurnContext CreateBeforeMessageTurnContext(
        SessionModel session,
        ChatMessage userMessage,
        EventCoordinator coordinator,
        AgentRunConfig? runConfig = null,
        string threadId = "main")
    {
        var state = AgentLoopState.InitialSafe(
            new List<ChatMessage>(),
            "test-run",
            "TestAgent");

        var context = new AgentContext(
            "TestAgent",
            state,
            coordinator,
            session,
            new Thread(session.Id, threadId),
            CancellationToken.None);

        return context.AsBeforeMessageTurn([userMessage], new List<ChatMessage>(), runConfig ?? new AgentRunConfig());
    }
}

internal sealed class EventCapture : IDisposable
{
    private readonly object _gate = new();
    private readonly IDisposable _subscription;

    public EventCapture()
    {
        Coordinator = new EventCoordinator();
        _subscription = Coordinator.SubscribeAny(evt =>
        {
            if (evt is AgentEvent agentEvent)
            {
                lock (_gate)
                {
                    Events.Add(agentEvent);
                }
            }

            return ValueTask.CompletedTask;
        });
    }

    public EventCoordinator Coordinator { get; }

    public List<AgentEvent> Events { get; } = new();

    public async Task<List<TEvent>> WaitForAsync<TEvent>(int count = 1)
        where TEvent : AgentEvent
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            lock (_gate)
            {
                var matching = Events.OfType<TEvent>().ToList();
                if (matching.Count >= count)
                    return matching;
            }

            await Task.Delay(10);
        }

        lock (_gate)
        {
            return Events.OfType<TEvent>().ToList();
        }
    }

    public void Dispose()
    {
        _subscription.Dispose();
        Coordinator.Dispose();
    }
}
