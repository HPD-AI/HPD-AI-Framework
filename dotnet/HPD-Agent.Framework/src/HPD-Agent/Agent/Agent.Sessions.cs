using Microsoft.Extensions.AI;
using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using HPD.Agent.Providers;
using HPD.Agent.StructuredOutput;
using HPD.Events;
using HPD.Events.Struct;
using ClientToolOperationOutcomeEvent = HPD.Agent.ClientTools.ClientToolOperationOutcomeEvent;
using IClientToolOperationRegistry = HPD.Agent.ClientTools.IClientToolOperationRegistry;

namespace HPD.Agent;

// Fork: the agent whose definition supplies fork defaults forks the thread.
internal sealed partial class Agent
{
    /// <summary>Forks a thread from its latest message with this agent's fork defaults.</summary>
    internal async Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        ThreadForkOptions forkOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(forkOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceThreadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newThreadId);

        var sourceThread = await SessionStore.ProjectThreadAsync(
                sessionId,
                sourceThreadId,
                ThreadProjectionPurpose.ForkConstruction,
                cancellationToken)
            ?? throw new InvalidOperationException($"Thread '{sourceThreadId}' not found in session '{sessionId}'.");

        var latestMessageId = sourceThread.Messages.LastOrDefault()?.MessageId;
        if (string.IsNullOrWhiteSpace(latestMessageId))
        {
            throw new InvalidOperationException(
                $"Thread '{sourceThreadId}' in session '{sessionId}' has no messages to fork from.");
        }

        return await ForkThreadAsync(
            sessionId,
            sourceThreadId,
            newThreadId,
            latestMessageId,
            forkOptions,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Forks a thread at a specific message id with this agent's fork defaults. Forks and deletes in one session
    /// run one at a time.
    /// </summary>
    internal async Task<ThreadForkResult> ForkThreadAsync(
        string sessionId,
        string sourceThreadId,
        string newThreadId,
        string? fromMessageId,
        ThreadForkOptions forkOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(forkOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await SessionStoreQueryExtensions.WithSessionLockAsync(
            SessionStore,
            sessionId,
            () => ForkThreadCoreAsync(sessionId, sourceThreadId, newThreadId, fromMessageId, forkOptions, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }
}
