using System.Text;
using HPD.Agent;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.Middleware;
using HPD.Events;
using HPD.Events.Core;
using HPDOS.ToolHarnesses.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Coding.Tests;

[Collection(CurrentDirectoryCollection.Name)]
public sealed class WriteFileTests : IDisposable
{
    private readonly string _originalCwd = Directory.GetCurrentDirectory();
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hpd-write-file-tests-{Guid.NewGuid():N}");

    public WriteFileTests()
    {
        Directory.CreateDirectory(_tempRoot);
        Directory.SetCurrentDirectory(_tempRoot);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalCwd);
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void WriteFile_RequiresPermission()
    {
        var method = typeof(CodingToolHarness).GetMethod(nameof(CodingToolHarness.WriteFile));

        method.Should().NotBeNull();
        method!.GetCustomAttributes(typeof(RequiresPermissionAttribute), inherit: false)
            .Should().ContainSingle();
    }

    [Fact]
    public async Task WriteFile_RejectsMissingPathAndNullContent()
    {
        var toolharness = CodingHarnessTestFactory.Create();

        var missingPath = await WriteFileTextAsync(CreateAgentContext(), toolharness, " ", "content");
        var nullContent = await WriteFileTextAsync(CreateAgentContext(), toolharness, "A.cs", null!);

        missingPath.Should().Contain("kind=\"invalid_arguments\"");
        missingPath.Should().Contain("Path is required.");
        nullContent.Should().Contain("kind=\"invalid_arguments\"");
        nullContent.Should().Contain("Content is required.");
    }

    [Fact]
    public async Task WriteFile_AllowsEmptyContent()
    {
        var result = await WriteFileTextAsync(CreateAgentContext(), CodingHarnessTestFactory.Create(), "empty.txt", string.Empty);

        result.Should().Contain("mode=\"create\"");
        File.ReadAllText("empty.txt").Should().BeEmpty();
    }

    [Fact]
    public async Task WriteFile_PropagatesSharedGuardErrors()
    {
        Directory.CreateDirectory("dir");
        await File.WriteAllBytesAsync("binary.bin", [0x01, 0x00, 0x02]);
        await File.WriteAllTextAsync("notebook.ipynb", "{}");
        await using (var stream = new FileStream("large.txt", FileMode.Create, FileAccess.Write))
            stream.SetLength(50L * 1024 * 1024 + 1);

        var toolharness = CodingHarnessTestFactory.Create();

        (await WriteFileTextAsync(CreateAgentContext(), toolharness, "dir", "x")).Should().Contain("kind=\"path_is_directory\"");
        (await WriteFileTextAsync(CreateAgentContext(), toolharness, "/dev/zero", "x")).Should().Contain("Absolute execution paths are not model-facing workspace addresses.");
        (await WriteFileTextAsync(CreateAgentContext(), toolharness, "//server/share/file.txt", "x")).Should().Contain("UNC and network-style paths are not workspace addresses.");
        (await WriteFileTextAsync(CreateAgentContext(), toolharness, "binary.bin", "x")).Should().Contain("kind=\"binary_file\"");
        (await WriteFileTextAsync(CreateAgentContext(), toolharness, "notebook.ipynb", "x")).Should().Contain("kind=\"notebook_file\"");
        (await WriteFileTextAsync(CreateAgentContext(), toolharness, "large.txt", "x")).Should().Contain("kind=\"file_too_large\"");
    }

    [Fact]
    public async Task WriteFile_CreatesMissingFileAndParents()
    {
        var agentContext = CreateAgentContext();

        var result = await WriteFileTextAsync(agentContext, CodingHarnessTestFactory.Create(), "src/NewFile.cs", "class NewFile {}\n");

        result.Should().Contain("mode=\"create\"");
        result.Should().Contain("changed=\"true\"");
        result.Should().Contain("created=\"true\"");
        result.Should().Contain("event_emitted=\"true\"");
        File.ReadAllText(Path.Combine("src", "NewFile.cs")).Should().Be("class NewFile {}\n");
        GetReadFileState(agentContext)!.FilesByPath["src/NewFile.cs"].Coverage.Should().Be(ReadFileCoverage.FullFile);
    }

    [Fact]
    public async Task WriteFile_FillsExistingEmptyFileWithoutPriorRead()
    {
        await File.WriteAllTextAsync("empty.txt", string.Empty);

        var result = await WriteFileTextAsync(CreateAgentContext(), CodingHarnessTestFactory.Create(), "empty.txt", "filled\n");

        result.Should().Contain("mode=\"fill_empty\"");
        result.Should().Contain("changed=\"true\"");
        File.ReadAllText("empty.txt").Should().Be("filled\n");
    }

    [Fact]
    public async Task WriteFile_ExistingNonEmptyFileRequiresFullRead()
    {
        await File.WriteAllTextAsync("A.cs", "class A {}\n");

        var result = await WriteFileTextAsync(CreateAgentContext(), CodingHarnessTestFactory.Create(), "A.cs", "class B {}\n");

        result.Should().Contain("kind=\"not_read\"");
        File.ReadAllText("A.cs").Should().Be("class A {}\n");
    }

    [Fact]
    public async Task WriteFile_RejectsPartialAndTruncatedPriorReads()
    {
        await File.WriteAllTextAsync("partial.cs", "one\ntwo\nthree\n");
        var longLine = new string('x', 2200);
        await File.WriteAllTextAsync("truncated.cs", $"{longLine}\nsecond\n");
        var toolharness = CodingHarnessTestFactory.Create();

        var partialContext = CreateAgentContext();
        await ReadFileTextAsync(partialContext, toolharness, "partial.cs", offset: 2, limit: 1);
        var partial = await WriteFileTextAsync(partialContext, toolharness, "partial.cs", "rewrite\n");

        var truncatedContext = CreateAgentContext();
        await ReadFileTextAsync(truncatedContext, toolharness, "truncated.cs");
        var truncated = await WriteFileTextAsync(truncatedContext, toolharness, "truncated.cs", "rewrite\n");

        partial.Should().Contain("kind=\"partial_read\"");
        truncated.Should().Contain("kind=\"partial_read\"");
    }

    [Fact]
    public async Task WriteFile_RejectsStaleLengthOrTimestamp()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var agentContext = CreateAgentContext();
        var toolharness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(agentContext, toolharness, "A.cs");
        await File.WriteAllTextAsync("A.cs", "changed externally\n");

        var result = await WriteFileTextAsync(agentContext, toolharness, "A.cs", "after\n");

        result.Should().Contain("kind=\"stale_read\"");
    }

    [Fact]
    public async Task WriteFile_RejectsRewriteWhenFileIsDeletedBeforeFinalSnapshot()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var harness = CodingHarnessTestFactory.Create();
        var workspace = TestRuntimeWorkspace.Create(
            Directory.GetCurrentDirectory(),
            rootId: "default");
        var context = CreateAgentContext(workspace: workspace);
        await ReadFileTextAsync(context, harness, "A.cs");
        context.RuntimeCapabilities.Set(
            TestRuntimeWorkspace.WithMutationBeforeTextRead(
                workspace,
                readNumber: 2,
                () => File.Delete("A.cs")));

        var result = await WriteFileTextAsync(
            context,
            harness,
            "A.cs",
            "after\n");

        result.Should().Contain("kind=\"stale_read\"");
        File.Exists("A.cs").Should().BeFalse();
    }

    [Fact]
    public async Task WriteFile_RejectsRewriteWhenFileIsDeletedAfterReadBeforeToolValidation()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var harness = CodingHarnessTestFactory.Create();
        var context = CreateAgentContext();
        await ReadFileTextAsync(context, harness, "A.cs");
        File.Delete("A.cs");

        var result = await WriteFileTextAsync(
            context,
            harness,
            "A.cs",
            "after\n");

        result.Should().Contain("kind=\"stale_read\"");
        File.Exists("A.cs").Should().BeFalse();
    }

    [Fact]
    public async Task WriteFile_RejectsRewriteWhenFileIsEmptiedBeforeFinalSnapshot()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var harness = CodingHarnessTestFactory.Create();
        var workspace = TestRuntimeWorkspace.Create(
            Directory.GetCurrentDirectory(),
            rootId: "default");
        var context = CreateAgentContext(workspace: workspace);
        await ReadFileTextAsync(context, harness, "A.cs");
        context.RuntimeCapabilities.Set(
            TestRuntimeWorkspace.WithMutationBeforeTextRead(
                workspace,
                readNumber: 2,
                () => File.WriteAllText("A.cs", string.Empty)));

        var result = await WriteFileTextAsync(
            context,
            harness,
            "A.cs",
            "after\n");

        result.Should().Contain("kind=\"stale_read\"");
        File.ReadAllText("A.cs").Should().BeEmpty();
    }

    [Fact]
    public async Task WriteFile_RejectsFillWhenFileIsDeletedBeforeFinalSnapshot()
    {
        await File.WriteAllTextAsync("empty.txt", string.Empty);
        var harness = CodingHarnessTestFactory.Create();
        var workspace = TestRuntimeWorkspace.Create(
            Directory.GetCurrentDirectory(),
            rootId: "default");
        var context = CreateAgentContext(workspace: workspace);
        context.RuntimeCapabilities.Set(
            TestRuntimeWorkspace.WithMutationBeforeTextRead(
                workspace,
                readNumber: 2,
                () => File.Delete("empty.txt")));

        var result = await WriteFileTextAsync(
            context,
            harness,
            "empty.txt",
            "after\n");

        result.Should().Contain("kind=\"stale_read\"");
        File.Exists("empty.txt").Should().BeFalse();
    }

    [Fact]
    public async Task WriteFile_RejectsCreationWhenFileAppearsBeforeFinalSnapshot()
    {
        var harness = CodingHarnessTestFactory.Create();
        var workspace = TestRuntimeWorkspace.Create(
            Directory.GetCurrentDirectory(),
            rootId: "default");
        var context = CreateAgentContext(workspace: workspace);
        context.RuntimeCapabilities.Set(
            TestRuntimeWorkspace.WithMutationBeforeInfo(
                workspace,
                readNumber: 2,
                () => File.WriteAllText("created.txt", "external\n")));

        var result = await WriteFileTextAsync(
            context,
            harness,
            "created.txt",
            "agent\n");

        result.Should().Contain("kind=\"stale_read\"");
        File.ReadAllText("created.txt").Should().Be("external\n");
    }

    [Fact]
    public async Task WriteFile_RejectsChangedContentWithSameSizeAndTimestamp()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var context = CreateAgentContext();
        var harness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(context, harness, "A.cs");
        var originalTimestamp = File.GetLastWriteTimeUtc("A.cs");

        await File.WriteAllTextAsync("A.cs", "after!\n");
        File.SetLastWriteTimeUtc("A.cs", originalTimestamp);
        var result = await WriteFileTextAsync(
            context,
            harness,
            "A.cs",
            "rewritten\n");

        result.Should().Contain("kind=\"stale_read\"");
        File.ReadAllText("A.cs").Should().Be("after!\n");
    }

    [Fact]
    public async Task WriteFile_UsesConfiguredMutableFileLimit()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var context = CreateAgentContext();
        var harness = CodingHarnessTestFactory.Create(
            fileMutationConfig: new FileMutationConfig
            {
                MaxMutableFileBytes = 4
            });
        await ReadFileTextAsync(context, harness, "A.cs");

        var result = await WriteFileTextAsync(
            context,
            harness,
            "A.cs",
            "after\n");

        result.Should().Contain("kind=\"file_too_large\"");
        File.ReadAllText("A.cs").Should().Be("before\n");
    }

    [Fact]
    public async Task WriteFile_ValidatesDirectHarnessConfiguration()
    {
        var harness = CodingHarnessTestFactory.Create(
            fileMutationConfig: new FileMutationConfig
            {
                MaxMutableFileBytes = 0
            });

        var act = () => WriteFileTextAsync(
            CreateAgentContext(),
            harness,
            "A.cs",
            "content");

        var error = await act.Should()
            .ThrowAsync<AgentRunConfigurationException>();
        error.Which.Code.Should().Be("CodingFileMutationSettingsInvalid");
    }

    [Fact]
    public async Task WriteFile_AllowsTimestampOnlyChangeWhenContentHashIsUnchanged()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var agentContext = CreateAgentContext();
        var toolharness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(agentContext, toolharness, "A.cs");
        File.SetLastWriteTimeUtc("A.cs", DateTime.UtcNow.AddMinutes(2));

        var result = await WriteFileTextAsync(agentContext, toolharness, "A.cs", "after\n");

        result.Should().Contain("mode=\"rewrite\"");
        result.Should().Contain("changed=\"true\"");
        File.ReadAllText("A.cs").Should().Be("after\n");
    }

    [Fact]
    public async Task WriteFile_RewritesAfterFullReadAndNoOpDoesNotEmitEvent()
    {
        await File.WriteAllTextAsync("A.cs", "before\n");
        var agentContext = CreateAgentContext();
        var toolharness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(agentContext, toolharness, "A.cs");

        var rewrite = await WriteFileTextAsync(agentContext, toolharness, "A.cs", "after\n");
        var noOp = await WriteFileTextAsync(agentContext, toolharness, "A.cs", "after\n");

        rewrite.Should().Contain("mode=\"rewrite\"");
        rewrite.Should().Contain("changed=\"true\"");
        rewrite.Should().Contain("event_emitted=\"true\"");
        noOp.Should().Contain("changed=\"false\"");
        noOp.Should().Contain("event_emitted=\"false\"");
    }

    [Fact]
    public async Task WriteFile_PreservesCallerProvidedLineEndings()
    {
        var toolharness = CodingHarnessTestFactory.Create();
        await WriteFileTextAsync(CreateAgentContext(), toolharness, "lf.txt", "one\ntwo\n");
        await WriteFileTextAsync(CreateAgentContext(), toolharness, "crlf.txt", "one\r\ntwo\r\n");

        File.ReadAllText("lf.txt").Should().Be("one\ntwo\n");
        File.ReadAllText("crlf.txt").Should().Be("one\r\ntwo\r\n");
    }

    [Fact]
    public async Task WriteFile_DoesNotForceOldLineEndingsOnRewrite()
    {
        await File.WriteAllTextAsync("old-crlf.txt", "one\r\ntwo\r\n");
        var agentContext = CreateAgentContext();
        var toolharness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(agentContext, toolharness, "old-crlf.txt");

        await WriteFileTextAsync(agentContext, toolharness, "old-crlf.txt", "three\nfour\n");

        File.ReadAllText("old-crlf.txt").Should().Be("three\nfour\n");
    }

    [Fact]
    public async Task WriteFile_UsesUtf8WithoutBomForWorkspaceText()
    {
        await File.WriteAllTextAsync("bom.txt", "before\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var agentContext = CreateAgentContext();
        var toolharness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(agentContext, toolharness, "bom.txt");

        await WriteFileTextAsync(agentContext, toolharness, "bom.txt", "after\n");
        await WriteFileTextAsync(CreateAgentContext(), toolharness, "new.txt", "new\n");

        (await File.ReadAllBytesAsync("bom.txt"))[..3].Should().NotEqual([0xEF, 0xBB, 0xBF]);
        (await File.ReadAllBytesAsync("new.txt"))[..3].Should().NotEqual([0xEF, 0xBB, 0xBF]);
    }

    [Fact]
    public async Task WriteFile_RejectsOmissionPlaceholdersButAllowsStringLiteralText()
    {
        var toolharness = CodingHarnessTestFactory.Create();

        var rejected = await WriteFileTextAsync(CreateAgentContext(), toolharness, "bad.cs", "class A\n{\n    // rest of methods ...\n}\n");
        var allowed = await WriteFileTextAsync(CreateAgentContext(), toolharness, "ok.cs", "const string s = \"rest of methods ...\";\n");

        rejected.Should().Contain("kind=\"new_omission_placeholder\"");
        allowed.Should().Contain("changed=\"true\"");
    }

    [Fact]
    public async Task WriteFile_XmlOmitsContentAndDiffButIncludesHashLengthAndLines()
    {
        var result = await WriteFileTextAsync(CreateAgentContext(), CodingHarnessTestFactory.Create(), "A.cs", "secret content\nline2\n");

        result.Should().StartWith("<write_file ");
        result.Should().Contain("content_hash=\"sha256:");
        result.Should().Contain("byte_length=\"");
        result.Should().Contain("first_changed_line=\"");
        result.Should().Contain("last_changed_line=\"");
        result.Should().NotContain("secret content");
        result.Should().NotContain("---");
        result.Should().NotContain("+++");
    }

    [Fact]
    public async Task WriteFile_SetsMutationMetadataWithKindAndByteLength()
    {
        var agentContext = CreateAgentContext();
        var result = await WriteFileWithContextAsync(agentContext, CodingHarnessTestFactory.Create(), "A.cs", "class A {}\n");

        result.Metadata.TryGet<CodingFileMutationSnapshot>(
            CodingToolMetadataKeys.FileMutationSnapshot,
            out var mutation).Should().BeTrue();
        mutation!.ToolName.Should().Be("WriteFile");
        mutation.Kind.Should().Be(CodingFileMutationKind.Created);
        mutation.ByteLength.Should().Be(Encoding.UTF8.GetByteCount("class A {}\n"));
        mutation.Text.Should().Be("class A {}\n");
    }

    [Fact]
    public async Task WriteFile_EmitsFileWriteAppliedEventWithSharedMutationData()
    {
        using var coordinator = new EventCoordinator();
        await using var inbox = coordinator.CreateInbox<FileWriteAppliedEvent>();
        var agentContext = CreateAgentContext(coordinator);
        var content = "class A {}\n";

        var result = await WriteFileTextAsync(agentContext, CodingHarnessTestFactory.Create(), "A.cs", content);

        result.Should().Contain("event_emitted=\"true\"");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writeEvent = await inbox.Reader.ReadAsync(timeout.Token);
        writeEvent.ToolCallId.Should().Be("call-1");
        writeEvent.FunctionName.Should().Be(nameof(CodingToolHarness.WriteFile));
        writeEvent.Path.Should().Be("A.cs");
        writeEvent.Mode.Should().Be(FileWriteMode.Create);
        writeEvent.MutationKind.Should().Be(CodingFileMutationKind.Created);
        writeEvent.Created.Should().BeTrue();
        writeEvent.Changed.Should().BeTrue();
        writeEvent.Before.Text.Should().BeEmpty();
        writeEvent.After.Text.Should().Be(content);
        writeEvent.After.ByteLength.Should().Be(Encoding.UTF8.GetByteCount(content));
        writeEvent.TextEdits.Should().ContainSingle()
            .Which.NewText.Should().Be(content);
        writeEvent.Hunks.Should().NotBeEmpty();
        writeEvent.DiffStat.AddedLines.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task WriteFile_NoOpDoesNotSetMutationMetadataOrEmitEvent()
    {
        await File.WriteAllTextAsync("A.cs", "same\n");
        using var coordinator = new EventCoordinator();
        var events = new List<FileWriteAppliedEvent>();
        using var subscription = coordinator.Subscribe<FileWriteAppliedEvent>(evt =>
        {
            events.Add(evt);
            return ValueTask.CompletedTask;
        });
        var agentContext = CreateAgentContext(coordinator);
        var toolharness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(agentContext, toolharness, "A.cs");

        var result = await WriteFileWithContextAsync(agentContext, toolharness, "A.cs", "same\n");

        ResultToString(result.Result).Should().Contain("changed=\"false\"");
        ResultToString(result.Result).Should().Contain("event_emitted=\"false\"");
        events.Should().BeEmpty();
        result.Metadata.TryGet<CodingFileMutationSnapshot>(
            CodingToolMetadataKeys.FileMutationSnapshot,
            out _).Should().BeFalse();
    }

    [Fact]
    public async Task WriteFile_ExistingUtf16ContentIsCanonicalizedAsUtf8()
    {
        await File.WriteAllTextAsync("utf16.txt", "before\n", Encoding.Unicode);
        var agentContext = CreateAgentContext();
        var toolharness = CodingHarnessTestFactory.Create();
        await ReadFileTextAsync(agentContext, toolharness, "utf16.txt");

        var result = await WriteFileWithContextAsync(agentContext, toolharness, "utf16.txt", "after\n");

        var expectedLength = Encoding.UTF8.GetByteCount("after\n");
        ResultToString(result.Result).Should().Contain($"byte_length=\"{expectedLength}\"");
        new FileInfo("utf16.txt").Length.Should().Be(expectedLength);
        result.Metadata.TryGet<CodingFileMutationSnapshot>(
            CodingToolMetadataKeys.FileMutationSnapshot,
            out var mutation).Should().BeTrue();
        mutation!.ByteLength.Should().Be(expectedLength);
        (await File.ReadAllBytesAsync("utf16.txt"))[..2].Should().NotEqual([0xFF, 0xFE]);
    }

    private static async Task<string> ReadFileTextAsync(
        AgentContext agentContext,
        CodingToolHarness toolharness,
        string path,
        int offset = 1,
        int limit = 2000)
    {
        var beforeContext = CreateBeforeFunctionContext(agentContext);
        var request = CreateFunctionRequest(agentContext, beforeContext, nameof(CodingToolHarness.ReadFile), new Dictionary<string, object?>
        {
            ["path"] = path,
            ["offset"] = offset,
            ["limit"] = limit
        });

        var functionContext = new FunctionExecutionContext(beforeContext, request);
        var result = await toolharness.ReadFile(path, functionContext, offset, limit);

        var afterContext = agentContext.AsAfterFunction(
            function: null,
            callId: beforeContext.FunctionCallId,
            result: result,
            exception: null,
            runConfig: beforeContext.RunConfig,
            toolharnessName: "CodingToolHarness",
            resultMetadata: request.ResultMetadata);

        await new EnvironmentContextMiddleware(FixedConfig.Of(new EnvironmentContextConfig())).AfterFunctionAsync(afterContext, CancellationToken.None);
        return ResultToString(afterContext.Result);
    }

    private static async Task<string> WriteFileTextAsync(
        AgentContext agentContext,
        CodingToolHarness toolharness,
        string path,
        string content)
        => ResultToString((await WriteFileWithContextAsync(agentContext, toolharness, path, content)).Result);

    private static async Task<(object? Result, ToolResultMetadata Metadata)> WriteFileWithContextAsync(
        AgentContext agentContext,
        CodingToolHarness toolharness,
        string path,
        string content)
    {
        var beforeContext = CreateBeforeFunctionContext(agentContext);
        var request = CreateFunctionRequest(agentContext, beforeContext, nameof(CodingToolHarness.WriteFile), new Dictionary<string, object?>
        {
            ["path"] = path,
            ["content"] = content
        });

        var functionContext = new FunctionExecutionContext(beforeContext, request);
        var result = await toolharness.WriteFile(path, content, functionContext);

        var afterContext = agentContext.AsAfterFunction(
            function: null,
            callId: beforeContext.FunctionCallId,
            result: result,
            exception: null,
            runConfig: beforeContext.RunConfig,
            toolharnessName: "CodingToolHarness",
            resultMetadata: request.ResultMetadata);

        await new EnvironmentContextMiddleware(FixedConfig.Of(new EnvironmentContextConfig())).AfterFunctionAsync(afterContext, CancellationToken.None);
        return (afterContext.Result, request.ResultMetadata);
    }

    private static FunctionRequest CreateFunctionRequest(
        AgentContext agentContext,
        BeforeFunctionContext beforeContext,
        string name,
        IReadOnlyDictionary<string, object?> arguments)
        => new()
        {
            Function = AIFunctionFactory.Create(
                (object? _, CancellationToken _) => Task.FromResult<object?>(null),
                new AIFunctionFactoryOptions
                {
                    Name = name,
                    Description = $"Test {name} function"
                }),
            CallId = beforeContext.FunctionCallId,
            Arguments = arguments,
            State = agentContext.State,
            RunConfig = beforeContext.RunConfig,
            EventCoordinator = agentContext.EventCoordinator
        };

    private static string ResultToString(object? result)
        => result switch
        {
            string text => text,
            _ => result?.ToString() ?? string.Empty
        };

    private static ReadFileState? GetReadFileState(AgentContext agentContext)
        => CreateBeforeFunctionContext(agentContext).GetMiddlewareState<ReadFileState>();

    private static AgentContext CreateAgentContext(
        IEventCoordinator? eventCoordinator = null,
        RuntimeWorkspaceBinding? workspace = null)
    {
        var state = AgentLoopState.InitialSafe(
            [],
            "test-run",
            "test-conversation",
            "test-agent");

        var context = new AgentContext(
            "test-agent",
            "test-conversation",
            state,
            eventCoordinator ?? new EventCoordinator(),
            new Session("test-session"),
            new Thread("test-session", "test-agent"),
            CancellationToken.None,
            config: new AgentConfig(),
            runtimeOptions: new AgentRuntimeOptions
            {
                EventComposition = CodingEventTestCodec.Composition
            });
        context.RuntimeCapabilities.Set(
            TestRuntimeWorkspace.FromRunConfig(
                CreateWorkspaceRunConfig(workspace)));
        return context;
    }

    private static BeforeFunctionContext CreateBeforeFunctionContext(AgentContext? agentContext = null)
    {
        agentContext ??= CreateAgentContext();
        RuntimeWorkspaceBinding workspace =
            agentContext.RuntimeCapabilities.GetRequired<RuntimeWorkspaceBinding>();
        return agentContext.AsBeforeFunction(
            function: null,
            callId: "call-1",
            arguments: new Dictionary<string, object?>(),
            runConfig: TestRuntimeWorkspace.RunConfig(workspace),
            toolharnessName: "CodingToolHarness");
    }

    private static AgentRunConfig CreateWorkspaceRunConfig(RuntimeWorkspaceBinding? workspace = null)
    {
        return TestRuntimeWorkspace.RunConfig(
            workspace ?? TestRuntimeWorkspace.Create(
                Directory.GetCurrentDirectory(),
                rootId: "default"));
    }

    private static string FullPath(string relativePath)
        => Path.GetFullPath(relativePath, Directory.GetCurrentDirectory());
}
