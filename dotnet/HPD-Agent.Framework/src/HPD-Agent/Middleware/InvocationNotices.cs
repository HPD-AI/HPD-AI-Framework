using System.Text;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>
/// Feedback for the model attributed to one invocation, delivered with that call's result regardless of how the
/// result itself is shown. Notices are bounded (see <see cref="InvocationNoticeLimits"/>) and ordered by group order,
/// then by emission order.
/// </summary>
/// <param name="Invocation">The invocation the notice is attributed to.</param>
/// <param name="Code">A stable, machine-readable code, or null.</param>
/// <param name="Text">The text the model receives.</param>
/// <param name="Truncated">
/// True when <paramref name="Text"/> was cut to fit a budget, or when this notice is the marker recording that
/// further notices were omitted (<see cref="InvocationNoticeLimits.TruncationMarkerCode"/>).
/// </param>
public sealed record InvocationNotice(
    InvocationIdentity Invocation,
    string? Code,
    string Text,
    bool Truncated = false);

/// <summary>The budgets that bound the notice channel.</summary>
public static class InvocationNoticeLimits
{
    /// <summary>Most notices one invocation can carry (not counting the truncation marker).</summary>
    public const int MaxCountPerInvocation = 8;
    /// <summary>Most UTF-8 bytes of notice text one invocation can carry.</summary>
    public const int MaxBytesPerInvocation = 4096;
    /// <summary>Most notices one group can carry in total (not counting truncation markers).</summary>
    public const int MaxCountPerGroup = 32;
    /// <summary>Most UTF-8 bytes of notice text one group can carry in total.</summary>
    public const int MaxBytesPerGroup = 16384;
    /// <summary>Code of the notice recording that further notices of an invocation were omitted.</summary>
    public const string TruncationMarkerCode = "notices_truncated";
    /// <summary>Suffix appended to a notice text that was cut to fit.</summary>
    public const string TruncationSuffix = " [truncated]";
    /// <summary>Text of the truncation marker notice.</summary>
    public const string TruncationMarkerText = "[further notices omitted]";
}

/// <summary>
/// Read-only record of a call of the group that already completed, as seen by the calls after it. The values are
/// the final, downstream-authorized ones: what the result-policy and completion hooks left, never the raw body result.
/// Denied, short-circuited and other not-run siblings appear with their typed outcome.
/// </summary>
/// <param name="Identity">Identity of the completed invocation.</param>
/// <param name="CallId">Provider call id.</param>
/// <param name="FunctionName">Requested function name.</param>
/// <param name="Outcome">How the call ended.</param>
/// <param name="Settlement">Whether its body is known to have stopped.</param>
/// <param name="Payload">The observable representation of its result.</param>
/// <param name="Notices">The notices attributed to it.</param>
public sealed record CompletedInvocation(
    InvocationIdentity Identity,
    string CallId,
    string? FunctionName,
    FunctionInvocationOutcome Outcome,
    FunctionBodySettlement Settlement,
    ToolResultPayload Payload,
    IReadOnlyList<InvocationNotice> Notices);

/// <summary>Group-wide notice budget, consumed serially in group order.</summary>
internal sealed class GroupNoticeBudget
{
    public int Count { get; set; }
    public int Bytes { get; set; }
}

/// <summary>
/// Collects the notices of one invocation under the per-invocation and per-group budgets.
/// Hooks run serially in the completion lane, so no locking is needed.
/// </summary>
internal sealed class InvocationNoticeCollector
{
    private readonly InvocationIdentity _identity;
    private readonly GroupNoticeBudget _group;
    private readonly List<InvocationNotice> _notices = [];
    private int _count;
    private int _bytes;
    private bool _markerAdded;

    public InvocationNoticeCollector(InvocationIdentity identity, GroupNoticeBudget group)
    {
        _identity = identity;
        _group = group;
    }

    public IReadOnlyList<InvocationNotice> Notices => _notices;

    public void Add(string text, string? code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var remaining = Math.Min(
            InvocationNoticeLimits.MaxBytesPerInvocation - _bytes,
            InvocationNoticeLimits.MaxBytesPerGroup - _group.Bytes);
        var countAvailable = _count < InvocationNoticeLimits.MaxCountPerInvocation &&
                             _group.Count < InvocationNoticeLimits.MaxCountPerGroup;
        var suffixBytes = Encoding.UTF8.GetByteCount(InvocationNoticeLimits.TruncationSuffix);
        if (!countAvailable || remaining <= suffixBytes)
        {
            AddMarker();
            return;
        }

        var truncated = false;
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > remaining)
        {
            var allowance = remaining - suffixBytes;
            var end = 0;
            var used = 0;
            while (end < text.Length)
            {
                var step = char.IsHighSurrogate(text[end]) && end + 1 < text.Length ? 2 : 1;
                var stepBytes = Encoding.UTF8.GetByteCount(text.AsSpan(end, step));
                if (used + stepBytes > allowance) break;
                used += stepBytes;
                end += step;
            }
            text = text[..end] + InvocationNoticeLimits.TruncationSuffix;
            bytes = used + suffixBytes;
            truncated = true;
        }

        _notices.Add(new InvocationNotice(_identity, code, text, truncated));
        _count++;
        _bytes += bytes;
        _group.Count++;
        _group.Bytes += bytes;
        // A cut notice used the rest of the byte budget, so anything after it is omitted.
        if (truncated) AddMarker();
    }

    private void AddMarker()
    {
        if (_markerAdded) return;
        _markerAdded = true;
        _notices.Add(new InvocationNotice(
            _identity,
            InvocationNoticeLimits.TruncationMarkerCode,
            InvocationNoticeLimits.TruncationMarkerText,
            Truncated: true));
    }
}

/// <summary>What the completion context knows about the call's place in its group.</summary>
internal sealed class InvocationCompletionFrame
{
    public InvocationCompletionFrame(
        InvocationIdentity identity,
        InvocationGroupView group,
        IReadOnlyList<CompletedInvocation> completed,
        InvocationNoticeCollector notices)
    {
        Identity = identity;
        Group = group;
        Completed = completed;
        Notices = notices;
    }

    public InvocationIdentity Identity { get; }
    public InvocationGroupView Group { get; }
    public IReadOnlyList<CompletedInvocation> Completed { get; }
    public InvocationNoticeCollector Notices { get; }

    /// <summary>A group of one for a context built outside the coordinator.</summary>
    internal static InvocationCompletionFrame Standalone(
        AgentContext baseContext, string callId, AIFunction? function,
        IReadOnlyDictionary<string, object?>? arguments, ResolvedFunctionInvocation? invocationMode)
    {
        var identity = new InvocationIdentity(
            Guid.NewGuid().ToString("N"), baseContext.ThreadExecutionId ?? string.Empty, null, callId,
            Guid.NewGuid().ToString("N"), 0);
        var view = new InvocationGroupView(
            identity.GroupId,
            InvocationGroupKind.Single,
            [new InvocationGroupCall(identity, callId, function?.Name, function,
                arguments ?? new Dictionary<string, object?>(), invocationMode)],
            0,
            null);
        return new InvocationCompletionFrame(identity, view, [], new InvocationNoticeCollector(identity, new GroupNoticeBudget()));
    }
}

/// <summary>Folds notices into the model-facing result of one call.</summary>
internal static class InvocationNoticeText
{
    internal const string SectionLabel = "[Notices]";

    /// <summary>
    /// The model-facing result with a clearly labelled notices section after it. The result value itself is not
    /// altered; with no notices the same object is returned.
    /// </summary>
    internal static object? Fold(object? result, IReadOnlyList<InvocationNotice> notices)
    {
        if (notices.Count == 0) return result;
        var section = Section(notices);
        switch (result)
        {
            case null:
                return section.TrimStart('\n');
            case string text:
                return text + section;
            case IEnumerable<AIContent> contents:
                return new List<AIContent>(contents) { new TextContent(section.TrimStart('\n')) };
            case AIContent content:
                return new List<AIContent> { content, new TextContent(section.TrimStart('\n')) };
            default:
                return new List<AIContent>
                {
                    new TextContent(ToolResultText.FromResult(result)),
                    new TextContent(section.TrimStart('\n'))
                };
        }
    }

    internal static string Section(IReadOnlyList<InvocationNotice> notices)
    {
        var builder = new StringBuilder("\n\n").Append(SectionLabel);
        foreach (var notice in notices)
        {
            builder.Append("\n- ");
            if (!string.IsNullOrEmpty(notice.Code)) builder.Append('[').Append(notice.Code).Append("] ");
            builder.Append(notice.Text);
        }
        return builder.ToString();
    }
}
