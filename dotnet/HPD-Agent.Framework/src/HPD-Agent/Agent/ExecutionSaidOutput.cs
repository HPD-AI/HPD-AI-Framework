using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Text said inside one execution (<c>SayAsync</c> on a hook or function context), held until the execution commits
/// it: before the next model call, at the end of the turn, or when the input ends without a turn.
/// </summary>
internal sealed class ExecutionSaidOutput
{
    private readonly object _gate = new();
    private List<ChatMessage> _staged = [];
    private bool _closed;

    /// <summary>A said-output that takes nothing: the hook or input it belongs to has no execution to say into.</summary>
    internal static ExecutionSaidOutput CreateClosed()
    {
        var output = new ExecutionSaidOutput();
        output.Close();
        return output;
    }

    /// <summary>Adds <paramref name="text"/> as an assistant message to the execution's output.</summary>
    /// <exception cref="InvalidOperationException">The execution has ended, or there is none.</exception>
    internal void Stage(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var message = CreateMessage(text);
        lock (_gate)
        {
            if (_closed)
                throw new InvalidOperationException(
                    "There is no running execution to say this in. Use AgentRuntime.SayAsync to write to a thread.");
            _staged.Add(message);
        }
    }

    /// <summary>Takes the staged messages in the order they were said.</summary>
    internal IReadOnlyList<ChatMessage> Take()
    {
        lock (_gate)
        {
            if (_staged.Count == 0)
                return [];
            var taken = _staged;
            _staged = [];
            return taken;
        }
    }

    /// <summary>Stops taking text; a later <see cref="Stage"/> throws.</summary>
    internal void Close()
    {
        lock (_gate)
            _closed = true;
    }

    /// <summary>The assistant message a said text becomes.</summary>
    internal static ChatMessage CreateMessage(string text) =>
        new ChatMessage(ChatRole.Assistant, text)
        {
            MessageId = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow
        }.WithPolicy(
            AgentMessageSource.AssistantOutput,
            AgentMessageVisibility.Transcript,
            AgentMessagePersistence.ThreadHistory);
}
