namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>The steps of a plan over one source, made ready for the columns that are asked of the last one.</summary>
internal sealed class Chain
{
    private readonly List<(StepNode Node, int[] From, int[] To, DataSchema Schema)> _steps = [];
    private readonly List<Expr<bool>> _pushed = [];

    /// <param name="scan">A source in blocks, which may apply or use conditions itself; null for a stream.</param>
    /// <param name="steps">From the source up.</param>
    /// <param name="needed">The columns of the last step that are wanted, in ascending order.</param>
    public Chain(ScanNode? scan, IEnumerable<StepNode> steps, int[] needed)
    {
        var applied = steps.ToList();
        Push(scan, applied);
        // From the last step to the source, what each has to give.
        for (int i = applied.Count - 1; i >= 0; i--)
        {
            int[] before = [.. applied[i].Needs(needed).Distinct().Order()];
            _steps.Insert(0, (applied[i], before, needed, new DataSchema(needed.Select(c => applied[i].Schema[c]))));
            needed = before;
        }
        SourceColumns = needed;
    }

    public int[] SourceColumns { get; }
    public IReadOnlyList<Expr<bool>> Pushed => _pushed;
    public bool HasSteps => _steps.Count > 0;

    /// <summary>
    /// Offers the source the conditions that come before anything else. Steps whose condition it applies exactly are
    /// removed, so that the columns that only they read are not asked of it.
    /// </summary>
    private void Push(ScanNode? scan, List<StepNode> steps)
    {
        for (int i = 0; scan is not null && i < steps.Count; i++)
        {
            if (steps[i] is SelectNode { KeepsNames: true })
                continue;
            if (steps[i] is not FilterNode { Condition: { } condition })
                break;
            var use = scan.Uses(condition);
            if (use != FilterUse.Ignored)
                _pushed.Add(condition);
            if (use == FilterUse.Exact)
                steps.RemoveAt(i--);
        }
    }

    /// <summary>
    /// The plan's steps over a batch, which is used up. <paramref name="rows"/> says which rows of the block are there,
    /// null for all, and so does what is returned.
    /// </summary>
    public (ColumnBatch, int[]?) Apply(ColumnBatch batch, int[]? rows, BatchPool pool)
    {
        foreach (var (node, from, to, schema) in _steps)
        {
            var input = batch;
            using (input)
            {
                (batch, var kept) = node.Apply(input, from, to, schema, pool);
                if (kept is not null)
                    rows = rows is null ? kept : Array.ConvertAll(kept, i => rows[i]);
            }
        }
        return (batch, rows);
    }
}
