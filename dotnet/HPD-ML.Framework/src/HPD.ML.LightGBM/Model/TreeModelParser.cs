namespace HPD.ML.LightGBM;

using System.Globalization;

/// <summary>
/// Parses LightGBM's text model export into a managed TreeEnsemble.
///
/// LightGBM model text format uses sections like:
/// <code>
/// num_class=1
/// average_output
/// ...
/// Tree=0
/// num_leaves=X
/// split_feature=...
/// threshold=...
/// left_child=...
/// right_child=...
/// leaf_value=...
/// decision_type=...
/// cat_threshold=...
/// cat_boundaries=...
///
/// end of trees
/// </code>
/// </summary>
internal static class TreeModelParser
{
    internal static TreeEnsemble Parse(string modelString)
    {
        var lines = modelString.Split('\n');
        var trees = new List<RegressionTree>();
        bool averagesTrees = false;
        int numberOfClasses = 1;

        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i].Trim();

            if (line.StartsWith("num_class=", StringComparison.Ordinal))
                numberOfClasses = int.Parse(line.AsSpan()["num_class=".Length..], CultureInfo.InvariantCulture);

            // Written for a random forest.
            if (line == "average_output")
                averagesTrees = true;

            // Tree blocks start with "Tree=N"
            if (line.StartsWith("Tree=", StringComparison.Ordinal))
            {
                i++;
                var tree = ParseTree(lines, ref i);
                trees.Add(tree);
                continue;
            }

            if (line == "end of trees")
                break;

            i++;
        }

        // The initial score is already in the leaves of the first iteration, so there is no bias.
        return new TreeEnsemble(trees, bias: 0, numberOfClasses, averagesTrees);
    }

    private static RegressionTree ParseTree(string[] lines, ref int i)
    {
        int numLeaves = 0;
        int[]? splitFeatures = null;
        double[]? thresholds = null;
        int[]? leftChild = null;
        int[]? rightChild = null;
        int[]? decisionType = null;
        double[]? leafValues = null;
        uint[]? catThreshold = null;
        int[]? catBoundaries = null;

        while (i < lines.Length)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("Tree=", StringComparison.Ordinal)
                || line == "end of trees")
                break;

            if (line.StartsWith("num_leaves=", StringComparison.Ordinal))
                numLeaves = int.Parse(line.AsSpan()["num_leaves=".Length..], CultureInfo.InvariantCulture);
            else if (line.StartsWith("split_feature=", StringComparison.Ordinal))
                splitFeatures = ParseIntArray(line);
            else if (line.StartsWith("threshold=", StringComparison.Ordinal))
                thresholds = ParseDoubleArray(line);
            else if (line.StartsWith("left_child=", StringComparison.Ordinal))
                leftChild = ParseIntArray(line);
            else if (line.StartsWith("right_child=", StringComparison.Ordinal))
                rightChild = ParseIntArray(line);
            else if (line.StartsWith("decision_type=", StringComparison.Ordinal))
                decisionType = ParseIntArray(line);
            else if (line.StartsWith("leaf_value=", StringComparison.Ordinal))
                leafValues = ParseDoubleArray(line);
            else if (line.StartsWith("cat_threshold=", StringComparison.Ordinal))
                catThreshold = ParseArray(line, s => uint.Parse(s, CultureInfo.InvariantCulture));
            else if (line.StartsWith("cat_boundaries=", StringComparison.Ordinal))
                catBoundaries = ParseIntArray(line);

            i++;
        }

        int numNodes = numLeaves - 1;
        var isCategorical = new bool[Math.Max(numNodes, 0)];
        var categoricalValues = new HashSet<int>?[Math.Max(numNodes, 0)];

        var missingValues = new MissingValueRoute[Math.Max(numNodes, 0)];

        for (int n = 0; n < numNodes && decisionType is not null; n++)
        {
            // Bit 0: categorical. Bit 1: missing values go left. Bits 2 and 3: what is missing.
            isCategorical[n] = (decisionType[n] & 1) != 0;
            bool left = (decisionType[n] & 2) != 0;
            missingValues[n] = ((decisionType[n] >> 2) & 3) switch
            {
                0 => MissingValueRoute.NaNAsZero,
                1 => left ? MissingValueRoute.ZeroAndNaNLeft : MissingValueRoute.ZeroAndNaNRight,
                2 => left ? MissingValueRoute.NaNLeft : MissingValueRoute.NaNRight,
                _ => throw new FormatException($"Unknown LightGBM decision type {decisionType[n]}.")
            };

            // The threshold of a categorical split is the index of its bitset.
            if (isCategorical[n])
                categoricalValues[n] = ExtractCategorySet(catThreshold!, catBoundaries!, (int)thresholds![n]);
        }

        return new RegressionTree(
            numLeaves,
            splitFeatures ?? [],
            thresholds ?? [],
            leftChild ?? [],
            rightChild ?? [],
            isCategorical,
            categoricalValues,
            missingValues,
            leafValues ?? []);
    }

    private static HashSet<int> ExtractCategorySet(uint[] catThreshold, int[] catBoundaries, int catSplitIndex)
    {
        var categories = new HashSet<int>();

        int start = catBoundaries[catSplitIndex];
        int end = catBoundaries[catSplitIndex + 1];

        for (int word = start; word < end; word++)
        {
            uint bits = catThreshold[word];
            for (int bit = 0; bit < 32; bit++)
            {
                if ((bits & (1u << bit)) != 0)
                    categories.Add((word - start) * 32 + bit);
            }
        }

        return categories;
    }

    private static int[] ParseIntArray(string line)
        => ParseArray(line, s => int.Parse(s, CultureInfo.InvariantCulture));

    /// <summary>LightGBM writes infinity as "inf", for example as the threshold of a split on missing values only.</summary>
    private static double[] ParseDoubleArray(string line)
        => ParseArray(line, s => s switch
        {
            "inf" => double.PositiveInfinity,
            "-inf" => double.NegativeInfinity,
            "nan" or "-nan" => double.NaN,
            _ => double.Parse(s, CultureInfo.InvariantCulture)
        });

    private static T[] ParseArray<T>(string line, Func<string, T> parse)
        => [.. line.Split('=', 2)[1].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(parse)];
}
