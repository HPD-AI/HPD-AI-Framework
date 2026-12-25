namespace HPD.ML.Text.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks;
using HPD.ML.Serialization.Zip;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>The average of the words, without the zeros that fill up a short text.</summary>
public partial class ReviewNet(int words) : Module
{
    readonly Embedding table = new(words, 8);
    readonly Dense output = new(1);

    public override Tensor Forward(Tensor x)
    {
        var real = Reshape(x > 0f, x.Shape[0], x.Shape[1], 1);
        return Sum(Table(x) * real, 1) / (Sum(real, 1) + 0.001f) | Flatten | output;
    }
}

public class TrainingTests
{
    private static IDataHandle Reviews(int count, int seed)
    {
        string[] good = ["great", "lovely", "superb"], bad = ["awful", "boring", "poor"], other = ["the", "film", "was", "with", "music", "and", "actors"];
        var random = new Random(seed);
        bool[] liked = [.. Enumerable.Range(0, count).Select(_ => random.Next(2) == 1)];
        string[] texts = [.. liked.Select(l => string.Join(' ', Enumerable.Range(0, random.Next(2, 30))
            .Select(_ => other[random.Next(other.Length)]).Append((l ? good : bad)[random.Next(3)]).Shuffle()) + "!")];
        return InMemoryDataHandle.FromColumns(("Review", texts), ("Liked", liked));
    }

    [Fact]
    public void ATableOfTexts_TrainsFromStartToFinish()
    {
        const int Words = 1000;
        var model = (ILearner.Words("Review", max: Words)
            | ILearner.NeuralNetwork("Liked", () => new ReviewNet(Words), features: ["Words"], options: new() { Epochs = 60, LearningRate = 0.02f, Seed = 1 }))
            .Fit(Reviews(300, seed: 1), validation: Reviews(60, seed: 2));

        var test = Reviews(100, seed: 3);
        string file = Path.GetTempFileName();
        try
        {
            model.Save(file);
            var answers = Answers(model, test);
            Assert.True(answers.Count(a => a.Right) >= 95);
            Assert.Equal(answers, Answers(IModel.Load(file), test));
        }
        finally
        {
            File.Delete(file);
        }
        Assert.True(model.PredictOne(("Review", "A superb film, with Marsians")).GetValue<bool>("PredictedLabel"));
        Assert.False(model.PredictOne(("Review", "BORING")).GetValue<bool>("PredictedLabel"));
    }

    private static List<(float Score, bool Right)> Answers(IModel model, IDataHandle data)
    {
        var answers = new List<(float, bool)>();
        using var cursor = model.Apply(data).GetCursor(["Score", "PredictedLabel", "Liked"]);
        while (cursor.MoveNext())
            answers.Add((cursor.Current.GetValue<float>("Score"), cursor.Current.GetValue<bool>("PredictedLabel") == cursor.Current.GetValue<bool>("Liked")));
        return answers;
    }

    [Fact]
    public void AnEmbeddingThatIsTooSmall_SaysSoBeforeTraining()
    {
        var pipeline = ILearner.Words("Review", max: 100) | ILearner.NeuralNetwork("Liked", () => new ReviewNet(5), features: ["Words"]);
        Assert.Contains("table of 5 lines", Assert.Throws<InvalidOperationException>(() => { pipeline.Fit(Reviews(20, seed: 1)); }).Message);
    }

    [Fact]
    public void ANetworkOnTheTextItself_PointsToWords()
        => Assert.Contains("ILearner.Words", Assert.Throws<InvalidOperationException>(() =>
            { ILearner.NeuralNetwork("Liked", () => new ReviewNet(5), features: ["Review"]).Fit(Reviews(20, seed: 1)); }).Message);
}
