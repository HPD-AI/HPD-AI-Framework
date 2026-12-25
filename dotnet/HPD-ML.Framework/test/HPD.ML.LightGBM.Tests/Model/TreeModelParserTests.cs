namespace HPD.ML.LightGBM.Tests;

public class TreeModelParserTests
{
    private static string SingleTreeModel(
        int numLeaves = 3,
        string splitFeature = "0 1",
        string threshold = "0.5 1.5",
        string leftChild = "-1 -2",
        string rightChild = "1 -3",
        string leafValue = "0.1 0.2 0.3",
        string? decisionType = null,
        string? catThreshold = null,
        string? catBoundaries = null,
        string? header = null)
    {
        var lines = new List<string>();
        if (header is not null)
            lines.Add(header);
        lines.Add("Tree=0");
        lines.Add($"num_leaves={numLeaves}");
        lines.Add($"split_feature={splitFeature}");
        lines.Add($"threshold={threshold}");
        lines.Add($"left_child={leftChild}");
        lines.Add($"right_child={rightChild}");
        lines.Add($"leaf_value={leafValue}");
        if (decisionType is not null)
            lines.Add($"decision_type={decisionType}");
        if (catThreshold is not null)
            lines.Add($"cat_threshold={catThreshold}");
        if (catBoundaries is not null)
            lines.Add($"cat_boundaries={catBoundaries}");
        lines.Add("");
        lines.Add("end of trees");
        return string.Join('\n', lines);
    }

    [Fact]
    public void Parse_SingleTree_ExtractsNumLeaves()
    {
        var model = SingleTreeModel(numLeaves: 3);
        var ensemble = TreeModelParser.Parse(model);

        Assert.Single(ensemble.Trees);
        Assert.Equal(3, ensemble.Trees[0].NumLeaves);
    }

    [Fact]
    public void Parse_SingleTree_ExtractsSplitFeatures()
    {
        var model = SingleTreeModel(splitFeature: "0 1");
        var ensemble = TreeModelParser.Parse(model);

        Assert.Equal([0, 1], ensemble.Trees[0].SplitFeatures);
    }

    [Fact]
    public void Parse_SingleTree_ExtractsThresholds()
    {
        var model = SingleTreeModel(threshold: "0.5 1.5");
        var ensemble = TreeModelParser.Parse(model);

        Assert.Equal(0.5, ensemble.Trees[0].Thresholds[0], 1e-10);
        Assert.Equal(1.5, ensemble.Trees[0].Thresholds[1], 1e-10);
    }

    [Fact]
    public void Parse_SingleTree_ExtractsLeafValues()
    {
        var model = SingleTreeModel(leafValue: "0.1 0.2 0.3");
        var ensemble = TreeModelParser.Parse(model);

        Assert.Equal(3, ensemble.Trees[0].LeafValues.Length);
        Assert.Equal(0.1, ensemble.Trees[0].LeafValues[0], 1e-10);
        Assert.Equal(0.2, ensemble.Trees[0].LeafValues[1], 1e-10);
        Assert.Equal(0.3, ensemble.Trees[0].LeafValues[2], 1e-10);
    }

    [Fact]
    public void Parse_MultipleTrees_ParsesAll()
    {
        var model = string.Join('\n',
            "Tree=0",
            "num_leaves=2",
            "split_feature=0",
            "threshold=1.0",
            "left_child=-1",
            "right_child=-2",
            "leaf_value=0.1 0.2",
            "",
            "Tree=1",
            "num_leaves=2",
            "split_feature=1",
            "threshold=2.0",
            "left_child=-1",
            "right_child=-2",
            "leaf_value=0.3 0.4",
            "",
            "Tree=2",
            "num_leaves=2",
            "split_feature=0",
            "threshold=3.0",
            "left_child=-1",
            "right_child=-2",
            "leaf_value=0.5 0.6",
            "",
            "end of trees");

        var ensemble = TreeModelParser.Parse(model);
        Assert.Equal(3, ensemble.Trees.Count);
    }

    [Fact]
    public void Parse_NumClass_ParsesCorrectly()
    {
        var model = "num_class=3\n" + SingleTreeModel();
        var ensemble = TreeModelParser.Parse(model);
        Assert.Equal(3, ensemble.NumberOfClasses);
    }

    [Fact]
    public void Parse_CategoricalSplits_ExtractsBitsets()
    {
        // One categorical split (node 0), one numerical split (node 1)
        // decision_type bit 0 = categorical
        // cat_boundaries: [0, 1] means cat split 0 spans catThreshold[0..1)
        // cat_threshold[0] = 0b1010 = bits 1 and 3 set → categories {1, 3}
        var model = SingleTreeModel(
            decisionType: "1 0",
            catThreshold: "10",       // 0b1010 = {1, 3}
            catBoundaries: "0 1");

        var ensemble = TreeModelParser.Parse(model);
        var tree = ensemble.Trees[0];

        Assert.True(tree.IsCategoricalSplit[0]);
        Assert.False(tree.IsCategoricalSplit[1]);
        Assert.NotNull(tree.CategoricalValues[0]);
        Assert.Contains(1, tree.CategoricalValues[0]!);
        Assert.Contains(3, tree.CategoricalValues[0]!);
        Assert.DoesNotContain(0, tree.CategoricalValues[0]!);
        Assert.DoesNotContain(2, tree.CategoricalValues[0]!);
    }

    [Fact]
    public void Parse_CategoricalSplits_FindTheirBitsetsByThreshold()
    {
        // Node 0 uses bitset 1, which has two words: categories 31 and 32. Node 1 uses bitset 0: category 0.
        var model = SingleTreeModel(
            threshold: "1 0", decisionType: "1 1", catThreshold: "1 2147483648 1", catBoundaries: "0 1 3");

        var tree = TreeModelParser.Parse(model).Trees[0];

        Assert.Equal([31, 32], tree.CategoricalValues[0]!.Order());
        Assert.Equal([0], tree.CategoricalValues[1]!);
    }

    [Theory]
    [InlineData(0, MissingValueRoute.NaNAsZero)]
    [InlineData(2, MissingValueRoute.NaNAsZero)]
    [InlineData(4, MissingValueRoute.ZeroAndNaNRight)]
    [InlineData(6, MissingValueRoute.ZeroAndNaNLeft)]
    [InlineData(8, MissingValueRoute.NaNRight)]
    [InlineData(10, MissingValueRoute.NaNLeft)]
    public void Parse_DecisionType_GivesTheMissingValueRoute(int decisionType, MissingValueRoute expected)
    {
        var tree = TreeModelParser.Parse(SingleTreeModel(decisionType: $"{decisionType} 0")).Trees[0];
        Assert.Equal([expected, MissingValueRoute.NaNAsZero], tree.MissingValues);
        Assert.Equal([false, false], tree.IsCategoricalSplit);
    }

    [Fact]
    public void Parse_InfiniteThreshold()
        => Assert.Equal([double.PositiveInfinity, double.NegativeInfinity],
            TreeModelParser.Parse(SingleTreeModel(threshold: "inf -inf")).Trees[0].Thresholds);

    [Theory]
    [InlineData(null, false)]
    [InlineData("average_output", true)]
    public void Parse_AverageOutput(string? header, bool expected)
        => Assert.Equal(expected, TreeModelParser.Parse(SingleTreeModel(header: header)).AveragesTrees);

    [Fact]
    public void Parse_EndOfTrees_StopsProcessing()
    {
        var model = string.Join('\n',
            "Tree=0",
            "num_leaves=2",
            "split_feature=0",
            "threshold=1.0",
            "left_child=-1",
            "right_child=-2",
            "leaf_value=0.1 0.2",
            "",
            "end of trees",
            "",
            "Tree=1",
            "num_leaves=2",
            "split_feature=0",
            "threshold=2.0",
            "left_child=-1",
            "right_child=-2",
            "leaf_value=0.3 0.4");

        var ensemble = TreeModelParser.Parse(model);
        // Only tree 0 should be parsed — tree 1 is after "end of trees"
        Assert.Single(ensemble.Trees);
    }
}
