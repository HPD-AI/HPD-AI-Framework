using HPD.Agent.TUI.Threads;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// Keeps the coding harness's language servers: each status snapshot replaces the whole list. Only snapshots that
/// arrive live are applied, since a snapshot read from history is not proof its server still runs.
/// </summary>
public sealed class CodingLanguageServers : ThreadEventExtension<CodingLanguageServersState>
{
    /// <summary>The extension's key.</summary>
    public const string ExtensionKey = "hpd.coding.language-servers";

    /// <summary>Creates the extension.</summary>
    public CodingLanguageServers() : base(ExtensionKey, CodingLanguageServersState.Empty)
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event) => @event is LanguageServerStatusSnapshotEvent;

    /// <inheritdoc />
    public override CodingLanguageServersState Reduce(CodingLanguageServersState state, AgentEvent @event, ThreadEventContext context)
        => context.Phase == ThreadEventPhase.Live && @event is LanguageServerStatusSnapshotEvent snapshot
            ? new CodingLanguageServersState(snapshot.Servers
                .OrderBy(static server => server.ServerId, StringComparer.Ordinal)
                .ThenBy(static server => server.Root, StringComparer.Ordinal)
                .ToArray())
            : state;
}

/// <summary>The language servers last reported, ordered by id and root.</summary>
/// <param name="Servers">The servers.</param>
public sealed record CodingLanguageServersState(IReadOnlyList<LanguageServerStatusSnapshot> Servers)
{
    /// <summary>No servers.</summary>
    public static CodingLanguageServersState Empty { get; } = new([]);
}
