namespace HPD.Agent;

/// <summary>Family of capability events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("capability")]
public abstract record AgentCapabilityEvent : AgentEvent
{
    /// <summary>Initializes a member with the current time.</summary>
    protected AgentCapabilityEvent()
    {
    }

    /// <summary>Initializes a member with the supplied creation time.</summary>
    protected AgentCapabilityEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }
}

/// <summary>Family of client tool events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("client-tool")]
public abstract record AgentClientToolEvent : AgentEvent;

/// <summary>Family of content events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("content")]
public abstract record AgentContentEvent : AgentEvent
{
    /// <summary>Initializes a member with the current time.</summary>
    protected AgentContentEvent()
    {
    }

    /// <summary>Initializes a member with the supplied creation time.</summary>
    protected AgentContentEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }
}

/// <summary>Family of diagnostic events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("diagnostic")]
public abstract record AgentDiagnosticEvent : AgentEvent
{
    /// <summary>Initializes a member with the current time.</summary>
    protected AgentDiagnosticEvent()
    {
    }

    /// <summary>Initializes a member with the supplied creation time.</summary>
    protected AgentDiagnosticEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }
}

/// <summary>Family of events about the runtime's environment. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("environment")]
public abstract record AgentEnvironmentEvent : AgentEvent;

/// <summary>Family of goal events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("goal")]
public abstract record AgentGoalEvent : AgentEvent;

/// <summary>Family of notification events (queued, delivered, suppressed). Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("notification")]
public abstract record AgentNotificationEvent : AgentEvent;

/// <summary>Family of operation events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("operation")]
public abstract record AgentOperationEvent : AgentEvent;

/// <summary>Family of permission events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("permission")]
public abstract record AgentPermissionEvent : AgentEvent;

/// <summary>Family of provider events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("provider")]
public abstract record AgentProviderEvent : AgentEvent;

/// <summary>Family of question events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("question")]
public abstract record AgentQuestionEvent : AgentEvent;

/// <summary>Family of reasoning events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("reasoning")]
public abstract record AgentReasoningEvent : AgentEvent;

/// <summary>Family of resilience events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("resilience")]
public abstract record AgentResilienceEvent : AgentEvent
{
    /// <summary>Initializes a member with the current time.</summary>
    protected AgentResilienceEvent()
    {
    }

    /// <summary>Initializes a member with the supplied creation time.</summary>
    protected AgentResilienceEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }
}

/// <summary>Family of skill events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("skill")]
public abstract record AgentSkillEvent : AgentEvent;

/// <summary>Family of structured output events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("structured-output")]
public abstract record AgentStructuredOutputEvent : AgentEvent;

/// <summary>Family of subagent events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("subagent")]
public abstract record AgentSubAgentEvent : AgentEvent
{
    /// <summary>Initializes a member with the current time.</summary>
    protected AgentSubAgentEvent()
    {
    }

    /// <summary>Initializes a member with the supplied creation time.</summary>
    protected AgentSubAgentEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }
}

/// <summary>Family of text events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("text")]
public abstract record AgentTextEvent : AgentEvent;

/// <summary>Family of thread events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("thread")]
public abstract record AgentThreadEvent : AgentEvent;

/// <summary>Family of tool events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("tool")]
public abstract record AgentToolEvent : AgentEvent
{
    /// <summary>Initializes a member with the current time.</summary>
    protected AgentToolEvent()
    {
    }

    /// <summary>Initializes a member with the supplied creation time.</summary>
    protected AgentToolEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }
}

/// <summary>Family of transcript events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("transcript")]
public abstract record AgentTranscriptEvent : AgentEvent;

/// <summary>Family of turn events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("turn")]
public abstract record AgentTurnEvent : AgentEvent
{
    /// <summary>Initializes a member with the current time.</summary>
    protected AgentTurnEvent()
    {
    }

    /// <summary>Initializes a member with the supplied creation time.</summary>
    protected AgentTurnEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }
}
