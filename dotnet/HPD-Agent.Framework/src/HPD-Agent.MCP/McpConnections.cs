using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace HPD.Agent.MCP;

/// <summary>A connection to one server.</summary>
/// <param name="Client">The client.</param>
/// <param name="Server">The local server's program; null for a remote one.</param>
/// <param name="Home">Whether it is where the agent's definition puts it, and so the one whose tools were listed.</param>
internal sealed record McpConnection(McpClient Client, IAgentCompanion? Server, bool Home);

/// <summary>
/// The connections of one revision. A remote server has one. A local one runs where the agent's run works, so it has one for each place, and for
/// each access to its folders and the internet; it runs on the application's machine only where the application said so, or without environments.
/// </summary>
internal sealed class McpConnections(
    ILogger logger, McpOptions options, AgentCompanions? home, Func<McpServerConfig, IAgentCompanion?, CancellationToken, Task<McpClient>> connect) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<(string Server, AgentCompanions? Place), Slot> _slots = new();
    private int _disposed;

    /// <summary>Called with a server's name when its connection at home was replaced, so that what listened at the old one starts again.</summary>
    internal Action<string>? HomeReplaced { get; set; }

    /// <summary>The open connections at home, by the server's name.</summary>
    internal IReadOnlyList<KeyValuePair<string, McpClient>> Home => _slots
        .Where(static slot => slot.Value.Connection is { Home: true })
        .Select(static slot => KeyValuePair.Create(slot.Key.Server, slot.Value.Connection!.Client))
        .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
        .ToArray();

    /// <summary>The connection for loading the server's tools.</summary>
    internal Task<McpConnection> AtHomeAsync(McpServerConfig config, CancellationToken cancellationToken) =>
        ConnectAsync(config, PlaceOf(config, home), cancellationToken);

    /// <summary>Uses the server where a run works.</summary>
    /// <param name="context">The call; null for one that belongs to no run, which is made where the agent's definition says.</param>
    internal async Task<T> UseAsync<T>(
        McpServerConfig config, FunctionExecutionContext? context, Func<McpConnection, Task<T>> work, CancellationToken cancellationToken)
    {
        var place = PlaceOf(config, context is null ? home
            : context.RuntimeCapabilities.TryGet<AgentCompanions>(out var companions) ? companions
            : home is { OnHost: true } ? home : null);
        using var use = place?.Use($"MCP server '{config.Name}'");
        var connection = await ConnectAsync(config, place, cancellationToken).ConfigureAwait(false);
        try { return await work(connection).ConfigureAwait(false); }
        catch (Exception error) when (connection.Server is { } server && error is not OperationCanceledException)
        {
            if (await server.FindEndAsync(CancellationToken.None).ConfigureAwait(false) is { } reason)
                throw new InvalidOperationException($"MCP server '{config.Name}' ended during the call. {Sentence(reason)} The next call starts it again.", error);
            throw;
        }
    }

    /// <summary>Where the server runs; null for a remote one, and for the application's machine.</summary>
    private AgentCompanions? PlaceOf(McpServerConfig config, AgentCompanions? companions)
    {
        if (!config.IsStdio || options.IsAllowedOnHost(config.Name))
            return null;
        if (companions is null)
            throw new InvalidOperationException(
                $"MCP server '{config.Name}' is a local program, and it is not known where the agent works. {HowToAllow(config)}");
        return companions.OnHost ? null : companions;
    }

    private static string Sentence(string reason) => $"{reason.TrimEnd('.', '\n', ' ')}.";

    private static string HowToAllow(McpServerConfig config) =>
        $"To run it on the application's machine, outside of every sandbox, allow it in code: WithMcpOptions(o => o.AllowOnHost(\"{config.Name}\")).";

    private async Task<McpConnection> ConnectAsync(McpServerConfig config, AgentCompanions? place, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var slot = await EnterAsync((config.Name, place), cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var before = slot.Connection;
            if (before is not null)
            {
                if (before.Server is null || await before.Server.FindEndAsync(cancellationToken).ConfigureAwait(false) is not { } reason)
                    return before;
                logger.LogWarning("MCP server '{ServerName}' ended and is started again. {Reason}", config.Name, reason);
                slot.Connection = null;
                await CloseAsync(config.Name, before).ConfigureAwait(false);
            }

            await ForgetEndedAsync(slot).ConfigureAwait(false);
            IAgentCompanion? server = null;
            McpClient client;
            try
            {
                if (config.IsStdio)
                    server = await StartAsync(config, place, cancellationToken).ConfigureAwait(false);
                client = await connect(config, server, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                var reason = server is null || cancellationToken.IsCancellationRequested
                    ? null : await server.FindEndAsync(CancellationToken.None).ConfigureAwait(false);
                if (server is not null)
                    await server.DisposeAsync().ConfigureAwait(false);
                if (reason is not null)
                    throw new InvalidOperationException($"MCP server '{config.Name}' ended while it started. {Sentence(reason)}", error);
                throw;
            }

            slot.Connection = new McpConnection(client, server, Home: place is null || place.Equals(home));
            if (before is { Home: true })
                HomeReplaced?.Invoke(config.Name);
            return slot.Connection;
        }
        finally { slot.Gate.Release(); }
    }

    private async Task<Slot> EnterAsync((string Server, AgentCompanions? Place) key, CancellationToken cancellationToken)
    {
        while (true)
        {
            var slot = _slots.GetOrAdd(key, static _ => new Slot());
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!slot.Forgotten)
                return slot;
            slot.Gate.Release();
        }
    }

    /// <summary>Forgets the places that are gone, such as a deleted sandbox: nobody asks for them again.</summary>
    private async Task ForgetEndedAsync(Slot except)
    {
        foreach (var (key, slot) in _slots)
        {
            if (slot == except || slot.Connection is not { Home: false } || !await slot.Gate.WaitAsync(0).ConfigureAwait(false))
                continue;
            try
            {
                if (slot.Connection is not { Home: false, Server: { } server } connection ||
                    await server.FindEndAsync(CancellationToken.None).ConfigureAwait(false) is null)
                    continue;
                slot.Forgotten = true;
                slot.Connection = null;
                _slots.TryRemove(KeyValuePair.Create(key, slot));
                await CloseAsync(key.Server, connection).ConfigureAwait(false);
            }
            finally { slot.Gate.Release(); }
        }
    }

    private static async Task<IAgentCompanion> StartAsync(McpServerConfig config, AgentCompanions? place, CancellationToken cancellationToken)
    {
        var request = new AgentCompanionRequest
        {
            Name = config.Name,
            Command = [config.Command!, .. config.Arguments],
            Environment = (config.Environment ?? []).Where(static pair => pair.Value is not null)
                .ToDictionary(static pair => pair.Key, static pair => pair.Value!, StringComparer.Ordinal),
            WorkingDirectory = string.IsNullOrWhiteSpace(config.WorkingDirectory) ? null : config.WorkingDirectory,
        };
        if (place is null)
            return McpHostServer.Start(request);
        try { return await place.StartAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (AgentEnvironmentException error)
        {
            throw new AgentEnvironmentException(error.Code,
                $"MCP server '{config.Name}' cannot run where its agent works, in {place.Place}. {error.Message} {HowToAllow(config)}", error);
        }
    }

    private async Task CloseAsync(string name, McpConnection connection)
    {
        try
        {
            await connection.Client.DisposeAsync().ConfigureAwait(false);
            // The session has ended it already, unless that failed.
            if (connection.Server is { } server)
                await server.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { logger.LogError(error, "MCP server '{ServerName}' did not close cleanly: {Error}", name, error.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await Task.WhenAll(_slots.Select(async entry =>
        {
            await entry.Value.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (entry.Value.Connection is { } connection)
                    await CloseAsync(entry.Key.Server, connection).ConfigureAwait(false);
                entry.Value.Connection = null;
            }
            finally { entry.Value.Gate.Release(); }
        })).ConfigureAwait(false);
    }

    private sealed class Slot
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal volatile McpConnection? Connection;
        internal bool Forgotten;
    }
}
