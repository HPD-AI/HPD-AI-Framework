namespace HPD.ML.Runtime.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>A folder of saved models, deleted after the test.</summary>
public abstract class ModelFiles : IDisposable
{
    protected string Folder { get; } = Directory.CreateTempSubdirectory("hpd-ml-runtime").FullName;

    public void Dispose() => Directory.Delete(Folder, recursive: true);

    /// <summary>A model of price = slope × size, so that an answer says which model gave it.</summary>
    protected string Priced(float slope, string name = "model", ZipSerializer? serializer = null, ITransform? first = null)
    {
        var data = InMemoryDataHandle.FromColumns(
            ("Size", Enumerable.Range(0, 20).Select(i => (float)i).ToArray()),
            ("Price", Enumerable.Range(0, 20).Select(i => slope * i).ToArray()));
        ILearner learner = ITransform.Concatenate("Features", "Size") | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = 0 });
        if (first is not null)
            learner = first | learner;
        return Saved(learner.Fit(data), name, serializer);
    }

    protected string Saved(IModel model, string name, ZipSerializer? serializer = null)
    {
        string path = Path.Combine(Folder, name + ".zip");
        model.Save(path, serializer);
        return path;
    }

    protected static IDataHandle Sizes(params float[] sizes) => InMemoryDataHandle.FromColumns(("Size", sizes));

    protected static float[] Scores(ModelAnswer answer) => Column<float>(answer.Rows, "Score");

    protected static T[] Column<T>(IDataHandle rows, string name)
    {
        var values = new List<T>();
        using var cursor = rows.GetCursor([name]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(name));
        return [.. values];
    }
}

/// <summary>A step that waits until it is let go, so that a test can act while a call is being answered.</summary>
internal sealed class Gate : ITransform, IRequiresColumns
{
    public static readonly ManualResetEventSlim Open = new(initialState: true);
    public static readonly SemaphoreSlim Entered = new(0);

    /// <summary>Makes the next rows wait, and forgets those that arrived at an earlier closing and were not waited for.</summary>
    public static void Close()
    {
        while (Entered.Wait(0))
        {
        }

        Open.Reset();
    }

    public IEnumerable<ColumnRequirement> RequiredColumns => [];
    public TransformProperties Properties => new() { PreservesRowCount = true };
    public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;

    public IDataHandle Apply(IDataHandle input)
    {
        if (!Open.IsSet)
        {
            Entered.Release();
            if (!Open.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("The test did not open the gate.");
        }

        return input;
    }

    public static ZipSerializer Serializer()
    {
        var serializer = new ZipSerializer();
        serializer.RegisterTransformCodec(new Codec());
        return serializer;
    }

    private sealed class Codec : IModelCodec<Gate>
    {
        public string TypeId => "test.gate";
        public int Version => 1;
        public void Write(Gate value, ModelWriter writer) { }
        public Gate Read(ModelReader reader) => new();
    }
}
