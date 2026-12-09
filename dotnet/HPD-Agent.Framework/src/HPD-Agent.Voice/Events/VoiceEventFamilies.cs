namespace HPD.Agent.Voice;

/// <summary>
/// Family of call events: a call's start and end on the conversation thread, and the caller's speech activity.
/// Subscribe to it to receive every member.
/// </summary>
[HPD.Agent.Serialization.EventFamily("call")]
public abstract record AgentCallEvent : AgentEvent;

/// <summary>
/// Family of speech output events: the agent's text spoken on a call or read aloud, from synthesis to playback.
/// Subscribe to it to receive every member.
/// </summary>
[HPD.Agent.Serialization.EventFamily("speech-output")]
public abstract record AgentSpeechOutputEvent : AgentEvent;
