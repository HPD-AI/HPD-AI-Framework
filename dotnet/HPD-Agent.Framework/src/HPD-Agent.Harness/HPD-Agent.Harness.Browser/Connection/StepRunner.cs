using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>The names a step's parameters take their values from.</summary>
internal sealed class StepValues : Dictionary<string, object?>
{
    public StepValues() : base(StringComparer.Ordinal) { }
    public StepValues(IReadOnlyDictionary<string, object?> from) : base(from, StringComparer.Ordinal) { }

    /// <summary>The answer to the last command that was sent.</summary>
    public JsonElement Last { get; set; }
}

/// <summary>What the vocabulary's steps leave to whoever runs them.</summary>
internal interface IStepHost
{
    BrowserProtocol Protocol { get; }

    bool Holds(StepCondition condition, StepValues values);

    /// <summary>The values that each round adds.</summary>
    IEnumerable<StepValues> Rounds(StepRepeat repeat, StepValues values);

    /// <summary>Sends a command, and keeps its answer as <see cref="StepValues.Last"/>.</summary>
    Task SendAsync(SendStep step, ReadOnlyMemory<byte> parameters, StepValues values, CancellationToken cancellationToken);

    Task RunAsync(PageFunction function, StepValues values, CancellationToken cancellationToken);
    Task RunAsync(HarnessWork work, StepValues values, CancellationToken cancellationToken);
    Task RunAsync(BrowserAction action, StepValues values, CancellationToken cancellationToken);
}

/// <summary>Runs the steps of the vocabulary in order, the same way for every action and both protocols.</summary>
internal static class StepRunner
{
    public static async Task RunAsync(IStepHost host, Step[] steps, StepValues values, CancellationToken cancellationToken)
    {
        for (var i = 0; i < steps.Length; i++)
        {
            if (steps[i].Repeat is not { } repeat)
            {
                await OneAsync(host, steps[i], values, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // Neighbours with the same word go round together: down, up, down, up.
            var end = i + 1;
            while (end < steps.Length && steps[end].Repeat == repeat) end++;
            foreach (var round in host.Rounds(repeat, values))
            {
                var each = new StepValues(values);
                foreach (var (name, value) in round) each[name] = value;
                for (var j = i; j < end; j++) await OneAsync(host, steps[j], each, cancellationToken).ConfigureAwait(false);
                values.Last = each.Last;
            }

            i = end - 1;
        }
    }

    private static Task OneAsync(IStepHost host, Step step, StepValues values, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (step.If is { } condition && !host.Holds(condition, values)) return Task.CompletedTask;
        return step switch
        {
            SendStep send => host.SendAsync(send, StepTemplate.Fill(send.Params, values), values, cancellationToken),
            PageStep page => host.RunAsync(page.Function, values, cancellationToken),
            HarnessStep work => host.RunAsync(work.Work, values, cancellationToken),
            ActionStep action => host.RunAsync(action.Action, values, cancellationToken),
            _ => throw new InvalidOperationException($"There is no way to run a {step.GetType().Name}."),
        };
    }
}
