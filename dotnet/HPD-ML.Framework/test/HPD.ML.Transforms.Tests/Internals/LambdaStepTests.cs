namespace HPD.ML.Transforms.Tests;

using HPD.ML.Core;

public class LambdaStepTests
{
    [Fact]
    public void AStepThatGivesItsBatch_KeepsTheRows()
    {
        using var data = TestHelper.Data(("V", new[] { 1, 2, 3 }));
        var same = new LambdaTransform(batch => batch.Retain(), schema => schema).Apply(data);

        Assert.Equal([1, 2, 3], TestHelper.CollectInt(same, "V"));
    }

    [Fact]
    public void Rows_BeforeTheFirst_Throw_AndDisposeTwiceIsSafe()
    {
        using var data = TestHelper.Data(("V", new[] { 1 }));
        var rows = data.Rows().GetEnumerator();

        Assert.Throws<InvalidOperationException>(() => { _ = rows.Current.Schema; });
        rows.Dispose();
        rows.Dispose();
    }
}
