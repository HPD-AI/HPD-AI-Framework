// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Batch;

/// <summary>
/// What one run of a case happens in: a desktop, a repository checkout, a database. It is made fresh for every run of a
/// case (every repeat, and every retry), and cleaned up once the evaluators have read it.
/// See <see cref="RunEvalsOptions{TInput}.PrepareCase"/>.
/// </summary>
public sealed class EvalEnvironment : IAsyncDisposable
{
    /// <summary>The runtime of the agent that works in this environment. Null: the one the batch was started with.</summary>
    public HPD.Agent.AgentRuntime? Runtime { get; init; }

    /// <summary>Which of <see cref="Runtime"/>'s agents to run. Null: <see cref="RunEvalsOptions.AgentId"/>.</summary>
    public string? AgentId { get; init; }

    /// <summary>What to ask, when it depends on the environment (a path, an address). Null: the case's own input.</summary>
    public string? Input { get; init; }

    /// <summary>Evaluators that read this environment, run beside the batch's and the case's own.</summary>
    public IReadOnlyList<IEvaluator> Evaluators { get; init; } = [];

    /// <summary>Takes the environment down, the agent's runtime included when it was made for it. Runs once.</summary>
    public Func<ValueTask>? Cleanup { get; init; }

    private int _disposed;

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 && Cleanup is not null ? Cleanup() : ValueTask.CompletedTask;
}

/// <summary>
/// A case's environment could not be made ready. The agent never got to work, so it is an
/// <see cref="RunOutcome.InfrastructureError"/>, or a <see cref="RunOutcome.ConfigurationError"/> when its settings are wrong, and never
/// counted against the agent.
/// </summary>
public sealed class EvalEnvironmentException(string message, Exception? innerException = null) : Exception(message, innerException);
