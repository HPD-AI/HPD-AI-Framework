using System.Text.Json;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Serialization;
using HPD.Agent.Providers;
using HPD.Agent.Permissions;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Hosting.Tests.Data;

/// <summary>
/// Tests for all DTOs to ensure proper JSON serialization/deserialization.
/// Critical for Native AOT compatibility and cross-platform type safety.
/// </summary>
public class DtoSerializationTests
{
    private static readonly AgentInputCodec InputCodec = new(ProviderComposition.Create([]));
    private readonly JsonSerializerOptions _options;

    public DtoSerializationTests()
    {
        _options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        _options.TypeInfoResolverChain.Add(HPDAgentApiJsonSerializerContext.Default);
        _options.TypeInfoResolverChain.Add(AgentEventJsonContext.Default);
    }

    [Theory]
    [InlineData(typeof(ThreadGraphDto))]
    [InlineData(typeof(ThreadRuntimeStateDto))]
    [InlineData(typeof(InputSubmissionDto))]
    [InlineData(typeof(ThreadForkResultDto))]
    [InlineData(typeof(ThreadExecutionCancellationDto))]
    [InlineData(typeof(ClientToolProviderSnapshot))]
    [InlineData(typeof(IReadOnlyList<ClientToolProviderSnapshot>))]
    public void ApiJsonContext_ProvidesMetadataForHttpResponseDtos(Type type)
    {
        HPDAgentApiJsonSerializerContext.Default.GetTypeInfo(type)
            .Should().NotBeNull();
    }

    [Fact]
    public void InputSubmissionResult_RoundTripsEveryAdmission()
    {
        AgentAdmission[] admissions =
        [
            new AgentAdmission.Started("e1", DateTimeOffset.UnixEpoch),
            new AgentAdmission.Joined("e1"),
            new AgentAdmission.Queued("e1"),
            new AgentAdmission.Interrupted("e1", "e2", DateTimeOffset.UnixEpoch),
            new AgentAdmission.Rejected("e1"),
            new AgentAdmission.NoExecution()
        ];
        foreach (var admission in admissions)
        {
            var dto = new InputSubmissionDto(admission, new AgentInputResult.NotRun(admission));
            var json = JsonSerializer.Serialize(dto, HPDAgentApiJsonSerializerContext.Default.InputSubmissionDto);
            var back = JsonSerializer.Deserialize(json, HPDAgentApiJsonSerializerContext.Default.InputSubmissionDto);
            back!.Admission.Should().Be(admission);
            back.Result.Should().BeOfType<AgentInputResult.NotRun>()
                .Which.Admission.Should().Be(admission);
        }
    }

    #region Serialization Round-Trip Tests

    [Fact]
    public void SessionDto_SerializesAndDeserializes_WithAllProperties()
    {
        // Arrange
        var original = new SessionDto(
            "session-123",
            DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(5),
            new Dictionary<string, object>
            {
                ["key1"] = "value1",
                ["key2"] = 42,
                ["key3"] = true
            });

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<SessionDto>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Id.Should().Be(original.Id);
        deserialized.CreatedAt.Should().BeCloseTo(original.CreatedAt, TimeSpan.FromMilliseconds(1));
        deserialized.LastActivity.Should().BeCloseTo(original.LastActivity, TimeSpan.FromMilliseconds(1));
        deserialized.Metadata.Should().NotBeNull();
        deserialized.Metadata!.Count.Should().Be(3);
    }

    [Fact]
    public void SessionDto_SerializesItsTitle_AndReadsItBackFromMetadata()
    {
        var original = new SessionDto(
            "session-123",
            DateTime.UtcNow,
            DateTime.UtcNow,
            new Dictionary<string, object> { [SessionDto.TitleMetadataKey] = "Release notes" });

        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<SessionDto>(json, _options);

        using (var document = JsonDocument.Parse(json))
            document.RootElement.GetProperty("title").GetString().Should().Be("Release notes");
        deserialized!.Title.Should().Be("Release notes");
        new SessionDto("s", DateTime.UtcNow, DateTime.UtcNow, null).Title.Should().BeNull();
    }

    [Fact]
    public void SessionDto_SerializesAndDeserializes_WithNullMetadata()
    {
        // Arrange
        var original = new SessionDto(
            "session-123",
            DateTime.UtcNow,
            DateTime.UtcNow,
            null);

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<SessionDto>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Metadata.Should().BeNull();
    }

    [Fact]
    public void ThreadDto_SerializesAndDeserializes_WithAllProperties()
    {
        // Arrange
        var original = new ThreadDto(
            Id: "thread-1",
            SessionId: "session-123",
            Name: "Main Thread",
            Description: "Primary conversation thread",
            ForkedFrom: "parent-thread",
            ForkedAtMessageId: "message-5",
            ForkedAtMessageIndex: 5,
            CreatedAt: DateTime.UtcNow,
            LastActivity: DateTime.UtcNow.AddMinutes(10),
            MessageCount: 25,
            Tags: new List<string> { "tag1", "tag2" },
            Ancestors: new Dictionary<string, string> { ["0"] = "root", ["1"] = "parent-thread" },
            TotalForks: 0,
            Metadata: new Dictionary<string, object> { ["purpose"] = "draft", ["priority"] = 2 });

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<ThreadDto>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Id.Should().Be(original.Id);
        deserialized.Id.Should().Be(original.Id);
        deserialized.Name.Should().Be(original.Name);
        deserialized.Description.Should().Be(original.Description);
        deserialized.ForkedFrom.Should().Be(original.ForkedFrom);
        deserialized.ForkedAtMessageId.Should().Be(original.ForkedAtMessageId);
        deserialized.ForkedAtMessageIndex.Should().Be(original.ForkedAtMessageIndex);
        deserialized.MessageCount.Should().Be(original.MessageCount);
        deserialized.Tags.Should().BeEquivalentTo(original.Tags);
        deserialized.Ancestors.Should().BeEquivalentTo(original.Ancestors);
        deserialized.Metadata.Should().NotBeNull();
        deserialized.Metadata!["purpose"].ToString().Should().Be("draft");
        deserialized.Metadata["priority"].ToString().Should().Be("2");
    }

    [Fact]
    public void ThreadDto_SerializesAndDeserializes_WithNullOptionalFields()
    {
        // Arrange
        var original = new ThreadDto(
            Id: "thread-1",
            SessionId: "session-123",
            Name: "Main",
            Description: null,
            ForkedFrom: null,
            ForkedAtMessageId: null,
            ForkedAtMessageIndex: null,
            CreatedAt: DateTime.UtcNow,
            LastActivity: DateTime.UtcNow,
            MessageCount: 0,
            Tags: new List<string>(),
            Ancestors: new Dictionary<string, string>(),
            TotalForks: 0);

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<ThreadDto>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Description.Should().BeNull();
        deserialized.ForkedFrom.Should().BeNull();
        deserialized.ForkedAtMessageIndex.Should().BeNull();
    }

    [Fact]
    public void ContentDto_SerializesAndDeserializes_Correctly()
    {
        // Arrange
        var original = new ContentDto(
            "content-123",
            "rev:123",
            "image/png",
            1024000,
            DateTime.UtcNow.ToString("O"));

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<ContentDto>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.ContentId.Should().Be(original.ContentId);
        deserialized.Version.Should().Be(original.Version);
        deserialized.ContentType.Should().Be(original.ContentType);
        deserialized.SizeBytes.Should().Be(original.SizeBytes);
        deserialized.CreatedAt.Should().Be(original.CreatedAt);
    }

    [Fact]
    public void CreateSessionRequest_SerializesAndDeserializes_Correctly()
    {
        // Arrange
        var original = new CreateSessionRequest("custom-session-id",
            new Dictionary<string, object> { ["project"] = "test" });

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<CreateSessionRequest>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.SessionId.Should().Be(original.SessionId);
        deserialized.Metadata.Should().NotBeNull();
    }

    [Fact]
    public void UpdateSessionRequest_SerializesAndDeserializes_Correctly()
    {
        // Arrange
        var original = new UpdateSessionRequest(
            new Dictionary<string, object?> { ["name"] = "Updated", ["archived"] = null });

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<UpdateSessionRequest>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Metadata.Should().NotBeNull();
        deserialized.Metadata!.Count.Should().Be(2);
    }

    [Fact]
    public void SearchSessionsRequest_SerializesAndDeserializes_Correctly()
    {
        // Arrange
        var original = new SearchSessionsRequest(
            new Dictionary<string, object> { ["project"] = "acme" },
            10,
            50);

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<SearchSessionsRequest>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Offset.Should().Be(original.Offset);
        deserialized.Limit.Should().Be(original.Limit);
    }

    [Fact]
    public void CreateThreadRequest_SerializesAndDeserializes_Correctly()
    {
        // Arrange
        var original = new CreateThreadRequest(
            "new-thread",
            "New Thread",
            "Thread description",
            null,
            new Dictionary<string, object> { ["workspaceId"] = "workspace-1" });

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<CreateThreadRequest>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.ThreadId.Should().Be(original.ThreadId);
        deserialized.Name.Should().Be(original.Name);
        deserialized.Description.Should().Be(original.Description);
        deserialized.Metadata.Should().NotBeNull();
        deserialized.Metadata!["workspaceId"].ToString().Should().Be("workspace-1");
    }

    [Fact]
    public void ForkThreadRequest_SerializesAndDeserializes_Correctly()
    {
        // Arrange
        var original = new ForkThreadRequest(
            "forked-thread",
            "message-5",
            "Forked Thread",
            "Fork description",
            null,
            new Dictionary<string, object> { ["variant"] = "formal" },
            new ApplyThreadForkCompaction(new CompactionSpecification
            {
                Point = new CompactAtCurrentHead(),
                Preservation = new PreservePreviousTurns(3),
                Strategy = new RemovalCompaction()
            }));

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<ForkThreadRequest>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.NewThreadId.Should().Be(original.NewThreadId);
        deserialized.FromMessageId.Should().Be(original.FromMessageId);
        deserialized.Name.Should().Be(original.Name);
        deserialized.Metadata.Should().NotBeNull();
        deserialized.Metadata!["variant"].ToString().Should().Be("formal");
        deserialized.Compaction.Should().NotBeNull();
        var forkCompaction = deserialized.Compaction.Should().BeOfType<ApplyThreadForkCompaction>().Subject;
        forkCompaction.Compaction.Preservation.Should().BeOfType<PreservePreviousTurns>()
            .Which.Count.Should().Be(3);
    }

    [Fact]
    public void UserMessagesInputEvent_SerializesAndDeserializes_WithRunConfig()
    {
        // Arrange
        var original = new UserMessagesInputEvent { Messages = [new ChatMessage(ChatRole.User, "Hello")],
            SessionId = "session-123",
            ThreadId = "main",
            AgentId = "default",
            RunConfig = new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = "anthropic", Backend = "platform",
                        Authentication = new ApiKeyProviderAuthentication { SecretKey = "anthropic:ApiKey" }
                    },
                    ModelName = "claude-sonnet-4-5",
                    Temperature = 0.7,
                    MaxOutputTokens = 4000
                }) },
                SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "Be concise" },
                Context = new AgentContextSettingsOverrides
                {
                    Properties = System.Collections.Immutable.ImmutableDictionary.CreateRange(new Dictionary<string, object> { ["key"] = "value" })
                },
                Security = new AgentSecuritySettingsOverrides
                {
                    PermissionOverrides = System.Collections.Immutable.ImmutableArray.Create(new PermissionOverride(new("file_write"), RequiresPermission: true))
                },
                Streaming = new StreamingSettingsOverrides { CoalesceDeltas = true }
            }
        };

        // Act
        var json = InputCodec.Serialize(original);
        var deserialized = InputCodec.Deserialize(json) as UserMessagesInputEvent;

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Messages.Should().ContainSingle();
        deserialized.Messages[0].Text.Should().Be("Hello");
        deserialized.SessionId.Should().Be(original.SessionId);
        deserialized.ThreadId.Should().Be(original.ThreadId);
        deserialized.AgentId.Should().Be(original.AgentId);
        deserialized.RunConfig.Should().NotBeNull();
        deserialized.RunConfig!.Clients.Chat.IsSpecified.Should().BeTrue();
        deserialized.RunConfig.Clients.Chat.GetValueOrDefault()!.Temperature.GetValueOrDefault().Should().Be(0.7);
        deserialized.RunConfig.Clients.Chat.GetValueOrDefault()!.MaxOutputTokens.GetValueOrDefault().Should().Be(4000);
        deserialized.RunConfig.Clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault().Should().Be("claude-sonnet-4-5");
        deserialized.RunConfig.SystemInstructions!.Append.Value.Should().Be("Be concise");
        deserialized.RunConfig.Context!.Properties.Value.Should().ContainKey("key");
        deserialized.RunConfig.EffectiveSecurity().PermissionOverrides.Should()
            .ContainSingle(value => value.Selector.FunctionName == "file_write");
        deserialized.RunConfig.Streaming!.CoalesceDeltas.Value.Should().BeTrue();
    }

    [Fact]
    public void CompactThreadInputEvent_SerializesAndDeserializes_AsDedicatedCommand()
    {
        var original = new CompactThreadInputEvent
        {
            SessionId = "session-123",
            ThreadId = "main",
            AgentId = "default",
            Request = new ThreadCompactionRequest
            {
                Continuation = CompactionContinuation.StopAfterCompaction,
                Compaction = new CompactionSpecification
                {
                    Point = new CompactAtCurrentHead(),
                    Preservation = new PreservePreviousTurns(2),
                    Strategy = new RemovalCompaction()
                }
            }
        };

        var json = InputCodec.Serialize(original);
        var deserialized = InputCodec.Deserialize(json) as CompactThreadInputEvent;

        deserialized.Should().NotBeNull();
        deserialized!.SessionId.Should().Be("session-123");
        deserialized.Request.Continuation.Should().Be(CompactionContinuation.StopAfterCompaction);
        deserialized.Request.Compaction.Preservation.Should().BeOfType<PreservePreviousTurns>()
            .Which.Count.Should().Be(2);
    }

    [Fact]
    public void ClientToolContentDto_SerializesAndDeserializes_Correctly()
    {
        // Arrange
        var original = new ClientToolContentDto("text", "Content value", null, null);

        // Act
        var json = JsonSerializer.Serialize(original, _options);
        var deserialized = JsonSerializer.Deserialize<ClientToolContentDto>(json, _options);

        // Assert
        deserialized.Should().NotBeNull();
        deserialized!.Type.Should().Be(original.Type);
        deserialized.Text.Should().Be(original.Text);
    }

    #endregion

    #region JSON Naming Conventions

    [Fact]
    public void AllDtos_UseCamelCase_InJsonOutput()
    {
        // Arrange
        var sessionDto = new SessionDto("s1", DateTime.UtcNow, DateTime.UtcNow, null);

        // Act
        var json = JsonSerializer.Serialize(sessionDto, _options);

        // Assert
        json.Should().Contain("\"id\""); // camelCase, not Id
        json.Should().Contain("\"createdAt\"");
        json.Should().Contain("\"lastActivity\"");
    }

    [Fact]
    public void AllDtos_OmitNullValues_InJsonOutput()
    {
        // Arrange
        var sessionDto = new SessionDto("s1", DateTime.UtcNow, DateTime.UtcNow, null);

        // Act
        var json = JsonSerializer.Serialize(sessionDto, _options);

        // Assert
        json.Should().NotContain("metadata"); // Null values should be omitted
    }

    #endregion
}
