using FluentAssertions;
using HPD.Agent.ClientTools;
using HPD.Agent.Middleware;
using HPD.Events;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

public class AgentInputDispatchTests
{
    [Fact]
    public void BuiltInRegistrations_DeclareRequiredRoutingClass()
    {
        AgentInputRegistry.CreateBuiltIn().Get(typeof(UserMessagesInputEvent)).RoutingClass
            .Should().Be(AgentInputRoutingClass.Work);
        AgentInputRegistry.CreateBuiltIn().Get(typeof(CompactThreadInputEvent)).RoutingClass
            .Should().Be(AgentInputRoutingClass.Work);
        AgentInputRegistry.CreateBuiltIn().Get(typeof(AudioSessionInputEvent)).RoutingClass
            .Should().Be(AgentInputRoutingClass.SessionControl);
        AgentInputRegistry.CreateBuiltIn().Get(typeof(ClientToolOperationOutcomeEvent)).RoutingClass
            .Should().Be(AgentInputRoutingClass.ActiveControl);
    }

    [Fact]
    public async Task AudioSessionInput_RejectsWhenCapabilityIsNotInstalled()
    {
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([]), AgentInputRegistry.CreateBuiltIn());
        var input = new AudioSessionInputEvent { Command = new AudioSessionCommand.Start() };

        var result = await dispatcher.DispatchAsync(input,
            AgentInputRegistry.CreateBuiltIn().Get(input.GetType()), CreateContext(), CancellationToken.None);

        result.Should().BeEquivalentTo(new AgentInputResult.AudioSession(
            new AudioSessionInputResult.Rejected(AudioSessionInputDisposition.CapabilityNotInstalled,
                "audio-capability-not-installed")));
    }

    [Fact]
    public async Task AudioSessionInput_DelegatesToInstalledCapability()
    {
        var capabilities = new RuntimeCapabilityRegistry();
        var runtime = new RecordingAudioSessionRuntime();
        capabilities.Set<IAudioSessionInputRuntime>(runtime);
        var context = CreateContext(runtimeCapabilities: capabilities);
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([]), AgentInputRegistry.CreateBuiltIn());
        var input = new AudioSessionInputEvent { Command = new AudioSessionCommand.Start() };

        var result = await dispatcher.DispatchAsync(input,
            AgentInputRegistry.CreateBuiltIn().Get(input.GetType()), context, CancellationToken.None);

        runtime.Seen.Should().BeSameAs(input);
        result.Should().BeEquivalentTo(new AgentInputResult.AudioSession(
            new AudioSessionInputResult.Started("audio-1", 1)));
    }

    [Fact]
    public async Task HandlerAdapter_CanDispatchMatchingInput()
    {
        var handler = new RecordingInputHandler();
        var adapter = new AgentInputHandlerAdapter<TestInputEvent>(handler);
        var input = new TestInputEvent("hello");

        await adapter.HandleAsync(input, CreateContext(), CancellationToken.None);

        handler.Seen.Should().Equal("hello");
    }

    [Fact]
    public async Task HandlerAdapter_RejectsMismatchedInput()
    {
        var adapter = new AgentInputHandlerAdapter<TestInputEvent>(new RecordingInputHandler());

        var act = () => adapter.HandleAsync(new UnknownInputEvent(), CreateContext(), CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*TestInputEvent*UnknownInputEvent*");
    }

    [Fact]
    public async Task DispatchAsync_BeforeInput_CanReplaceInput()
    {
        var middleware = new ReplacingInputMiddleware(
            new UserMessagesInputEvent { Messages = [new ChatMessage(ChatRole.User, "replacement")] });
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([middleware]), AgentInputRegistry.CreateBuiltIn());
        var seen = new List<string>();
        var context = CreateContext(runMessages: input =>
        {
            seen.Add(input.Messages.Single().Text!);
            return Task.FromResult(AgentTurnResult.Empty);
        });

        await dispatcher.DispatchAsync(
            new UserMessagesInputEvent { Messages = [new ChatMessage(ChatRole.User, "original")] },
            AgentInputRegistry.CreateBuiltIn().Get(typeof(UserMessagesInputEvent)),
            context,
            CancellationToken.None);

        seen.Should().Equal("replacement");
        middleware.BeforeSeen.Should().Equal("original");
        middleware.AfterSeen.Should().Equal("replacement");
    }

    [Fact]
    public async Task DispatchAsync_BeforeInput_CanCancelInput()
    {
        var middleware = new CancellingInputMiddleware();
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([middleware]), AgentInputRegistry.CreateBuiltIn());
        var runMessagesCalled = false;
        var context = CreateContext(runMessages: _ =>
        {
            runMessagesCalled = true;
            return Task.FromResult(AgentTurnResult.Empty);
        });

        await dispatcher.DispatchAsync(
            new UserMessagesInputEvent { Messages = [new ChatMessage(ChatRole.User, "skip")] },
            AgentInputRegistry.CreateBuiltIn().Get(typeof(UserMessagesInputEvent)),
            context,
            CancellationToken.None);

        runMessagesCalled.Should().BeFalse();
        middleware.AfterCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task DispatchAsync_BeforeInput_CannotChangeRoutingClass()
    {
        var middleware = new ReplacingInputMiddleware(
            new ClientToolOperationOutcomeEvent
            {
                ClientOperationId = "operation",
                State = ClientToolOperationOutcomeState.Completed,
                ThreadExecutionId = "execution"
            });
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([middleware]), AgentInputRegistry.CreateBuiltIn());
        var input = new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "queued")]
        };

        var act = () => dispatcher.DispatchAsync(
            input,
            AgentInputRegistry.CreateBuiltIn().Get(input.GetType()),
            CreateContext(),
            CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Work*ActiveControl*");
    }

    [Fact]
    public async Task DispatchAsync_AfterInput_ObservesHandlerFailure()
    {
        var middleware = new RecordingAfterInputMiddleware();
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([middleware]), AgentInputRegistry.CreateBuiltIn());
        var input = new UserMessagesInputEvent { Messages = [new ChatMessage(ChatRole.User, "fail")] };
        var context = CreateContext(runMessages: _ =>
            throw new InvalidOperationException("handler-failure"));

        var act = () => dispatcher.DispatchAsync(
            input,
            AgentInputRegistry.CreateBuiltIn().Get(input.GetType()),
            context,
            CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("handler-failure");
        middleware.Error.Should().BeOfType<InvalidOperationException>();
        middleware.AfterSeen.Should().BeSameAs(input);
    }

    [Fact]
    public async Task DispatchAsync_ClientToolOutcomeForAnEndedOperation_ReportsNoActiveExecution()
    {
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([]), AgentInputRegistry.CreateBuiltIn());
        var input = new ClientToolOperationOutcomeEvent
        {
            ClientOperationId = "ended-operation",
            State = ClientToolOperationOutcomeState.Completed
        };

        var result = await dispatcher.DispatchAsync(
            input,
            AgentInputRegistry.CreateBuiltIn().Get(input.GetType()),
            CreateContext(),
            CancellationToken.None);

        result.Should().BeOfType<AgentInputResult.Control>()
            .Which.Disposition.Should().Be(AgentInputDisposition.NoActiveExecution);
    }

    [Fact]
    public void Registration_UnknownInput_ThrowsBeforeDelivery()
    {
        var middleware = new RecordingAfterInputMiddleware();
        var dispatcher = new AgentInputDispatcher(new AgentMiddlewarePipeline([middleware]), AgentInputRegistry.CreateBuiltIn());
        var input = new UnknownInputEvent();

        var act = () => AgentInputRegistry.CreateBuiltIn().Get(input.GetType());

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*UnknownInputEvent*cannot be used as agent input*");
    }

    private static AgentInputHandlingContext CreateContext(
        Func<UserMessagesInputEvent, Task<AgentTurnResult>>? runMessages = null,
        IRuntimeCapabilityRegistry? runtimeCapabilities = null)
        => new()
        {
            AgentId = "InputDispatchAgent",
            AgentName = "InputDispatchAgent",
            Config = new AgentConfig { Name = "InputDispatchAgent" },
            RuntimeOptions = new AgentRuntimeOptions(),
            EventCoordinator = new EventCoordinator(),
            RuntimeCapabilities = runtimeCapabilities ?? new RuntimeCapabilityRegistry(),
            RunMessagesAsync = (_, input, _, _, _) => runMessages?.Invoke(input)
                ?? Task.FromResult(AgentTurnResult.Empty),
            TryResolveClientToolOperation = _ => false
        };

    private sealed record TestInputEvent(string Value) : AgentInputEvent;

    private sealed record UnknownInputEvent : AgentInputEvent;

    private sealed class RecordingInputHandler : IBuiltInInputHandler<TestInputEvent>
    {
        public List<string> Seen { get; } = [];

        public ValueTask<AgentInputResult> HandleAsync(
            TestInputEvent input,
            AgentInputHandlingContext context,
            CancellationToken cancellationToken)
        {
            Seen.Add(input.Value);
            return ValueTask.FromResult<AgentInputResult>(
                new AgentInputResult.Completed(AgentTurnResult.Empty, input.ThreadExecutionId));
        }
    }

    private sealed class RecordingAudioSessionRuntime : IAudioSessionInputRuntime
    {
        public AudioSessionInputEvent? Seen { get; private set; }

        public ValueTask<AudioSessionInputResult> ExecuteAsync(AudioSessionInputEvent input,
            AgentClientSet? clientSet, CancellationToken cancellationToken)
        {
            Seen = input;
            return ValueTask.FromResult<AudioSessionInputResult>(new AudioSessionInputResult.Started("audio-1", 1));
        }

        public ValueTask<AudioSemanticAdmissionResult> AcceptSemanticAsync(string audioSessionId,
            string candidateId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<AudioSemanticAdmissionResult> AcknowledgeSemanticAsync(string audioSessionId,
            string candidateId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<AudioSemanticAdmissionResult> WithdrawSemanticAsync(string audioSessionId,
            string candidateId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ReplacingInputMiddleware : IAgentMiddleware
    {
        private readonly AgentInputEvent _replacement;

        public ReplacingInputMiddleware(AgentInputEvent replacement)
        {
            _replacement = replacement;
        }

        public List<string> BeforeSeen { get; } = [];
        public List<string> AfterSeen { get; } = [];

        public Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
        {
            if (context.Input is UserMessagesInputEvent input)
                BeforeSeen.Add(input.Messages.Single().Text!);

            context.ReplaceInput(_replacement);
            return Task.CompletedTask;
        }

        public Task AfterInputAsync(AfterInputContext context, CancellationToken cancellationToken)
        {
            if (context.Input is UserMessagesInputEvent input)
                AfterSeen.Add(input.Messages.Single().Text!);

            return Task.CompletedTask;
        }
    }

    private sealed class CancellingInputMiddleware : IAgentMiddleware
    {
        public bool AfterCancelled { get; private set; }

        public Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
        {
            context.CancelInput("test cancel");
            return Task.CompletedTask;
        }

        public Task AfterInputAsync(AfterInputContext context, CancellationToken cancellationToken)
        {
            AfterCancelled = context.Cancelled;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAfterInputMiddleware : IAgentMiddleware
    {
        public AgentInputEvent? AfterSeen { get; private set; }
        public Exception? Error { get; private set; }

        public Task AfterInputAsync(AfterInputContext context, CancellationToken cancellationToken)
        {
            AfterSeen = context.Input;
            Error = context.Error;
            return Task.CompletedTask;
        }
    }
}
