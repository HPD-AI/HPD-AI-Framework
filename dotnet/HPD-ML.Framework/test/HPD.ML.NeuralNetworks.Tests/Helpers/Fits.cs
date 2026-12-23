namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>The learners that many tests use, and short ways to fit and to save them.</summary>
internal static class Fits
{
    public static ILearner Customers(ILearner network) => ILearner.Pipeline(
        ILearner.MinMaxNormalize("Age"),
        ILearner.OneHotEncode("City"),
        ITransform.Concatenate("Features", "Age", "City"),
        network);

    public static ILearner Amounts(NetworkOptions options) => ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options);

    public static ILearner Photos(NetworkOptions options)
        => ILearner.NeuralNetwork("Kind", () => new PhotoNet(3), classes: 3, options, features: "Photo");

    public static ILearner Reviews(NetworkOptions options)
        => ILearner.NeuralNetwork("Happy", () => new ReviewNet(12, 16), options: options, features: "Words");

    public static IModel Fit(this ILearner learner, IDataHandle train, IDataHandle? validation, IModel? from = null)
        => learner.Fit(new LearnerInput(train, validation, from));

    public static IModel SaveAndLoad(IModel model)
    {
        string path = Path.GetTempFileName();
        try
        {
            model.Save(path);
            return IModel.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static double PartRight<T>(IModel model, IDataHandle data, string label)
        => Made.Read<T>(data, label).Zip(Made.Read<T>(model.Transform.Apply(data), "PredictedLabel")).Average(p => p.First!.Equals(p.Second) ? 1.0 : 0);

    public static List<ProgressEvent> Follow(ILearner learner)
    {
        var events = new List<ProgressEvent>();
        learner.Progress.Subscribe(new Follower(events));
        return events;
    }

    public static double[] Metric(this List<ProgressEvent> events, string name)
        => [.. events.Where(e => e.MetricName == name).Select(e => e.MetricValue!.Value)];

    private sealed class Follower(List<ProgressEvent> events) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => events.Add(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
