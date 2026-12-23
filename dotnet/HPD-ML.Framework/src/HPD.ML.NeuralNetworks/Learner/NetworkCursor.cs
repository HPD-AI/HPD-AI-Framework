namespace HPD.ML.NeuralNetworks;

using System.Runtime.ExceptionServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Reads some rows ahead, predicts them together, and gives them one by one in their own order.</summary>
internal sealed class NetworkCursor(NetworkTransform transform, ISchema schema, string[] columns, IRowCursor source) : IRowCursor
{
    private const int MostRows = 256;
    private const int MostNumbers = 1 << 16; // only a few large photos are in memory at once

    private readonly Queue<IRow> _ready = new();
    private IRow? _current;
    private long _read;
    private bool _ended;
    private ExceptionDispatchInfo? _error;

    public IRow Current => _current ?? throw new InvalidOperationException("Call MoveNext first.");

    public bool MoveNext()
    {
        if (_ready.Count == 0)
            ReadAhead();
        return _ready.TryDequeue(out _current);
    }

    public void Dispose() => source.Dispose();

    private void ReadAhead()
    {
        _error?.Throw();
        long before = _read;
        var values = new List<Dictionary<string, object>>();
        var kept = new List<object[]>();
        try
        {
            int numbers = 0;
            bool late = false;
            // At least as many photos as can be read at once.
            while (!_ended && kept.Count < MostRows && (numbers < MostNumbers || (late && kept.Count < Cores.Count)))
            {
                if (!source.MoveNext())
                {
                    _ended = true;
                    break;
                }
                var row = source.Current;
                var input = transform.Signature.Keep(row, new(++_read), check: false);
                values.Add(Copy(row));
                kept.Add(input);
                for (int f = 0; f < input.Length; f++)
                {
                    late |= input[f] is not float[];
                    numbers += (input[f] as float[])?.Length ?? Tensor.Count(transform.Signature.Features[f].Shape);
                }
            }
        }
        catch (Exception error)
        {
            // The rows before it come out first, as if they had been read one by one.
            _error = ExceptionDispatchInfo.Capture(error);
        }

        var inputs = Read(kept, before);
        for (int at = 0, count; at < inputs.Length; at += count)
        {
            // Only a few large photos go through the network at once, because it needs far more memory than they do.
            int numbers = 0;
            for (count = 0; at + count < inputs.Length && numbers < MostNumbers; count++)
                numbers += inputs[at + count].Sum(i => i.Length);
            if (!Predict(values, inputs, at, count, before))
                break;
        }
        if (_ready.Count == 0)
            _error?.Throw();
    }

    /// <summary>The numbers of the rows, up to the first that cannot be read.</summary>
    private float[][][] Read(List<object[]> kept, long before)
    {
        var inputs = new float[kept.Count][][];
        float[][] Row(int i) => [.. kept[i].Select((k, f) => k as float[] ?? transform.Signature.Read(k, f, new(before + i + 1)))];
        if (kept.All(row => row.All(k => k is float[])))
            for (int i = 0; i < inputs.Length; i++)
                inputs[i] = Row(i);
        else if (Cores.ForEach(inputs.Length, i => inputs[i] = Row(i)) is { } failed)
        {
            _error = ExceptionDispatchInfo.Capture(failed.Error);
            return inputs[..failed.At];
        }
        return inputs;
    }

    /// <returns>False if the network gave no number for a row, after which nothing more comes out.</returns>
    private bool Predict(List<Dictionary<string, object>> values, float[][][] inputs, int at, int count, long before)
    {
        foreach (var (i, score) in transform.Predict(inputs[at..(at + count)]).Index())
        {
            if (!score.All(float.IsFinite))
            {
                _error = ExceptionDispatchInfo.Capture(new InvalidOperationException(
                    $"The network gives no number for {new RowPlace(before + at + i + 1)}, but {score.First(s => !float.IsFinite(s))}. " +
                    "Its values are probably far larger than those it was trained on. Check the row, or normalize the columns before training."));
                return false;
            }
            AddAnswer(values[at + i], score);
            _ready.Enqueue(new DictionaryRow(schema, values[at + i]));
        }
        return true;
    }

    private Dictionary<string, object> Copy(IRow row)
    {
        var values = new Dictionary<string, object>();
        foreach (string column in columns)
            if (row.TryGetValue<LateValue>(column, out var late))
                values[column] = late; // whoever asks for the photo reads it again, so that many rows need little memory
            else if (row.TryGetValue<object>(column, out var value))
                values[column] = value;
        return values;
    }

    private void AddAnswer(Dictionary<string, object> row, float[] score)
    {
        row["Score"] = transform.Signature.Outputs == 1 ? score[0] : score;
        switch (transform.Signature.Answer)
        {
            case Answer.YesNo:
                row["Probability"] = 1 / (1 + MathF.Exp(-score[0]));
                row["PredictedLabel"] = score[0] > 0;
                break;
            case Answer.Class:
                row["PredictedLabel"] = score.IndexOf(score.Max());
                break;
        }
    }
}
