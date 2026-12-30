namespace HPD.ML.NeuralNetworks;

using System.Numerics;

/// <summary>How a gradient changes a weight. Write your own by overriding <see cref="Next"/>.</summary>
/// <remarks>
/// Keep what changes from update to update in <see cref="Memory"/>, not in fields: only that is saved in a checkpoint.
/// </remarks>
public abstract class Optimizer
{
    private readonly Dictionary<Weight, Memory> _memory = [];

    /// <summary>
    /// Whether an update changes only the rows of a table that the batch used, so that a step costs as much with a table
    /// of a million rows as with a small one. It is off unless you say so, and <b>the results are not the same</b>.
    /// </summary>
    /// <remarks>
    /// It works on every weight that the loss reads only as the table of <see cref="Tensor.Take"/>, as an
    /// <see cref="Embedding"/> does. A weight that is also read in another way is changed as a whole. A row is used when
    /// the batch looks it up, even if its gradient is 0. A row that is not used is not touched at all: neither its
    /// numbers nor what is remembered about it change, so <see cref="Adam"/> does not carry it on in its earlier
    /// direction, does not let its sizes fade, and takes no weight decay from it. <see cref="Memory.Count"/> stays one
    /// count for the whole weight, and counts every update.
    /// <para>
    /// <see cref="Next"/> then gets the used rows alone, as a table of them, and so do its memory and the gradients. One
    /// row may be there several times. So it must treat each row by itself.
    /// </para>
    /// </remarks>
    public bool OnlyUsedRows { get; init; }

    /// <summary>What a checkpoint says about it.</summary>
    internal string Description => OnlyUsedRows ? Named + " on used rows only" : Named;

    /// <summary>Its class, and for <see cref="Adam"/> also its settings.</summary>
    private protected virtual string Named => GetType().FullName!;

    /// <summary>Whether <see cref="Next"/> can work on the used rows of this table alone.</summary>
    private protected virtual bool TakesRows(Weight weight) => true;

    /// <summary>Whether <see cref="Muon"/> works on this weight: a matrix or the filters of a layer that multiplies.</summary>
    private protected static bool Multiplies(Weight weight)
        => Decays(weight) && weight.Leaf!.Sizes.Length is 2 or 4 && !weight.LookedUp;

    private static bool Decays(Weight weight) => weight.Start == Start.Random && weight.Leaf!.Sizes.Length >= 2;

    /// <summary>The ordinary loop says how many updates the run has.</summary>
    internal virtual void Plan(long steps) { }

    /// <summary>The rate at an update, or null if that cannot be said.</summary>
    internal virtual Tensor? RateAt(Tensor count) => null;

    /// <summary>Changes every weight that has a gradient. The rest of the step sees the new weights.</summary>
    /// <remarks>
    /// If a gradient holds a number that is not finite, the step is not applied: when it is done, the weights, states and
    /// memory are what they were before it. After 10 such steps in a row, <see cref="Step.Run(Values[])"/> throws.
    /// <para>
    /// With <see cref="OnlyUsedRows"/> and <paramref name="apply"/>, what waits for a table is the used rows of every
    /// batch, so it grows until the update is made.
    /// </para>
    /// </remarks>
    /// <param name="gradients">What <see cref="Gradients.Of(Tensor)"/> gave.</param>
    /// <param name="clipTotal">
    /// If the size of all gradients together, the square root of the sum of all their squares, is above this, they are
    /// all made smaller by one factor, so that it is this.
    /// </param>
    /// <param name="apply">
    /// Leave it out to change the weights now. To make one update out of several batches, give a single number that is
    /// not 0 at the last of them: until then the gradients are added up in the memory, and the weights stay.
    /// </param>
    /// <param name="rows">
    /// With <paramref name="apply"/>, how many rows the loss is the average of. So a smaller last batch counts for less,
    /// and the update is that of one batch with all the rows.
    /// </param>
    public void Update(Gradients gradients, float? clipTotal = null, Tensor? apply = null, int rows = 1)
    {
        if (clipTotal is { } limit && !(limit > 0 && float.IsFinite(limit)))
            throw new ArgumentOutOfRangeException(nameof(clipTotal), limit, "The limit for all gradients together must be above 0.");
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        if (apply is not null && apply.Length != 1)
            throw new ArgumentException($"apply says with one number whether to change the weights now, not with {apply}.");
        var recording = Recording.NeedOutsideLoop("Update");
        if (!recording.Training)
            throw new InvalidOperationException(
                "Update cannot be used in a step that was made with training: false. Leave that out of the step that trains.");

        // Rows are only for a weight that nothing has changed yet in this step, so that one write of rows says it all.
        bool Unchanged(Stored stored) => !recording.Now.TryGetValue(stored, out var now) || now == stored.Leaf;
        var found = gradients.As(weight
            => OnlyUsedRows && gradients.HasRows(weight) && TakesRows(weight) && Unchanged(weight)
               && (!_memory.TryGetValue(weight, out var memory) || memory.Lasting.All(Unchanged)));

        var changes = new List<(Weight Weight, Gradient Gradient, Memory Memory)>();
        foreach (var (weight, gradient) in found)
        {
            if (!_memory.TryGetValue(weight, out var memory))
            {
                _memory[weight] = memory = new(weight);
                weight.Run?.Adopt(weight, memory, Description);
            }
            changes.Add((weight, gradient, memory));
        }

        // Also the check for numbers that are not finite: with one anywhere, this is not finite.
        // Of gradients that are only added up, several devices need not add up their parts for it.
        var given = apply is null
            ? Gradients.SquareSum(changes.Select(c => c.Gradient))
            : Gradients.Sum(changes.Select(c => c.Gradient));
        var used = given;
        if (apply is not null)
        {
            Tensor now = Tensor.Where(apply * apply, 1f, 0f);
            apply = now;
            for (int i = 0; i < changes.Count; i++)
            {
                var (weight, gradient, memory) = changes[i];
                memory.AddsUp(byRows: gradient.Lines is not null);
                var count = memory.Rows + (float)rows;
                if (gradient.Lines is null)
                {
                    var sum = memory.Sum + gradient.Numbers * rows;
                    changes[i] = (weight, new(sum / count), memory);
                    memory.Sum = Tensor.Where(now, 0f, sum);
                }
                else
                {
                    var all = memory.Wait(recording, gradient.Lines, gradient.Numbers * gradient.First! * rows, now);
                    changes[i] = (weight, all with { Numbers = all.Numbers / count }, memory);
                }
                memory.Rows = Tensor.Where(now, 0f, count);
            }
            used = Gradients.SquareSum(changes.Select(c => c.Gradient));
        }
        List<(Weight, Tensor)> taken = [.. changes.Where(c => c.Gradient.Lines is null).Select(c => (c.Weight, c.Gradient.Numbers))];

        if (clipTotal is { } most)
        {
            var factor = Gradients.FactorFor(used, most);
            for (int i = 0; i < changes.Count; i++)
                changes[i] = changes[i] with { Gradient = changes[i].Gradient with { Numbers = changes[i].Gradient.Numbers * factor } };
        }

        var written = new List<Stored>();
        Tensor? rate = null;
        foreach (var (weight, gradient, memory) in changes)
        {
            memory.CountUp();
            rate ??= RateAt(memory.Count);
            var all = recording.Read(weight);
            if (gradient.Lines is { } lines)
            {
                var before = Tensor.Take(all, lines);
                var next = memory.OnRows(lines, () => Next(before, gradient.Numbers, memory), out var remembered);
                if (!next.Sizes.SequenceEqual(before.Sizes))
                    throw new InvalidOperationException($"Next got a weight of {before}, and must give the same shape, not {next}.");
                WriteRows(recording, weight, apply is null ? next : Tensor.Where(apply, next, before), gradient);
                foreach (var (state, numbers) in remembered)
                    WriteRows(recording, state, numbers, gradient);
            }
            else
            {
                var next = Next(all, gradient.Numbers, memory);
                recording.Write(weight, apply is null ? next : Tensor.Where(apply, next, all));
            }
            written.Add(weight);
            written.AddRange(memory.Lasting);
        }
        recording.Updates.Add(new(written, given, used, apply, gradients.Loss, rate, taken));
    }

    /// <summary>
    /// Writes some rows of a table. The step changes only those in the held value. The whole table with them in it is
    /// only computed if something in the step reads it afterwards.
    /// </summary>
    private static void WriteRows(Recording recording, Stored stored, Tensor numbers, Gradient rows)
    {
        var before = recording.Read(stored);
        int lines = before.Sizes[0], width = before.Sizes[1];
        var written = new Tensor(Op.AddAt, [lines, 1], [rows.First!, rows.Lines!]);
        var placed = new Tensor(Op.AddAt, [lines, width], [numbers * rows.First!, rows.Lines!]);
        var all = Tensor.Where(written, placed, before);
        recording.Write(stored, all);
        recording.ByRows[stored] = (all, numbers, rows.Lines!);
    }

    /// <summary>The new numbers of a weight.</summary>
    protected abstract Tensor Next(Tensor weight, Tensor gradient, Memory memory);

    /// <summary>What the optimizer remembers about one weight, by name. It starts at 0 and has the shape of the weight.</summary>
    public sealed class Memory
    {
        private readonly Weight _weight;
        private readonly Dictionary<string, State> _states = [];
        private readonly State _count = new() { IsMemory = true };
        private bool? _byRows; // how gradients are added up, once they are
        private Tensor? _lines; // while Next works on rows, which they are
        private readonly Dictionary<string, Tensor> _newRows = []; // and what it has set

        // The gradient rows of the batches of an update that is not made yet. A row may be in it several times.
        private readonly List<float> _waitingLines = [], _waitingNumbers = [];

        // Names of its own, which the gradients of several batches are added up under.
        private const string Own = "hpd:";
        private const string LinesWaiting = Own + "lines", NumbersWaiting = Own + "numbers";

        internal Memory(Weight weight) => _weight = weight;

        /// <summary>Whether weight decay works on this weight: a table of numbers that started random.</summary>
        internal bool Decays => Optimizer.Decays(_weight);

        /// <summary>Whether <see cref="Muon"/> works on this weight: a matrix or the filters of a layer that multiplies.</summary>
        internal bool Multiplies => Optimizer.Multiplies(_weight);

        /// <summary>What an update changes, so that a step that is not applied leaves it. Not the added up gradients.</summary>
        internal IEnumerable<Stored> Lasting
            => _states.Where(s => !s.Key.StartsWith(Own, StringComparison.Ordinal)).Select(s => s.Value).Append(_count);

        internal Tensor Sum
        {
            get => Adding.Of(_weight.Leaf!.Sizes);
            set => Adding.Set(value);
        }

        internal Tensor Rows
        {
            get => Get(Own + "rows").Of();
            set => Get(Own + "rows").Set(value);
        }

        /// <summary>What was last set under this name, or 0. The name must not be empty.</summary>
        public Tensor this[string name]
        {
            get
            {
                var all = Shaped(Named(name)).Of(_weight.Leaf!.Sizes);
                return _lines is null ? all : _newRows.GetValueOrDefault(name) ?? Tensor.Take(all, _lines);
            }
            set
            {
                var state = Shaped(Named(name));
                state.Of(_weight.Leaf!.Sizes); // settles the shape, so that setting another is an error
                if (_lines is null)
                    state.Set(value);
                else if (value.Sizes.SequenceEqual([_lines.Length, _weight.Leaf.Sizes[1]]))
                    _newRows[name] = value;
                else
                    throw new InvalidOperationException(
                        $"'{name}' holds rows of [{_lines.Length}, {_weight.Leaf.Sizes[1]}] here, and cannot be set to {value}. Keep the shape the same.");
            }
        }

        /// <summary>Runs Next on some rows: what it reads and sets by name are those rows alone.</summary>
        internal Tensor OnRows(Tensor lines, Func<Tensor> next, out List<(Stored State, Tensor Rows)> set)
        {
            _lines = lines;
            try
            {
                var result = next();
                set = [.. _newRows.Select(n => ((Stored)Get(n.Key), n.Value))];
                return result;
            }
            finally
            {
                _lines = null;
                _newRows.Clear();
            }
        }

        internal void AddsUp(bool byRows)
        {
            if ((_byRows ??= byRows) != byRows)
                throw new InvalidOperationException(
                    "With OnlyUsedRows, the gradients of several batches of one weight were added up as rows in one place, and as " +
                    "a whole in another. Read the weight in the same way in all of them, or give each step an optimizer of its own.");
        }

        /// <summary>
        /// Keeps the rows of this batch beside those of earlier batches of the same update, and gives all of them, with
        /// those of one line added up.
        /// </summary>
        internal Gradient Wait(Recording recording, Tensor lines, Tensor numbers, Tensor apply)
        {
            // Rounded up, so that not every number of rows makes a new step.
            int room = RoomFor(WaitingRows), width = numbers.Sizes[1];
            var earlierLines = room == 0 ? null : new Tensor(Op.Input, [room]);
            var earlierNumbers = room == 0 ? null : new Tensor(Op.Input, [room, width]);
            recording.Waiting.Add(new(this, room, earlierLines, earlierNumbers, lines, numbers, apply));
            return room == 0
                ? Gradient.OfRows(lines, numbers)
                : Gradient.OfRows(Tensor.Concat(0, earlierLines!, lines), Tensor.Concat(0, earlierNumbers!, numbers));
        }

        internal int WaitingRows => _waitingLines.Count;

        internal static int RoomFor(int rows) => rows == 0 ? 0 : checked((int)BitOperations.RoundUpToPowerOf2((uint)rows));

        /// <summary>The rows that wait, filled up with rows of zeros for the last line, which adds nothing to it.</summary>
        internal void Waiting(float[] lines, float[] numbers)
        {
            _waitingLines.CopyTo(lines);
            lines.AsSpan(_waitingLines.Count).Fill(_waitingLines[^1]);
            _waitingNumbers.CopyTo(numbers);
            numbers.AsSpan(_waitingNumbers.Count).Clear();
        }

        /// <summary>After a run: the rows of its batch wait too, or none do any more.</summary>
        internal void Ran(bool applied, float[] lines, float[] numbers)
        {
            if (applied)
            {
                _waitingLines.Clear();
                _waitingNumbers.Clear();
            }
            else
            {
                _waitingLines.AddRange(lines);
                _waitingNumbers.AddRange(numbers);
            }
        }

        /// <summary>1 at the first update, then 2, and so on.</summary>
        public Tensor Count => _count.Of();

        private static string Named(string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            if (name.StartsWith(Own, StringComparison.Ordinal))
                throw new ArgumentException($"Names that start with '{Own}' are taken by the library. Choose another than '{name}'.");
            return name;
        }

        internal void CountUp() => _count.Set(_count.Of() + 1f);

        /// <summary>What a checkpoint keeps: every name with its numbers, and the count without a name.</summary>
        internal List<Saved> Save()
        {
            List<Saved> saved =
            [
                .. _states.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => (s.Key, State: s.Value))
                    .Append((Key: null!, State: _count))
                    .Where(s => s.State.Data is not null)
                    .Select(s => new Saved(s.Key ?? "", s.State.Leaf!.Sizes, s.State.Data!))
            ];
            if (WaitingRows > 0)
            {
                saved.Add(new(LinesWaiting, [WaitingRows], [.. _waitingLines]));
                saved.Add(new(NumbersWaiting, [WaitingRows, _waitingNumbers.Count / WaitingRows], [.. _waitingNumbers]));
            }
            return saved;
        }

        internal void Restore(string name, int[] shape, float[] data)
        {
            if (name is LinesWaiting or NumbersWaiting)
            {
                var waiting = name == LinesWaiting ? _waitingLines : _waitingNumbers;
                waiting.Clear();
                waiting.AddRange(data);
            }
            else
                (name.Length == 0 ? _count : Get(name)).Load(name, shape, data);
        }

        // The added up gradients, which the devices that share the rows may each keep a part of until they are used.
        private State Adding
        {
            get
            {
                var state = Shaped(Own + "sum");
                state.Home = state.Home with { Summed = true };
                return state;
            }
        }

        // What has a number for each number of the weight, and so is shared among devices as the weight is.
        private State Shaped(string name)
        {
            var state = Get(name);
            state.Home = _weight.Home;
            return state;
        }

        private State Get(string name)
        {
            if (!_states.TryGetValue(name, out var state))
                _states[name] = state = new() { IsMemory = true };
            return state;
        }
    }
}
