namespace HPD.ML.Core;

using System.Buffers;
using System.Buffers.Binary;
using HPD.ML.Abstractions;

/// <summary>
/// Gives rows to one operation of a model as they arrive, keeping what its stateful steps have seen. One push after
/// another: it is not for several threads at once. <see cref="Save"/> and <see cref="Restore"/> keep it between runs
/// of a program, for the same model.
/// </summary>
public sealed class ModelSession
{
    private readonly IModel _model;
    private readonly IReadOnlyList<ITransform> _steps;
    private byte[]?[] _states;

    internal ModelSession(IModel model, string operation)
    {
        var asked = model.Contract?.Find(operation) ?? throw new ArgumentException(
            $"The model has no operation '{operation}'.", nameof(operation));
        if (!asked.Stateful)
            throw new ArgumentException(
                $"'{operation}' keeps nothing from row to row, so it needs no session. Use Invoke.", nameof(operation));

        _model = model;
        _steps = [.. ContractBuilder.Steps(model.Transform)];
        if (_steps.FirstOrDefault(s => s.Properties.IsStateful && s is not IScanning) is { } step)
            throw new NotSupportedException($"{step.GetType().Name} keeps state that cannot be kept between calls.");
        Operation = operation;
        _states = new byte[]?[_steps.Count];
    }

    public string Operation { get; }

    /// <summary>How many rows the session has seen.</summary>
    public long Rows { get; private set; }

    /// <summary>
    /// Takes new rows, in their order, and gives what the operation gives after them, which the caller disposes. If it
    /// fails, the session is as it was before.
    /// </summary>
    public Table Push(IDataHandle rows, Dictionary<string, object>? settings = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var (asked, values) = InvokeExtensions.Checked(_model, Operation, rows.Schema, settings);
        var states = (byte[]?[])_states.Clone();
        var data = rows;
        long total = -1;
        var answered = new List<Table>();       // what the stateful steps gave, which the steps after them read
        try
        {
            for (int i = 0; i < _steps.Count; i++)
            {
                var step = _steps[i];
                if (Operation != ModelContract.Predict)
                {
                    if (step is IProvidesOperations provider && provider.OperationNames.Contains(Operation))
                    {
                        var sessions = provider as IProvidesSessions ?? throw new NotSupportedException(
                            $"'{Operation}' cannot be given its rows as they arrive.");
                        var (_, last, count) = Scan(sessions.Scanning(Operation, values), ref states[i], data, keep: false, ct);
                        total = Rows + count;
                        using (last)
                        {
                            var answer = sessions.Answer(Operation, last, total);
                            using var owned = answer as IDisposable;
                            var result = Read(answer, asked, ct);
                            (_states, Rows) = (states, total);
                            return result;
                        }
                    }

                    // A step whose columns are not there is for another question.
                    if (step is not IRequiresColumns needs
                        || !needs.RequiredColumns.All(c => data.Schema.Find(c.Name) is not null))
                        continue;
                }

                if (step is IScanning scanning && step.Properties.IsStateful)
                {
                    var (output, _, count) = Scan(scanning, ref states[i], data, keep: true, ct);
                    answered.Add(output!);
                    (data, total) = (output!, total < 0 ? Rows + count : total);
                }
                else
                {
                    data = step.Apply(data);
                }
            }

            if (Operation != ModelContract.Predict)
                throw new InvalidOperationException($"No step of the model answers '{Operation}'.");

            var given = Read(data, asked, ct);
            (_states, Rows) = (states, total < 0 ? Rows : total);
            return given;
        }
        finally
        {
            answered.ForEach(table => table.Dispose());
        }
    }

    /// <summary>Gives the rows to a step. The caller disposes the answers, or the answer to the last row.</summary>
    private static (Table? Output, ColumnBatch? Last, long Count) Scan(
        IScanning step, ref byte[]? saved, IDataHandle data, bool keep, CancellationToken ct)
    {
        var state = saved is null ? step.Start() : step.Resume(new ReadOnlySequence<byte>(saved));
        var answers = new List<ColumnBatch>();
        ColumnBatch? last = null;
        long count = 0;
        try
        {
            foreach (var batch in data.Batches(ct: ct))
                using (batch)
                {
                    if (batch.Rows == 0)
                        continue;
                    var answer = state.Push(batch);
                    count += batch.Rows;
                    if (keep)
                        answers.Add(answer);
                    else
                        using (answer)
                        {
                            last?.Dispose();
                            last = answer.Slice(answer.Rows - 1, 1);
                        }
                }

            var bytes = new ArrayBufferWriter<byte>();
            state.Save(bytes);
            saved = bytes.WrittenSpan.ToArray();
        }
        catch
        {
            answers.ForEach(b => b.Dispose());
            last?.Dispose();
            throw;
        }

        return (keep ? Table.From(step.GetOutputSchema(data.Schema), answers) : null, last, count);
    }

    /// <summary>The columns that the operation gives and no others, read now, so that the state is kept only if they can be.</summary>
    private static Table Read(IDataHandle data, ModelOperation asked, CancellationToken ct)
    {
        var names = asked.Outputs.Fields.Select(c => c.Name).Distinct().ToList();
        return data.ToTable(new() { Columns = names }, ct);
    }

    /// <summary>What <see cref="Restore"/> takes back.</summary>
    public byte[] Save()
    {
        var bytes = new ArrayBufferWriter<byte>();
        Number(bytes, Rows);
        Number(bytes, _states.Length);
        foreach (var state in _states)
        {
            Number(bytes, state?.Length ?? -1);
            if (state is not null)
                bytes.Write(state);
        }

        return bytes.WrittenSpan.ToArray();

        static void Number(ArrayBufferWriter<byte> to, long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(to.GetSpan(8), value);
            to.Advance(8);
        }
    }

    /// <exception cref="InvalidOperationException">The bytes are not a session of this model and operation.</exception>
    public void Restore(ReadOnlyMemory<byte> saved)
    {
        var from = new SequenceReader<byte>(new ReadOnlySequence<byte>(saved));
        var damaged = new InvalidOperationException("The saved session is damaged, or is one of another model.");
        if (!from.TryReadLittleEndian(out long rows) || !from.TryReadLittleEndian(out long count) || count != _states.Length)
            throw damaged;

        var states = new byte[]?[_states.Length];
        for (int i = 0; i < states.Length; i++)
        {
            if (!from.TryReadLittleEndian(out long length) || length > from.Remaining)
                throw damaged;
            if (length < 0)
                continue;
            states[i] = new byte[length];
            from.TryCopyTo(states[i]);
            from.Advance(length);
        }

        (_states, Rows) = (states, rows);
    }
}

public static class ModelSessionExtensions
{
    extension(IModel model)
    {
        /// <summary>
        /// A session with a stateful operation, such as a detector that sees readings one after another.
        /// </summary>
        /// <exception cref="ArgumentException">There is no such operation, or it keeps nothing.</exception>
        public ModelSession OpenSession(string operation = ModelContract.Predict) => new(model, operation);
    }
}
