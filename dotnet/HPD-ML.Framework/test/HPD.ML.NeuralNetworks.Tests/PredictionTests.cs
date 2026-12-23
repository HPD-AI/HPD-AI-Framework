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
            return Made.Bits(model.Apply(Made.Table((column, type, one))));
        }));

    [Fact]
    public void Texts_OfAnyLength_GiveWhatTheyGiveAlone()
    {
        var data = Made.Reviews(700, 1); // more than are read ahead
        // The second network does not skip the zeros that fill up a text, so more of them would change its answer.
        foreach (var learner in new[] { Fits.Reviews(Short), ILearner.NeuralNetwork("Happy", () => new Unmasked(), options: Short, features: "Words") })
        {
            var model = learner.Fit(Made.Reviews(40, 2));
            Assert.Equal(Alone(model, data, "Words", new(typeof(int[]))), Made.Bits(model.Apply(data)));
        }
    }

    [Fact]
    public void Photos_GiveWhatTheyGiveAlone()
    {
        var data = Made.Photos(300, 1);
        var model = Fits.Photos(Short).Fit(Made.Photos(40, 2));
        Assert.Equal(Alone(model, data, "Photo", FieldType.Vector<float>(1, 12, 12)), Made.Bits(model.Apply(data)));
    }

    [Fact]
    public void ALoopThatRunsAsLongAsAnyRowNeeds_GivesEachRowItsOwn()
    {
        var data = Made.Rounds(300, 0, 30, 1);
        var model = ILearner.NeuralNetwork("End", () => new Repeater(), options: Short).Fit(Made.Rounds(20, 1, 3, 2));
        Assert.Equal(Alone(model, data, "Features", FieldType.Vector<float>(2)), Made.Bits(model.Apply(data)));
    }

    [Fact]
    public void OtherColumns_StayWithTheirRow()
    {
        var data = Made.Reviews(600, 1);
        var numbered = Made.Table(("Row", FieldType.Scalar<int>(), Enumerable.Range(0, 600).ToArray()), ("Words", new(typeof(int[])), Made.Read<int[]>(data, "Words")));
        var output = Fits.Reviews(Short).Fit(Made.Reviews(20, 2)).Apply(numbered);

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
    private sealed class Endless(int size = 3, int? badRow = null) : IRowCursor
    {
        private static readonly Schema Schema = new([new Column("Features", new FieldType(typeof(float[]))), new Column("Other", FieldType.Scalar<int>())], default);

        public int Taken { get; private set; }
        public bool Disposed { get; private set; }
        public string[] Columns { get; private set; } = [];
        public IDataHandle Data => new CursorDataHandle(Schema, columns =>
        {
            Columns = [.. columns];
            return this;
        });
        public IRow Current => new DictionaryRow(Schema, new() { ["Features"] = Taken == badRow ? new float[2] : [Taken, .. new float[size - 1]] });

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
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Apply(source.Data);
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
        // The network needs its column, even if nobody asked for it, and nothing else.
        Assert.Equal(["Features"], source.Columns);
    }

    [Fact]
    public void ManyRows_GiveWhatFewGive_AndAreNotTakenFarAhead()
    {
        const int Count = 12_000;
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        var source = new Endless();
        using var cursor = model.Apply(source.Data).GetCursor(["Score"]);
        var scores = new float[Count];
        for (int i = 0; i < Count; i++)
        {
            Assert.True(cursor.MoveNext());
            Assert.InRange(source.Taken, i + 1, i + 1 + Math.Max(256, i / 4));
            scores[i] = cursor.Current.GetValue<float>("Score");
        }

        for (int at = 0; at < Count; at += 100)
        {
            var few = Made.Table(("Features", FieldType.Vector<float>(3), Enumerable.Range(at + 1, 100).Select(i => new float[] { i, 0, 0 }).ToArray()));
            Assert.Equal(Made.Scores(model.Apply(few)), scores[at..(at + 100)]);
        }
    }

    [Theory]
    [InlineData(float.NaN, "has NaN in row 11000")]
    [InlineData(float.MaxValue, "gives no number for row 11000")]
    public void ABadRowAmongMany_FailsAfterTheRowsBeforeIt(float bad, string expected)
    {
        var rows = Enumerable.Range(1, 12_000).Select(i => i == 11_000 ? new[] { bad, bad, bad } : [i % 7, 1, 0]).ToArray();
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        Assert.Throws<InvalidOperationException>(() => model.PredictOne(("Features", rows[10_999])));
        var output = model.Apply(Made.Table(("Features", FieldType.Vector<float>(3), rows)));
        using var cursor = output.GetCursor(["Score"]);
        for (int i = 1; i < 11_000; i++)
            Assert.True(cursor.MoveNext());
        for (int i = 0; i < 2; i++)
            Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => cursor.MoveNext()).Message);
    }

    [Fact]
    public void ARow_StaysAsItWas_WhenTheCursorGoesOn()
    {
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Apply(new Endless().Data);
        using var cursor = output.GetCursor(["Features", "Score"]);
        Assert.True(cursor.MoveNext());
        var first = cursor.Current;
        float score = first.GetValue<float>("Score");
        for (int i = 0; i < 600; i++)
            Assert.True(cursor.MoveNext());

        Assert.Equal((1f, score), (first.GetValue<float[]>("Features")[0], first.GetValue<float>("Score")));
        Assert.Equal((double)score, first.GetValue<double>("Score"));
        Assert.False(first.TryGetValue<string>("Score", out _));
        Assert.Contains("'Score' holds", Assert.Throws<InvalidCastException>(() => first.GetValue<string>("Score")).Message);
        Assert.Throws<KeyNotFoundException>(() => first.GetValue<float>("Nothing"));
    }

    [Fact]
    public void LargeRows_AreTakenFewAtATime()
    {
        const int Size = 1 << 14;
        var one = Made.Table(("Features", FieldType.Vector<float>(Size), new[] { new float[Size] }), ("Amount", FieldType.Scalar<float>(), new[] { 1f }));
        var source = new Endless(Size);
        using var cursor = ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short).Fit(one).Apply(source.Data).GetCursor(["Score"]);
        Assert.True(cursor.MoveNext());
        Assert.InRange(source.Taken, 2, 4);
    }

    [Fact]
    public void NumbersTooLargeToComputeWith_GiveNoAnswer()
    {
        var learner = ILearner.NeuralNetwork("Left", () => new ChurnNet(4), options: Short);
        IDataHandle Rows(params float[] ages) => Made.Table(
            ("Features", FieldType.Scalar<float>(), ages), ("Left", FieldType.Scalar<bool>(), ages.Select(a => a > 0).ToArray()));
        using var cursor = learner.Fit(Rows(1, -1)).Apply(Rows(1, 2, float.MaxValue, 3)).GetCursor(["Score", "PredictedLabel"]);
        Assert.True(cursor.MoveNext());
        Assert.True(cursor.MoveNext());
        for (int i = 0; i < 2; i++)
        {
            string message = Assert.Throws<InvalidOperationException>(() => cursor.MoveNext()).Message;
            Assert.Contains("gives no number for row 3", message);
            Assert.Contains("normalize", message);
        }
    }

    [Fact]
    public void ABadRow_FailsAfterTheRowsBeforeIt()
    {
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Apply(new Endless(badRow: 300).Data);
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
        float[] scores = Made.Scores(model.Apply(data));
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
        string[] Predict((IModel Seeing, IModel Reading) m) => [Made.Bits(m.Seeing.Apply(photos)), Made.Bits(m.Reading.Apply(reviews))];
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
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        Assert.Contains("'Features' has NaN in row 1", Assert.Throws<InvalidOperationException>(
            () => model.PredictOne(("Features", new[] { 1, float.NaN, 2 }))).Message);
    }
}
