namespace HPD.ML.Core;

using System.Globalization;
using HPD.ML.Abstractions;

/// <summary>Decides which rows go to which side. Rows are numbered from 0.</summary>
internal static class Splitter
{
    public static (int[] Train, int[] Test) Split(IDataHandle rows, int count, double fraction, SplitBy? by, Random random)
    {
        // Rounded first, because 0.29 * 100 is 28.999999999999996.
        int wanted = (int)Math.Floor(Math.Round(count * fraction, 6));
        return by?.Kind switch
        {
            SplitKind.Group => ByGroup(Groups(rows, count, by.Column), fraction, wanted, random),
            SplitKind.Time => ByTime(Times(rows, count, by.Column), fraction, wanted),
            SplitKind.Label => ByLabel(Groups(rows, count, by.Column), fraction, wanted, random),
            _ => AtRandom(Shuffled(count, random), fraction, wanted)
        };
    }

    public static (int[] Train, int[] Test)[] Folds(IDataHandle rows, int length, int count, SplitBy? by, Random random)
    {
        switch (by?.Kind)
        {
            case SplitKind.Group:
                return GroupFolds(Groups(rows, length, by.Column), count, random);
            case SplitKind.Time:
                return TimeFolds(Times(rows, length, by.Column), count);
        }

        var groups = by is null ? null : Groups(rows, length, by.Column);
        if (count < 2 || count > length)
            throw new ArgumentOutOfRangeException(nameof(count), count,
                $"The number of folds must be at least 2 and at most the number of rows, which is {length}.");
        var order = Shuffled(length, random);
        return groups is null ? RandomFolds(order, count) : LabelFolds(groups, order, count, random);
    }

    private static int[] Shuffled(int count, Random random)
    {
        var order = Enumerable.Range(0, count).ToArray();
        random.Shuffle(order);
        return order;
    }

    private static void CheckBothSides(int rows, double fraction, int wanted)
    {
        if (fraction is > 0 and < 1 && (wanted == 0 || wanted == rows))
            throw new InvalidOperationException(FormattableString.Invariant(
                $"{rows} rows are too few to split with a test fraction of {fraction}: one side would be empty. Use more rows or another fraction."));
    }

    private static (int[] Train, int[] Test) AtRandom(int[] order, double fraction, int wanted)
    {
        CheckBothSides(order.Length, fraction, wanted);
        return (order[wanted..], order[..wanted]);
    }

    private static (int[] Train, int[] Test)[] RandomFolds(int[] order, int count)
    {
        var folds = new (int[], int[])[count];
        for (int f = 0; f < count; f++)
        {
            int start = (int)((long)f * order.Length / count);
            int end = (int)((f + 1L) * order.Length / count);
            folds[f] = ([.. order[..start], .. order[end..]], order[start..end]);
        }
        return folds;
    }

    // ── Groups ──

    private static (int[] Train, int[] Test) ByGroup(Grouping groups, double fraction, int wanted, Random random)
    {
        int rows = groups.OfRow.Length;
        if (fraction is 0 or 1)
            return Parts(rows, _ => fraction == 1);
        if (groups.Count < 2)
            throw new InvalidOperationException(
                $"Column '{groups.Column}' holds {Counted(groups.Count, "group")}, but both sides need one of their own. " +
                "Use data with more groups, or split by another column.");

        var sizes = groups.Sizes();
        var order = Shuffled(groups.Count, random);
        var test = new bool[groups.Count];
        int taken = 0, total = 0;
        foreach (int group in order)
            if (taken < groups.Count - 1 && Math.Abs(total + sizes[group] - wanted) < Math.Abs(total - wanted))
            {
                test[group] = true;
                taken++;
                total += sizes[group];
            }
        if (taken == 0)
            test[order.MinBy(group => sizes[group])] = true;

        return Parts(rows, row => test[groups.OfRow[row]]);
    }

    private static (int[] Train, int[] Test)[] GroupFolds(Grouping groups, int count, Random random)
    {
        if (count < 2 || count > groups.Count)
            throw new ArgumentOutOfRangeException(nameof(count), count,
                $"The number of folds must be at least 2 and at most the number of groups in '{groups.Column}', which is {groups.Count}.");

        // The largest groups first, each into the fold with the fewest rows. Groups of one size are in random order.
        var sizes = groups.Sizes();
        var fold = new int[groups.Count];
        var rows = new int[count];
        foreach (int group in Shuffled(groups.Count, random).OrderByDescending(group => sizes[group]))
        {
            int smallest = Array.IndexOf(rows, rows.Min());
            fold[group] = smallest;
            rows[smallest] += sizes[group];
        }

        return [.. Enumerable.Range(0, count).Select(f => Parts(groups.OfRow.Length, row => fold[groups.OfRow[row]] == f))];
    }

    // ── Labels ──

    private static (int[] Train, int[] Test) ByLabel(Grouping labels, double fraction, int wanted, Random random)
    {
        int rows = labels.OfRow.Length;
        CheckBothSides(rows, fraction, wanted);
        var sizes = labels.Sizes();

        // Every answer gets its share rounded down. The rows still wanted go one each to the answers that lost the
        // largest part by this, but last of all to one that would have no row left to train on.
        var share = Array.ConvertAll(sizes, size => Math.Round(size * fraction, 6));
        var take = Array.ConvertAll(share, value => (int)Math.Floor(value));
        var more = Shuffled(labels.Count, random)
            .Where(label => share[label] > take[label])
            .OrderBy(label => take[label] + 1 == sizes[label])
            .ThenByDescending(label => share[label] - take[label])
            .Take(wanted - take.Sum());
        foreach (int label in more)
            take[label]++;

        var test = new bool[rows];
        foreach (int row in Shuffled(rows, random))
            if (take[labels.OfRow[row]] > 0)
            {
                take[labels.OfRow[row]]--;
                test[row] = true;
            }
        return Parts(rows, row => test[row]);
    }

    private static (int[] Train, int[] Test)[] LabelFolds(Grouping labels, int[] order, int count, Random random)
    {
        // Dealt out like cards, one answer after the other: each fold gets its share of each answer and of all rows.
        var place = Shuffled(labels.Count, random);
        var fold = new int[order.Length];
        int next = 0;
        foreach (int row in order.OrderBy(row => place[labels.OfRow[row]]))
            fold[row] = next++ % count;
        return [.. Enumerable.Range(0, count).Select(f => Parts(order.Length, row => fold[row] == f))];
    }

    // ── Time ──

    /// <summary>For each row the place of its time among the different times, and how many rows are no later.</summary>
    private sealed record Timeline(string Column, int[] OfRow, int[] RowsUpTo);

    private static (int[] Train, int[] Test) ByTime(Timeline times, double fraction, int wanted)
    {
        int rows = times.OfRow.Length, distinct = times.RowsUpTo.Length;
        if (fraction is 0 or 1)
            return Parts(rows, _ => fraction == 1);
        if (distinct < 2)
            throw new InvalidOperationException(
                $"Column '{times.Column}' holds {Counted(distinct, "time")}, but test rows must be later than training rows. " +
                "Use data from more than one time.");

        // The last time to train on. Of two that are as close, the later one, which leaves more to train on.
        int last = Closest(times, rows - wanted, 0, distinct - 2);
        return Parts(rows, row => times.OfRow[row] > last);
    }

    private static (int[] Train, int[] Test)[] TimeFolds(Timeline times, int count)
    {
        int rows = times.OfRow.Length, distinct = times.RowsUpTo.Length;
        if (count < 2 || count > distinct - 1)
            throw new ArgumentOutOfRangeException(nameof(count), count,
                $"The number of folds must be at least 2 and less than the number of different times in '{times.Column}', which is {distinct}.");

        // The last time of each of the count + 1 parts.
        var ends = new int[count + 2];
        ends[0] = -1;
        ends[count + 1] = distinct - 1;
        for (int j = 1; j <= count; j++)
            ends[j] = Closest(times, (double)rows * j / (count + 1), ends[j - 1] + 1, distinct - 2 - (count - j));

        return [.. Enumerable.Range(1, count).Select(f => (
            Rows(rows, row => times.OfRow[row] <= ends[f]),
            Rows(rows, row => times.OfRow[row] > ends[f] && times.OfRow[row] <= ends[f + 1])))];
    }

    private static int Closest(Timeline times, double rows, int from, int to)
    {
        int best = from;
        for (int i = from + 1; i <= to; i++)
            if (Math.Abs(times.RowsUpTo[i] - rows) <= Math.Abs(times.RowsUpTo[best] - rows))
                best = i;
        return best;
    }

    // ── Reading ──

    private static int[] Rows(int count, Func<int, bool> wanted) => [.. Enumerable.Range(0, count).Where(wanted)];

    private static (int[] Train, int[] Test) Parts(int count, Func<int, bool> isTest)
        => (Rows(count, row => !isTest(row)), Rows(count, isTest));

    private static string Counted(int count, string what) => count == 1 ? $"one {what}" : $"{count} {what}s";

    /// <summary>The values of a column, one for each row, none of them missing.</summary>
    private static object[] Values(IDataHandle rows, int count, string column)
    {
        if (rows.Schema.FindByName(column) is null)
            throw new InvalidOperationException(
                $"There is no column '{column}' to split by. The columns are: {string.Join(", ", rows.Schema.Columns.Select(c => c.Name))}.");

        var values = new object[count];
        using var cursor = rows.GetCursor([column]);
        for (int row = 0; row < count && cursor.MoveNext(); row++)
        {
            var value = cursor.Current.GetValue<object?>(column);
            if (value is null || value is float.NaN || value is double.NaN || (value is string s && string.IsNullOrWhiteSpace(s)))
                throw new InvalidOperationException(
                    $"Row {row} of the column '{column}' has no value, so it is not known which side it belongs to. " +
                    "Give it one, or drop such rows before splitting.");
            // An array, for example, is only equal to itself, so equal rows would not be found.
            values[row] = value as IComparable ?? throw new InvalidOperationException(
                $"Column '{column}' holds {value.GetType().Name}, but rows can only be split by a single value, such as text, a number or a date.");
        }
        return values;
    }

    /// <summary>For each row the number of its value, counted in the order in which the values first appear.</summary>
    internal sealed record Grouping(string Column, int[] OfRow, IReadOnlyList<object> Values)
    {
        public int Count => Values.Count;

        public int[] Sizes()
        {
            var sizes = new int[Count];
            foreach (int group in OfRow)
                sizes[group]++;
            return sizes;
        }
    }

    internal static Grouping Groups(IDataHandle rows, int count, string column)
    {
        var values = Values(rows, count, column);
        var numbers = new Dictionary<object, int>();
        var distinct = new List<object>();
        var ofRow = new int[count];
        for (int row = 0; row < count; row++)
        {
            if (!numbers.TryGetValue(values[row], out int number))
            {
                numbers.Add(values[row], number = distinct.Count);
                distinct.Add(values[row]);
            }
            ofRow[row] = number;
        }
        return new Grouping(column, ofRow, distinct);
    }

    private static Timeline Times(IDataHandle rows, int count, string column)
    {
        var values = Values(rows, count, column);
        foreach (var value in values)
        {
            if (value is not (DateTime or DateTimeOffset or DateOnly or sbyte or byte or short or ushort or int or uint
                or long or ulong or float or double or decimal))
                throw new InvalidOperationException(
                    $"Column '{column}' holds {value.GetType().Name}, which has no order in time. " +
                    "Use a column of DateTime, DateTimeOffset, DateOnly or numbers.");
            if (value.GetType() != values[0].GetType())
                throw new InvalidOperationException(
                    $"Column '{column}' holds both {values[0].GetType().Name} and {value.GetType().Name}, which cannot be put in order. " +
                    "Use one type for all rows.");
        }

        var order = Enumerable.Range(0, count).ToArray();
        Array.Sort(order, (a, b) => ((IComparable)values[a]).CompareTo(values[b]));
        var ofRow = new int[count];
        var rowsUpTo = new List<int>();
        for (int i = 0; i < count; i++)
        {
            if (i == 0 || ((IComparable)values[order[i - 1]]).CompareTo(values[order[i]]) != 0)
                rowsUpTo.Add(i);
            ofRow[order[i]] = rowsUpTo.Count - 1;
            rowsUpTo[^1] = i + 1;
        }
        return new Timeline(column, ofRow, [.. rowsUpTo]);
    }

    // ── The groups of a learner ──

    /// <summary>The groups a learner has in a column, checked against how the rows are to be split.</summary>
    public static LearnerGroup LearnerGroups(IDataHandle rows, int count, string column, SplitBy by)
    {
        if (rows.Schema.FindByName(column) is null)
            throw new InvalidOperationException(
                $"The learner groups its rows by '{column}', but the data has no such column, so the groups cannot be kept apart. " +
                "If a step before the learner makes it, apply that step to the data first.");

        var groups = Groups(rows, count, column);
        if (by.Kind == SplitKind.Group && by.Column != column)
        {
            // Another column may be used if each of its values holds whole groups, such as the customer of a search.
            var other = Groups(rows, count, by.Column);
            var first = new int?[groups.Count];
            for (int row = 0; row < count; row++)
                if ((first[groups.OfRow[row]] ??= other.OfRow[row]) != other.OfRow[row])
                    throw new InvalidOperationException(
                        $"{by} does not keep the learner's groups together: the rows of group {Text(groups, groups.OfRow[row])} " +
                        $"in '{column}' have different values in '{by.Column}'. " +
                        $"Leave SplitBy out, or split by a column that has one value for each group in '{column}'.");
        }
        return new LearnerGroup(column, groups.OfRow, row => Text(groups, groups.OfRow[row]));
    }

    private static string Text(Grouping groups, int group) => Convert.ToString(groups.Values[group], CultureInfo.InvariantCulture)!;

    public sealed record LearnerGroup(string Column, int[] OfRow, Func<int, string> Name)
    {
        /// <summary>Throws if a group is in both sides of a fold.</summary>
        public void CheckApart((int[] Train, int[] Test)[] folds, SplitBy by)
        {
            foreach (var (train, test) in folds)
            {
                var trained = train.Select(row => OfRow[row]).ToHashSet();
                foreach (int row in test)
                    if (trained.Contains(OfRow[row]))
                        throw new InvalidOperationException(
                            $"{by} puts rows of group {Name(row)} in '{Column}' on both sides, and the learner must not be " +
                            $"tested on a group it has trained on. Leave SplitBy out to split by '{Column}'" +
                            (by.Kind == SplitKind.Time ? ", or give all rows of a group the same time." : "."));
            }
        }
    }
}
