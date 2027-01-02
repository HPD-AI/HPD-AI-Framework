namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// What holds on every engine where the built-in one promises more, to the last bit: a row predicted alone and among
/// others gets nearly the same answer, and the same rows get the same bits each time.
/// </summary>
public class EveryEngineTests
{
    private static readonly NetworkOptions Short = new() { Epochs = 1, Seed = 1 };

    private static void Close(IEnumerable<float> expected, IEnumerable<float> actual, float within = 1e-5f)
    {
        float[] a = [.. expected], b = [.. actual];
        Assert.Equal(a.Length, b.Length);
        Assert.All(a.Zip(b), pair => Assert.Equal(pair.First, pair.Second, within));
    }

    [Fact]
    public void PredictOne_GivesNearlyWhatTheTableGives()
    {
        var data = Made.Customers(30, 2);
        var model = Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(4), options: Short)).Fit(Made.Customers(40, 1));
        var rows = Made.Read<float>(data, "Age").Zip(Made.Read<string>(data, "City"));
        Close(
            Made.Scores(model.Apply(data)),
            rows.Select(r => model.PredictOne(("Age", r.First), ("City", r.Second)).Get<float>("Score")));
    }

    [Fact]
    public void APhotoAlone_GetsNearlyWhatItGetsAmongOthers()
    {
        var data = Made.Photos(100, 1);
        var model = Fits.Photos(Short).Fit(Made.Photos(40, 2));
        var type = DataType.Vector(DataType.Float32, 1, 12, 12);
        static float[] Scores(IModel model, IDataHandle data) => [.. Made.Read<float[]>(model.Apply(data), "Score").SelectMany(s => s)];
        Close(
            Scores(model, data),
            Made.Read<float[]>(data, "Photo").SelectMany(photo => Scores(model, Made.Table(("Photo", type, new[] { photo })))));
    }

    [Fact]
    public void TheSameTable_GetsTheSameBitsEachTime_FromALoadedModelToo()
    {
        var (photos, reviews) = (Made.Photos(100, 1), Made.Reviews(300, 1));
        var seeing = Fits.Photos(Short).Fit(Made.Photos(40, 2));
        var reading = Fits.Reviews(Short).Fit(Made.Reviews(40, 2));
        foreach (var (model, data) in new[] { (seeing, (IDataHandle)photos), (reading, reviews) })
        {
            string first = Made.Bits(model.Apply(data));
            Assert.Equal(first, Made.Bits(model.Apply(data)));
            Assert.Equal(first, Made.Bits(Fits.SaveAndLoad(model).Apply(data)));
        }
    }

#if HPD_ML_ON_PJRT
    /// <summary>Without this, a build that did not install the package would pass on the built-in engine.</summary>
    [Fact]
    public void ThisRunIsOnPjrt() => Assert.IsType<HPD.ML.NeuralNetworks.Pjrt.PjrtEngine>(Engine.Current);
#endif
}
