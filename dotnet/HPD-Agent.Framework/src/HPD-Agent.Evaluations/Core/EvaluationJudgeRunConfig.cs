// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

namespace HPD.Agent.Evaluations;

using HPD.Agent.Providers;

/// <summary>
/// Configuration for the Chat-family role used as an evaluation judge.
/// </summary>
public sealed class EvaluationJudgeRunConfig
{
    /// <summary>Gets the family inheritance behavior for the judge role.</summary>
    public ClientFamilyInheritanceMode Inheritance { get; init; } =
        ClientFamilyInheritanceMode.InheritResolved;

    /// <summary>Gets the optional judge-specific Chat configuration.</summary>
    public ChatClientSettings? Chat { get; init; }

    /// <summary>
    /// Gets the maximum duration of one judge call. In live evaluation it is also that of the whole evaluator, however often it calls.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets how often a judge call is tried again when the provider is overloaded or cannot be reached. Null: twice.</summary>
    public ModelRetryConfig? Retry { get; init; }

    internal EvaluationJudgeRunConfig Snapshot() => new()
    {
        Inheritance = Inheritance,
        Chat = Chat is null ? null : (ChatClientSettings)ProviderClientConfigSnapshot.Clone(Chat),
        Timeout = Timeout,
        Retry = Retry is null ? null : new ModelRetryConfig
        {
            MaxRetries = Retry.MaxRetries,
            RetryDelay = Retry.RetryDelay,
            MaxRetryDelay = Retry.MaxRetryDelay,
            BackoffMultiplier = Retry.BackoffMultiplier,
        }
    };
}
