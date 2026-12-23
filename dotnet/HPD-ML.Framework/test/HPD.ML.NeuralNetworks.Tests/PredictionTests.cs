namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Rows are predicted together. Nobody should be able to tell.</summary>
public class PredictionTests
{
    private static readonly NetworkOptions Short = new() { Epochs = 1, Seed = 1 };

    /// <summary>The scores of every row in a table of its own.</summary>
    private static string Alone(IModel model, IDataHandle data, string column, FieldType type)
        => string.Join(" ", Made.Read<object>(data, column).Select(value =>
        {
            Array one = value is int[] words ? new[] { words } : new[] { (float[])value };
            return Made.Bits(model.Transform.Apply(Made.Table((column, type, one))));
        }));

    [Fact]
    public void Texts_OfAnyLength_GiveWhatTheyGiveAlone()
    {
        var data = Made.Reviews(700, 1); // more than are read ahead
        // The second network does not skip the zeros that fill up a text, so more of them would change its answer.
        foreach (var learner in new[] { Fits.Reviews(Short), ILearner.NeuralNetwork("Happy", () => new Unmasked(), options: Short, features: "Words") })
        {
            var model = learner.Fit(Made.Reviews(40, 2));
            Assert.Equal(Alone(model, data, "Words", new(typeof(int[]))), Made.Bits(model.Transform.Apply(data)));
        }
    }

    [Fact]
    public void Photos_GiveWhatTheyGiveAlone()
    {
        var data = Made.Photos(300, 1);
        var model = Fits.Photos(Short).Fit(Made.Photos(40, 2));
        Assert.Equal(Alone(model, data, "Photo", FieldType.Vector<float>(1, 12, 12)), Made.Bits(model.Transform.Apply(data)));
    }

    [Fact]
    public void ALoopThatRunsAsLongAsAnyRowNeeds_GivesEachRowItsOwn()
    {
        var data = Made.Rounds(300, 0, 30, 1);
        var model = ILearner.NeuralNetwork("End", () => new Repeater(), options: Short).Fit(Made.Rounds(20, 1, 3, 2));
        Assert.Equal(Alone(model, data, "Features", FieldType.Vector<float>(2)), Made.Bits(model.Transform.Apply(data)));
    }

    [Fact]
    public void OtherColumns_StayWithTheirRow()
    {
        var data = Made.Reviews(600, 1);
        var numbered = Made.Table(("Row", FieldType.Scalar<int>(), Enumerable.Range(0, 600).ToArray()), ("Words", new(typeof(int[])), Made.Read<int[]>(data, "Words")));
        var output = Fits.Reviews(Short).Fit(Made.Reviews(20, 2)).Transform.Apply(numbered);

        Assert.Equal(600, output.RowCount);
        Assert.Equal(Enumerable.Range(0, 600), Made.Read<int>(output, "Row"));
        using var cursor = output.GetCursor(["Row", "Score", "Probability", "PredictedLabel"]);
        Assert.Throws<InvalidOperationException>(() => cursor.Current);
        while (cursor.MoveNext())
            Assert.Equal(cursor.Current.GetValue<float>("Score") > 0, cursor.Current.GetValue<bool>("PredictedLabel"));
        Assert.False(cursor.MoveNext());
        Assert.Throws<InvalidOperationException>(() => cursor.Current);
    }

    /// <summary>A source without an end, that counts what is taken from it.</summary>
    private sealed class Endless(int? badRow = null) : IRowCursor
    {
        private static readonly Schema Schema = new([new Column("Features", FieldType.Vector<float>(3))], default);

        public int Taken { get; private set; }
        public bool Disposed { get; private set; }
        public IDataHandle Data => new CursorDataHandle(Schema, _ => this);
        public IRow Current => new DictionaryRow(Schema, new() { ["Features"] = Taken == badRow ? new float[2] : new float[] { Taken, 1, 2 } });

        public bool MoveNext()
        {
            Taken++;
            return true;
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Rows_AreTakenALittleAtATime()
    {
        var source = new Endless();
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Transform.Apply(source.Data);
        Assert.Equal(0, source.Taken);
        using (var cursor = output.GetCursor(["Score"]))
        {
            Assert.True(cursor.MoveNext());
            Assert.InRange(source.Taken, 1, 256);
            for (int i = 0; i < 1000; i++)
                Assert.True(cursor.MoveNext());
            Assert.InRange(source.Taken, 1001, 1001 + 256);
        }
        Assert.True(source.Disposed);
    }

    [Fact]
    public void ABadRow_FailsAfterTheRowsBeforeIt()
    {
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Transform.Apply(new Endless(badRow: 300).Data);
        using var cursor = output.GetCursor(["Score"]);
        for (int i = 1; i < 300; i++)
            Assert.True(cursor.MoveNext());
        Assert.Contains("in row 300", Assert.Throws<InvalidOperationException>(() => cursor.MoveNext()).Message);
        Assert.Throws<InvalidOperationException>(() => cursor.MoveNext());
    }

    [Fact]
    public void PredictOne_GivesTheSameAsTheTable()
    {
        var data = Made.Customers(30, 2);
        var model = Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(4), options: Short)).Fit(Made.Customers(40, 1));
        float[] scores = Made.Scores(model.Transform.Apply(data));
        var ages = Made.Read<float>(data, "Age");
        var cities = Made.Read<string>(data, "City");
        Assert.Equal(scores, ages.Zip(cities, (age, city) => model.PredictOne(("Age", age), ("City", city)).GetValue<float>("Score")));
    }

    [Fact]
    public void SeveralThreads_MayPredictAtOnce()
    {
        var (photos, reviews) = (Made.Photos(100, 1), Made.Reviews(300, 1));
        var (seeing, reading) = (Fits.Photos(Short).Fit(Made.Photos(20, 2)), Fits.Reviews(Short).Fit(Made.Reviews(20, 2)));
        // New models, so that the threads also compile at the same time.
        string[] Predict((IModel Seeing, IModel Reading) m) => [Made.Bits(m.Seeing.Transform.Apply(photos)), Made.Bits(m.Reading.Transform.Apply(reviews))];
        var expected = Predict((Fits.SaveAndLoad(seeing), Fits.SaveAndLoad(reading)));

        var answers = new string[8][];
        var threads = Enumerable.Range(0, 8).Select(i => new Thread(() => answers[i] = Predict((seeing, reading)))).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.All(answers, a => Assert.Equal(expected, a));
    }

    [Fact]
    public void ANumberThatIsMissing_IsAnError_NotAnAnswer()
    {
        // ChurnNet has a Relu, which would make 0 of it.
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        Assert.Contains("'Features' has NaN in row 1", Assert.Throws<InvalidOperationException>(
            () => model.PredictOne(("Features", new[] { 1, float.NaN, 2 }))).Message);
    }
}
