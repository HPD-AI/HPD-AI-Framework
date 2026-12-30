namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Transforms;

/// <summary>What each input of a model holds, and the summary of the data it was trained on.</summary>
public class ReferenceTests
{
    private const int Count = 200;

    private static IDataHandle Houses() => InMemoryDataHandle.FromColumns(
        ("Size", Enumerable.Range(0, Count).Select(i => i == 0 ? float.NaN : i).ToArray()),
        ("City", Enumerable.Range(0, Count).Select(i => i % 4 == 0 ? "Lyon" : "Paris").ToArray()),
        ("Note", Enumerable.Range(0, Count).Select(i => $"a note about house {i}").ToArray()),
        ("Price", Enumerable.Range(0, Count).Select(i => 2f * i).ToArray()));

    private static ILearner Learner()
        => ILearner.ReplaceMissing("Size")
            | ILearner.OneHotEncode("City")
            | ITransform.Concatenate("Features", "Size", "City")
            | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = 1 });

    private static ColumnSummary Of(IModel model, string column)
        => Assert.Single(model.Contract!.Reference!, s => s.Column == column);

    [Fact]
    public void EachInput_SaysWhatItHolds()
    {
        var predict = Learner().Fit(Houses()).Contract!.Find("predict")!;

        Assert.Equal([("Size", ValueKind.Number), ("City", ValueKind.Category)], predict.Details.Select(d => (d.Column, d.Kind)));
        Assert.Equal(["Lyon", "Paris"], predict.Details[1].Values!.Order());
    }

    [Fact]
    public void Fit_KeepsASummaryOfInputsAndAnswers()
    {
        var model = Learner().Fit(Houses());

        Assert.Equal(["City", "Score", "Size"], model.Contract!.Reference!.Select(s => s.Column).Order());
        var size = Of(model, "Size");
        Assert.Equal((false, SummaryOf.Value, (long)Count, 1.0 / Count), (size.Output, size.Of, size.Rows, size.Missing));
        Assert.Equal(9, size.Edges.Count);
        Assert.Equal(1, size.Shares.Sum(), 6);
        Assert.All(size.Shares, share => Assert.InRange(share, 0.05, 0.15));

        var city = Of(model, "City");
        Assert.Equal(["Paris", "Lyon"], city.Values);
        Assert.Equal([0.75, 0.25, 0], city.Shares);
        Assert.True(Of(model, "Score").Output);
    }

    [Fact]
    public void TextThatDoesNotRepeat_IsKeptAsLengthsOnly()
    {
        var model = (ILearner.TextFeaturize("Note", "Features") | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = 1 }))
            .Fit(Houses());

        var note = Of(model, "Note");
        Assert.Equal(SummaryOf.Length, note.Of);
        Assert.Empty(note.Values);
    }

    [Fact]
    public void WithoutAReference_NothingOfTheDataIsKept()
        => Assert.Null(Learner().Fit(Houses(), keepReference: false).Contract!.Reference);

    [Fact]
    public void ASavedModel_KeepsBoth()
    {
        var model = Learner().Fit(Houses());

        var loaded = RoundTrip.SaveAndLoad(model);

        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(model.Contract!.Reference),
            System.Text.Json.JsonSerializer.Serialize(loaded.Contract!.Reference));
        var details = loaded.Contract.Find("predict")!.Details;
        Assert.Equal([ValueKind.Number, ValueKind.Category], details.Select(d => d.Kind));
        Assert.Equal(model.Contract.Find("predict")!.Details[1].Values, details[1].Values);
    }

    [Fact]
    public void ACall_WithAColumnOfTheWrongType_IsRefused()
    {
        var model = Learner().Fit(Houses());
        var wrong = InMemoryDataHandle.FromColumns(("Size", new[] { "big" }), ("City", new[] { 3 }));

        var error = Assert.Throws<ArgumentException>(() => model.Invoke("predict", wrong));

        Assert.Contains("column 'Size' holds String, but Single is needed", error.Message);
        Assert.Contains("column 'City' holds Int32, but String is needed", error.Message);
        // Another kind of number, and a value the model does not know, are not mistakes.
        model.Invoke("predict", InMemoryDataHandle.FromColumns(("Size", new[] { 80 }), ("City", new[] { "Nice" })));
    }
}
