namespace HPD.Agent.TUI.Threads;

/// <summary>Folds runs of consecutive tool calls in a turn's work into groups.</summary>
public static class ThreadToolGroups
{
    /// <summary>
    /// Folds each run of consecutive tool calls into one <see cref="ThreadToolGroupPart"/>, so five quick calls read as
    /// one row ("Used 5 tools"). A call stays on its own when anything else (reasoning, reply text, a warning, an
    /// extension's row) sits between it and the next call. Drafts with no text (a model step that only called tools) and
    /// calls an extension claimed (<see cref="ToolCall.ClaimedBy"/>) are dropped and do not split a run. A group's id
    /// comes from its first call, so it does not change while the run grows.
    /// </summary>
    /// <param name="parts">The work's parts.</param>
    /// <param name="minSize">
    /// The fewest consecutive calls that become a group. Default 2: a lone call stays a call. 1 makes every run a group.
    /// </param>
    public static IReadOnlyList<ThreadWorkPart> Group(IReadOnlyList<ThreadWorkPart> parts, int minSize = 2)
    {
        ArgumentNullException.ThrowIfNull(parts);
        minSize = Math.Max(1, minSize);
        var result = new List<ThreadWorkPart>(parts.Count);
        var run = new List<ToolCall>();
        var runParts = new List<ThreadWorkPart>();

        void Flush()
        {
            if (run.Count == 0)
                return;
            if (run.Count >= minSize)
                result.Add(new ThreadToolGroupPart(CreateGroup(run)));
            else
                result.AddRange(runParts);
            run.Clear();
            runParts.Clear();
        }

        foreach (var part in parts)
        {
            if (IsBlankDraft(part) || part is ThreadToolPart { Tool.IsClaimed: true })
                continue;
            if (part is ThreadToolPart tool)
            {
                run.Add(tool.Tool);
                runParts.Add(part);
                continue;
            }
            Flush();
            result.Add(part);
        }
        Flush();
        return result;
    }

    /// <summary>Whether a part is a draft with no text yet: a model step that only called tools, or a reply not started.</summary>
    /// <param name="part">The part.</param>
    public static bool IsBlankDraft(ThreadWorkPart part)
        => part is ThreadAssistantDraftPart draft && string.IsNullOrWhiteSpace(draft.Message.Text);

    /// <summary>Makes a group of tool calls.</summary>
    /// <param name="tools">The calls, at least one.</param>
    /// <exception cref="ArgumentException">There are no calls.</exception>
    public static ThreadToolGroup CreateGroup(IReadOnlyList<ToolCall> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        if (tools.Count == 0)
            throw new ArgumentException("A tool group needs at least one call.", nameof(tools));
        var status = tools.Any(static tool => tool.Status == ToolCallStatus.Failed)
            ? ThreadToolGroupStatus.Failed
            : tools.Any(static tool => tool.IsActive)
                ? ThreadToolGroupStatus.Active
                : tools.Any(static tool => tool.Status == ToolCallStatus.Cancelled)
                    ? ThreadToolGroupStatus.Cancelled
                    : ThreadToolGroupStatus.Completed;
        var count = tools.Count;
        // Only the first word changes as the run finishes, so the row keeps its width.
        var verb = status switch
        {
            ThreadToolGroupStatus.Active => "Using",
            ThreadToolGroupStatus.Cancelled => "Stopped ·",
            _ => "Used"
        };
        return new ThreadToolGroup(
            "tool-group:" + tools[0].CallId,
            $"{verb} {count} {(count == 1 ? "tool" : "tools")}",
            Summarize(tools),
            status,
            tools.ToArray(),
            status == ThreadToolGroupStatus.Failed);
    }

    // "multiply ×2, add, divide": names in the order first called, with repeats counted.
    private static string Summarize(IReadOnlyList<ToolCall> tools)
    {
        var counts = new List<(string Name, int Count)>();
        foreach (var tool in tools)
        {
            var index = counts.FindIndex(item => item.Name == tool.Name);
            if (index >= 0)
                counts[index] = (tool.Name, counts[index].Count + 1);
            else
                counts.Add((tool.Name, 1));
        }
        return string.Join(", ", counts.Select(static item => item.Count > 1 ? $"{item.Name} ×{item.Count}" : item.Name));
    }
}
