using System.Runtime.CompilerServices;
using FluentAssertions;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Shared;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>A model opens the coding harness once, and then sees its tools. Some call the harness again, or give it what belongs to a tool.</summary>
public sealed class ToolGroupTests : IDisposable
{
    private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("hpd-group-");

    public void Dispose() => _project.Delete(recursive: true);

    [Fact]
    public async Task ACallOfTheHarnessItself_IsAnsweredWithTheToolsToCall()
    {
        var model = new Model();
        await using (var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions(AuthorizationMode.Bypass)
            .WithEnvironment(new LocalEnvironment(_project.FullName) { AllowEscape = true })
            .AddAgent("coder", new AgentConfig { Name = "coder", MaxAgenticIterations = 10 }
                .WithToolHarness<CodingToolHarness>()
                .WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test"))
            .BuildAsync())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        }

        model.Answers.Should().HaveCount(2);
        model.Answers.Should().AllSatisfy(static answer => answer.Should()
            .Contain($"'{nameof(CodingToolHarness)}' is a group of tools")
            .And.Contain("Call the tool you want by its own name")
            .And.Contain("ReadFile"));
    }

    private sealed class Model : IChatClient
    {
        private int _calls;

        /// <summary>What it is shown of its calls at the end. The one that opened the harness is not among them.</summary>
        internal IReadOnlyList<string> Answers { get; private set; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Answers = messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Select(static answer => answer.Result?.ToString() ?? "").ToArray();
            if (_calls == 3)
            {
                yield return new() { Contents = [new TextContent("done")], FinishReason = ChatFinishReason.Stop };
                yield break;
            }

            var arguments = _calls == 2 ? new Dictionary<string, object?> { ["function"] = "ReadFile", ["path"] = "main.ts" } : [];
            yield return new()
            {
                Contents = [new FunctionCallContent($"call-{_calls++}", nameof(CodingToolHarness), arguments)],
                FinishReason = ChatFinishReason.ToolCalls
            };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
