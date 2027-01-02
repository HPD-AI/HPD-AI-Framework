namespace HPD.ML.Recommendation;

/// <summary>
/// The training rows by user or by item: for each one, the others that it goes with, in order, and the numbers of the rows.
/// </summary>
/// <param name="Starts">Where the rows of each one start, and then the count of all.</param>
/// <param name="Others">The other one of each row.</param>
/// <param name="Values">The rating or the amount of each row.</param>
internal sealed record Pairs(int[] Starts, int[] Others, float[] Values) : IPairRows
{
    public int Count => Starts.Length - 1;

    public void Chunks(Action<PairChunk> work, CancellationToken ct) => work(new(0, Count, 0, Others, Values));

    /// <summary>Puts rows in the order of the user and then of the item. Rows of the same pair keep their order.</summary>
    public static Pairs ByUser(int[] users, int userCount, int[] items, int itemCount, float[] values)
        => Group(items, itemCount, users, values).Turn(userCount);

    /// <summary>The same rows by the other one.</summary>
    public Pairs Turn(int otherCount)
    {
        var owners = new int[Others.Length];
        for (int one = 0; one < Count; one++)
            owners.AsSpan(Starts[one]..Starts[one + 1]).Fill(one);
        return Group(Others, otherCount, owners, Values);
    }

    /// <summary>A counting sort, which keeps the order of rows with the same key.</summary>
    private static Pairs Group(int[] keys, int keyCount, int[] others, float[] values)
    {
        var starts = new int[keyCount + 1];
        foreach (int key in keys)
            starts[key + 1]++;
        for (int key = 0; key < keyCount; key++)
            starts[key + 1] += starts[key];

        var next = starts.AsSpan(0, keyCount).ToArray();
        var sortedOthers = new int[keys.Length];
        var sortedValues = new float[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            int to = next[keys[i]]++;
            (sortedOthers[to], sortedValues[to]) = (others[i], values[i]);
        }
        return new(starts, sortedOthers, sortedValues);
    }

    /// <summary>One row for each pair, with the sum of its values. This itself if no pair is there twice.</summary>
    public Pairs AddUp()
    {
        bool twice = false;
        for (int one = 0; one < Count && !twice; one++)
            for (int i = Starts[one] + 1; i < Starts[one + 1] && !twice; i++)
                twice = Others[i] == Others[i - 1];
        if (!twice)
            return this;

        var starts = new int[Starts.Length];
        var others = new int[Others.Length];
        var values = new float[Others.Length];
        int count = 0;
        for (int one = 0; one < Count; one++)
        {
            for (int i = Starts[one], end; i < Starts[one + 1]; i = end)
            {
                double sum = 0;
                for (end = i; end < Starts[one + 1] && Others[end] == Others[i]; end++)
                    sum += Values[end];
                others[count] = Others[i];
                values[count++] = (float)sum;
            }
            starts[one + 1] = count;
        }
        return new(starts, others[..count], values[..count]);
    }
}
