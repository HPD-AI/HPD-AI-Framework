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
        var values = new List<Dictionary<string, object>>();
        var inputs = new List<float[][]>();
        try
        {
            int numbers = 0;
            while (!_ended && inputs.Count < MostRows && numbers < MostNumbers)
            {
                if (!source.MoveNext())
                {
                    _ended = true;
                    break;
                }
                var row = source.Current;
                var input = transform.Signature.Read(row, ++_read);
                values.Add(Copy(row));
                inputs.Add(input);
                numbers += input.Sum(i => i.Length);
            }
        }
        catch (Exception error) when (inputs.Count > 0)
        {
            // The rows before it come out first, as if they had been read one by one.
            _error = ExceptionDispatchInfo.Capture(error);
        }

        foreach (var (row, score) in values.Zip(transform.Predict(inputs)))
        {
            AddAnswer(row, score);
            _ready.Enqueue(new DictionaryRow(schema, row));
        }
    }

    private Dictionary<string, object> Copy(IRow row)
    {
        var values = new Dictionary<string, object>();
        foreach (string column in columns)
            if (row.TryGetValue<object>(column, out var value))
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
