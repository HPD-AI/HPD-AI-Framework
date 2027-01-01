namespace HPD.ML.Runtime.Tests;

using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM;
using HPD.ML.NeuralNetworks;
using HPD.ML.Recommendation;
using HPD.ML.Regression;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Many calls at once on one model give what one call at a time gives.</summary>
public class AtOnceTests : ModelFiles
{
    private const int Count = 120;

    private static IDataHandle Houses() => InMemoryDataHandle.FromColumns(
        ("Size", Enumerable.Range(0, Count).Select(i => i % 17 == 0 ? float.NaN : i).ToArray()),
        ("City", Enumerable.Range(0, Count).Select(i => i % 3 == 0 ? "Lyon" : "Paris").ToArray()),
        ("Note", Enumerable.Range(0, Count).Select(i => i % 2 == 0 ? "bright flat with a view" : "dark cellar").ToArray()),
        ("Price", Enumerable.Range(0, Count).Select(i => 2f * i).ToArray()));

    private static ILearner Prepared()
        => ILearner.ReplaceMissing("Size")
            | ILearner.OneHotEncode("City")
            | ILearner.TextFeaturize("Note", "Words")
            | ITransform.Concatenate("Features", "Size", "City", "Words")
            | ILearner.MinMaxNormalize("Features");

    private async Task Check(IModel model, IDataHandle rows, string operation = "predict")
    {
        await using var models = new ModelRuntime(new() { MaxConcurrentCalls = 8, MaxWaiting = 1000 });
        await models.LoadAsync("model", Saved(model, "model"));
        var served = models["model"];

        async Task<string> Ask()
        {
            var answer = (await served.InvokeAsync(operation, rows)).Rows;
            return JsonSerializer.Serialize(answer.Schema.Columns.Select(c => Values(answer, c.Name)));
        }

        string alone = await Ask();
        var together = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Ask()));

        Assert.All(together, each => Assert.Equal(alone, each));
    }

    private static List<object> Values(IDataHandle rows, string name)
    {
        var values = new List<object>();
        using var cursor = rows.GetCursor([name]);
        while (cursor.MoveNext())
        {
            var type = rows.Schema.FindByName(name)!.Type;
            values.Add(
                type.ClrType == typeof(float) && !type.IsVector ? cursor.Current.GetValue<float>(name).ToString("R")
                : type.ClrType == typeof(bool) ? cursor.Current.GetValue<bool>(name)
                : type.ClrType == typeof(string) && !type.IsVector ? cursor.Current.GetValue<string>(name)
                : (object?)cursor.Current.GetValue<object>(name) ?? "");
        }

        return values;
    }

    [Fact]
    public Task LinearRegression()
        => Check((Prepared() | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = 1 })).Fit(Houses()), Houses());

    [Fact]
    public Task LightGbm()
        => Check((Prepared() | ILearner.LightGbmRegression("Price")).Fit(Houses()), Houses());

    [Fact]
    public Task NeuralNetwork()
        => Check((Prepared() | ILearner.NeuralNetwork("Price", () => new SmallNet(), options: new() { Epochs = 2, Seed = 1 })).Fit(Houses()), Houses());

    private static IDataHandle Ratings() => InMemoryDataHandle.FromColumns(
        ("User", Enumerable.Range(0, Count).Select(i => $"u{i % 11}").ToArray()),
        ("Item", Enumerable.Range(0, Count).Select(i => $"i{i * 7 % 13}").ToArray()),
        ("Stars", Enumerable.Range(0, Count).Select(i => 1f + i % 5).ToArray()));

    [Theory]
    [InlineData("recommend", "User")]
    [InlineData("similar", "Item")]
    public Task Recommendation(string operation, string column)
        => Check(
            ILearner.MatrixFactorization("User", "Item", "Stars").Fit(Ratings()),
            InMemoryDataHandle.FromColumns((column, Values(Ratings(), column).Cast<string>().ToArray())),
            operation);

    [Theory]
    [InlineData("predict")]
    [InlineData("forecast")]
    public Task Forecasting(string operation)
    {
        var sales = InMemoryDataHandle.FromColumns(
            ("Sales", Enumerable.Range(0, Count).Select(i => 10f + i % 7).ToArray()));
        return Check(ILearner.SsaForecasting("Sales", new() { WindowSize = 14, Horizon = 7 }).Fit(sales), sales, operation);
    }
}

internal sealed partial class SmallNet : Module
{
    private readonly Weight weights = new(Start.Zeros);

    protected override Tensor Compute(Tensor x) => MatMul(x, weights.Of(x.Shape[^1], 1));
}
