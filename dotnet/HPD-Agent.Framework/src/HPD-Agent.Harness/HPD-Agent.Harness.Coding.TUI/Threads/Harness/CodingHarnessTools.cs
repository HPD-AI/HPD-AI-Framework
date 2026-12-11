using HPD.Agent.TUI.Threads;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// Shows the calls that expand the coding tool harness (the CodingToolHarness tool, or a harness that inherits it) as
/// one <see cref="CodingHarnessToolsRow"/> per thread, however often the tools are expanded. Every such call is claimed,
/// so their default tool rows are not shown. Calls of the harness's own tools are not matched.
/// </summary>
public sealed class CodingHarnessTools : ThreadEventExtension<CodingHarnessToolsState>
{
    /// <summary>The extension's key.</summary>
    public const string ExtensionKey = "hpd.coding.harness";

    internal const string RowId = "harness";
    internal const string ActiveSummary = "Expanding coding tools";
    internal const string ReadySummary = "Ready: file operations, code search, shell execution, and code analysis";
    private const string ToolName = "CodingToolHarness";
    private static readonly string HarnessIdentity = $"{typeof(CodingToolHarness).Assembly.GetName().Name}::{nameof(CodingToolHarness)}";

    /// <summary>Creates the extension.</summary>
    public CodingHarnessTools() : base(ExtensionKey, static () => new CodingHarnessToolsState())
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event)
        => @event switch
        {
            ToolCallStartEvent start => IsCodingHarness(start.Name),
            ToolCallResultEvent result => IsCodingHarness(result.Name),
            ToolCallEndEvent end => IsCodingHarness(end.Name),
            _ => false
        };

    /// <inheritdoc />
    public override CodingHarnessToolsState Reduce(CodingHarnessToolsState state, AgentEvent @event, ThreadEventContext context)
    {
        var thread = context.Thread is { } key ? $"{key.SessionId}/{key.ThreadId}" : "";
        var row = state.ByThread.GetValueOrDefault(thread);
        switch (@event)
        {
            case ToolCallStartEvent start:
                context.Claim(start.CallId);
                // The first expansion in a thread makes its row; later ones are folded into it.
                row ??= new CodingHarnessToolsRow(start.CallId, IsActive: true, ActiveSummary);
                break;
            case ToolCallResultEvent result:
                context.Claim(result.CallId);
                row = row is null || row.CallId == result.CallId
                    ? new CodingHarnessToolsRow(result.CallId, IsActive: false, ReadySummary)
                    : row;
                break;
            case ToolCallEndEvent end:
                context.Claim(end.CallId);
                row = row is null || row.CallId == end.CallId
                    ? (row ?? new CodingHarnessToolsRow(end.CallId, false, ReadySummary)) with { IsActive = false }
                    : row;
                break;
        }

        if (row is not null)
        {
            state.ByThread[thread] = row;
            context.Items.Upsert(RowId, row);
        }
        return state;
    }

    // The call that expands the harness is named for it. A call of one of the harness's tools names the harness only as
    // its owner (ToolHarnessName), and is left to the other extensions.
    private static bool IsCodingHarness(string? name)
        => string.Equals(name, ToolName, StringComparison.Ordinal) ||
           AgentGeneratedRegistry.ToolHarnessInherits(name, HarnessIdentity);
}

/// <summary>The coding tools row of a thread.</summary>
/// <param name="CallId">The call that first expanded the tools.</param>
/// <param name="IsActive">Whether that call still runs.</param>
/// <param name="Summary">"Expanding coding tools", then what the tools offer.</param>
public sealed record CodingHarnessToolsRow(string CallId, bool IsActive, string Summary);

/// <summary>The coding tools row of each thread <see cref="CodingHarnessTools"/> has seen.</summary>
public sealed class CodingHarnessToolsState
{
    internal CodingHarnessToolsState()
    {
    }

    internal readonly Dictionary<string, CodingHarnessToolsRow> ByThread = new(StringComparer.Ordinal);

    /// <summary>Each thread's row, by "{session}/{thread}" (empty for an unnamed thread).</summary>
    public IReadOnlyDictionary<string, CodingHarnessToolsRow> Rows => ByThread;
}
