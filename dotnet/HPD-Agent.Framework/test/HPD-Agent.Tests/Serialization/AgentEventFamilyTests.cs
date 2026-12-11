using FluentAssertions;
using HPD.Agent.Serialization;
using HPD.Events.Core;
using Xunit;

namespace HPD.Agent.Tests.Serialization;

public sealed class AgentEventFamilyTests
{
    private static readonly HashSet<Type> Standalone =
    [
        typeof(InterruptionHandledEvent),
        typeof(PlanUpdatedEvent),
        typeof(PIIDetectedEvent),
        typeof(AssistantAudioDeltaEvent),
        typeof(HPD.Agent.RuntimeAgentLiveEvent),
        typeof(HPD.Agent.RuntimeAgentDurableEvent)
    ];

    [Fact]
    public void EveryCoreEvent_HasOneFamilyOrIsListedAsStandalone()
    {
        var unclassified = CoreAgentEventModule.Fragment.Events
            .Select(descriptor => descriptor.EventType)
            .Where(type => !Standalone.Contains(type))
            .Where(type => type.BaseType is not { IsAbstract: true } family ||
                family == typeof(AgentEvent) ||
                family.BaseType != typeof(AgentEvent))
            .Select(type => type.Name);

        unclassified.Should().BeEmpty();
    }

    [Fact]
    public void Catalog_NamesTheFamilyOfEveryMember()
    {
        var catalog = CoreAgentEventComposition.Instance.Catalog.Events
            .ToDictionary(entry => entry.Discriminator, entry => entry.FamilyId);

        catalog[EventTypes.Content.TEXT_DELTA].Should().Be("text");
        catalog["TOOL_CALL_RESULT"].Should().Be("tool");
        catalog["SUBAGENT_INVOCATION_STARTED"].Should().Be("subagent");
        catalog["PLAN_UPDATED"].Should().BeNull();
        CoreAgentEventModule.Fragment.Events
            .Where(descriptor => !Standalone.Contains(descriptor.EventType) && descriptor.FamilyId is null)
            .Should().BeEmpty();
    }

    [Fact]
    public void QuestionConstants_AreTheQuestionEventsWireNames()
    {
        var discriminators = CoreAgentEventModule.Fragment.Events
            .ToDictionary(descriptor => descriptor.EventType, descriptor => descriptor.Discriminator);

        discriminators[typeof(UserQuestionRequestEvent)].Should().Be(EventTypes.Question.USER_QUESTION_REQUEST);
        discriminators[typeof(ParentQuestionRequestEvent)].Should().Be(EventTypes.Question.PARENT_QUESTION_REQUEST);
        discriminators[typeof(QuestionResponseEvent)].Should().Be(EventTypes.Question.QUESTION_RESPONSE);
    }

    [Fact]
    public async Task FamilySubscription_ReceivesItsMembersOnly()
    {
        var coordinator = new EventCoordinator();
        var family = new List<AgentEvent>();
        var all = new TaskCompletionSource();
        var count = 0;
        using var tools = coordinator.Subscribe<AgentTextEvent>(evt => { family.Add(evt); return ValueTask.CompletedTask; });
        using var everything = coordinator.Subscribe<AgentEvent>(_ =>
        {
            if (++count == 3) all.TrySetResult();
            return ValueTask.CompletedTask;
        });

        await coordinator.EmitAsync(new TextDeltaEvent("a", "m"));
        await coordinator.EmitAsync(new ReasoningDeltaEvent("b", "m"));
        await coordinator.EmitAsync(new TextMessageEndEvent("m"));
        await all.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        family.Select(evt => evt.GetType()).Should().Equal(typeof(TextDeltaEvent), typeof(TextMessageEndEvent));
    }
}
