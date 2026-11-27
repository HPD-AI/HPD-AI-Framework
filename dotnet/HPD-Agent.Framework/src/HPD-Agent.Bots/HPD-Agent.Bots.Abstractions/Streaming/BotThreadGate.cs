using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Bots.Streaming;

/// <summary>
/// Keeps one adapter stream per platform conversation thread at a time, so a burst of platform
/// messages for the same thread is not interleaved into one agent stream.
/// </summary>
public static class BotThreadGate
{
    private static readonly ConditionalWeakTable<HPDAgentHost, ConcurrentDictionary<string, byte>> Gates = new();

    /// <summary>Claims the thread; false when another adapter stream holds it.</summary>
    public static bool TryEnter(HPDAgentHost host, string sessionId, string threadId) =>
        Gates.GetValue(host, static _ => new(StringComparer.Ordinal)).TryAdd(Key(sessionId, threadId), 0);

    /// <summary>Releases a thread claimed with <see cref="TryEnter"/>.</summary>
    public static void Exit(HPDAgentHost host, string sessionId, string threadId)
    {
        if (Gates.TryGetValue(host, out var gate))
            gate.TryRemove(Key(sessionId, threadId), out _);
    }

    private static string Key(string sessionId, string threadId) => $"{sessionId}\u001f{threadId}";
}
