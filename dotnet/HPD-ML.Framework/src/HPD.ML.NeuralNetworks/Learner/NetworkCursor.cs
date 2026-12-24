namespace HPD.ML.NeuralNetworks;

using System.Runtime.ExceptionServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Reads some rows ahead, predicts them together, and gives them one by one in their own order.</summary>
internal sealed class NetworkCursor(NetworkTransform transform, ISchema schema, string[] columns, IRowCursor source) : IRowCursor
{
    private const int RowsAtOnce = 256;      // that go through the network together
    private const int MostRows = 2048;       // that are read ahead, for several cores
    private const int MostNumbers = 1 << 16; // only a few large photos are in memory at once

    // The rows that are predicted, and which of them comes next.
    private readonly List<IRow> _rows = [];
    private Dictionary<string, Array> _answers = [];
    private int _next, _ready;
    private IRow? _current;
    private long _read;
    private bool _ended;
    private ExceptionDispatchInfo? _error;

    public IRow Current => _current ?? throw new InvalidOperationException("Call MoveNext first.");

    public bool MoveNext()
    {
        if (_next == _ready)
            ReadAhead();
        _current = _next < _ready ? new PredictedRow(schema, _rows[_next], _answers, _next++) : null;
        return _current is not null;
    }

    public void Dispose() => source.Dispose();

    private void ReadAhead()
    {
        _error?.Throw();
        long before = _read;
        // At most a quarter more than were asked for, because some only want a few.
        int most = (int)Math.Clamp(_read / 4, RowsAtOnce, MostRows);
        _rows.Clear();
        (_next, _ready) = (0, 0);
        var kept = new List<object[]>();
        bool late = false;
        try
        {
            int numbers = 0;
            // At least as many photos as can be read at once.
            while (!_ended && kept.Count < most && (numbers < MostNumbers || (late && kept.Count < Cores.Count)))
            {
                if (!source.MoveNext())
                {
                    _ended = true;
                    break;
                }
                var row = source.Current;
                var input = transform.Signature.Keep(row, new(++_read), check: false);
                _rows.Add(Copy(row));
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

        var inputs = Read(kept, late, before);
        Predict(inputs, before);
        if (_ready == 0)
            _error?.Throw();
    }

    private void Predict(float[][][] inputs, long before)
    {
        // Only a few large photos go through the network at once, because it needs far more memory than they do.
        var parts = new List<ArraySegment<float[][]>>();
        int all = 0;
        for (int at = 0, count; at < inputs.Length; at += count)
        {
            int numbers = 0;
            for (count = 0; at + count < inputs.Length && count < RowsAtOnce && numbers < MostNumbers; count++)
                foreach (float[] input in inputs[at + count])
                    numbers += input.Length;
            parts.Add(new(inputs, at, count));
            all += numbers;
        }

        int outputs = transform.Signature.Outputs;
        var scores = new float[inputs.Length * outputs];
        void Do(int part) => transform.Predict(parts[part]).CopyTo(scores, parts[part].Offset * outputs);
        if (parts.Count > 1 && all < 2 * MostNumbers)
        {
            if (Cores.ForEach(parts.Count, Do) is { } failed)
                ExceptionDispatchInfo.Throw(failed.Error);
        }
        else
            for (int part = 0; part < parts.Count; part++)
                Do(part);

        _ready = inputs.Length;
        if (Feature.FirstMissing(scores) is >= 0 and var wrong)
        {
            // Nothing more comes out after the rows before it.
            _ready = wrong / outputs;
            _error = ExceptionDispatchInfo.Capture(new InvalidOperationException(
                $"The network gives no number for {new RowPlace(before + _ready + 1)}, but {scores[wrong]}. " +
                "Its values are probably far larger than those it was trained on. Check the row, or normalize the columns before training."));
        }
        _answers = Answers(scores, outputs);
    }

    /// <summary>The numbers of the rows, up to the first that cannot be read.</summary>
    private float[][][] Read(List<object[]> kept, bool late, long before)
    {
        var inputs = new float[kept.Count][][];
        if (!late)
            for (int i = 0; i < inputs.Length; i++)
                inputs[i] = Row(i);
        else if (Cores.ForEach(inputs.Length, i => inputs[i] = Row(i)) is { } failed)
        {
            _error = ExceptionDispatchInfo.Capture(failed.Error);
            return inputs[..failed.At];
        }
        return inputs;

        float[][] Row(int i)
        {
            var row = new float[kept[i].Length][];
            for (int f = 0; f < row.Length; f++)
                row[f] = kept[i][f] as float[] ?? transform.Signature.Read(kept[i][f], f, new(before + i + 1));
            return row;
        }
    }

    /// <summary>The row as it is now, because a cursor may use its row again for the next one.</summary>
    private IRow Copy(IRow row)
    {
        if (row is PredictedRow || ColumnsRow.Stays(row))
            return row; // these never change
        var values = new Dictionary<string, object>();
        foreach (string column in columns)
            if (row.TryGetValue<LateValue>(column, out var late))
                values[column] = late; // whoever asks for the photo reads it again, so that many rows need little memory
            else if (row.TryGetValue<object>(column, out var value))
                values[column] = value;
        return new DictionaryRow(schema, values);
    }

    /// <summary>The columns that the model adds, for some rows.</summary>
    private Dictionary<string, Array> Answers(float[] scores, int outputs)
    {
        var lists = outputs == 1 ? [] : new float[scores.Length / outputs][];
        for (int i = 0; i < lists.Length; i++)
            lists[i] = scores[(i * outputs)..((i + 1) * outputs)];
        var answers = new Dictionary<string, Array> { ["Score"] = outputs == 1 ? scores : lists };
        switch (transform.Signature.Answer)
        {
            case Answer.YesNo:
                answers["Probability"] = Array.ConvertAll(scores, s => 1 / (1 + MathF.Exp(-s)));
                answers["PredictedLabel"] = Array.ConvertAll(scores, s => s > 0);
                break;
            case Answer.Class:
                answers["PredictedLabel"] = Array.ConvertAll(lists, s => (uint)s.IndexOf(s.Max()));
                break;
        }
        return answers;
    }
}
