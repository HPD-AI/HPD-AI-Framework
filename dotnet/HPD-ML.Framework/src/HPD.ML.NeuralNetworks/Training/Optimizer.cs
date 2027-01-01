namespace HPD.ML.NeuralNetworks;

using System.ComponentModel;
using System.Globalization;
using System.Numerics;

/// <summary>How a gradient changes a weight. Write your own by overriding <see cref="Next(Tensor, Tensor, Memory)"/>.</summary>
/// <remarks>
/// <para>
/// Write it as a <c>partial</c> class with its settings after the name, as in
/// <c>partial class Mine(Rate rate, float keep) : Optimizer(rate)</c>: the build records them, so that a checkpoint is
/// not gone on from with other settings.
/// </para>
/// <para>Keep what changes from update to update in <see cref="Memory"/>, not in fields: only that is saved in a checkpoint.</para>
/// <para>To change different parts of a network in different ways, or some not at all, use <see cref="For"/>.</para>
/// </remarks>
public abstract class Optimizer
{
    // In the order of first use, which is the order they are added up in.
    private OrderedDictionary<Weight, Memory> _memory = [];

    private readonly Rate _rate;
    private readonly Optimizer[] _inside;
    private long _steps; // of the run, from the ordinary loop

    /// <summary>The rate and the optimizers inside this one.</summary>
    /// <param name="rate">The size of the steps. <see cref="Next(Tensor, Tensor, Memory)"/> gets it as <see cref="Memory.Rate"/>.</param>
    /// <param name="inside">
    /// The optimizers that this one hands weights on to, with <see cref="Next(Optimizer, Tensor, Tensor, Memory)"/>.
    /// </param>
    protected Optimizer(Rate rate, params Optimizer[] inside)
    {
        ArgumentNullException.ThrowIfNull(rate);
        ArgumentNullException.ThrowIfNull(inside);
        foreach (var optimizer in inside)
        {
            ArgumentNullException.ThrowIfNull(optimizer, nameof(inside));
            OptimizerRules.CheckInside(optimizer);
        }
        (_rate, _inside) = (rate, [.. inside]);
    }

    /// <summary>The optimizers that were given to the constructor.</summary>
    protected IReadOnlyList<Optimizer> Inside => _inside;

    /// <summary>The rate as it was given, without the number of steps of a run.</summary>
    internal Rate Given => _rate;

    private Rate Now => _steps == 0 ? _rate : _rate.Over(_steps);

    /// <summary>
    /// Different optimizers, or none, for different parts of networks of one class:
    /// <code>
    /// var optimizer = Optimizer.For&lt;Net&gt;(otherwise: new Muon(0.02f), (use, net) =>
    /// {
    ///     use.With(new Adam(0.2f), net.Embedding, net.Head);
    ///     use.Frozen(net.Encoder);
    /// });
    /// </code>
    /// It is one optimizer: one call of <see cref="Update"/> changes all weights, its clipTotal is the size of all
    /// gradients of the weights that are not frozen together, and apply and the skipping of an update with numbers that
    /// are not finite work for all at once. A frozen weight is left out of all of it, and nothing is remembered about
    /// it. States, such as the averages of <see cref="BatchNorm"/>, are not weights and change all the same.
    /// <see cref="Gradients.ClipTotal"/>, which you call before, knows nothing of the rules and counts frozen weights too.
    /// </summary>
    /// <remarks>
    /// What the rules name is looked up when it meets a network, with <see cref="Of"/>. The ordinary loop does that
    /// itself: give <c>() => Optimizer.For&lt;Net&gt;(...)</c> as <see cref="NetworkOptions.Optimizer"/>. A rule names layers,
    /// each with all its weights, or single weights. No weight may be named twice, so a rule for one weight does not
    /// go over a rule for its layer.
    /// </remarks>
    /// <param name="otherwise">The optimizer of every weight that no rule names.</param>
    /// <param name="use">Says which parts have another. It gets the network.</param>
    /// <param name="onlyUsedRows">
    /// <see cref="OnlyUsedRows"/> for all of them. It is said here and not on the optimizers of the rules.
    /// </param>
    public static Optimizer For<TNet>(Optimizer otherwise, Action<OptimizerRules, TNet> use, bool onlyUsedRows = false)
        where TNet : Module
    {
        ArgumentNullException.ThrowIfNull(otherwise);
        ArgumentNullException.ThrowIfNull(use);
        OptimizerRules.CheckInside(otherwise);
        return new UnboundOptimizer<TNet>(otherwise, use) { OnlyUsedRows = onlyUsedRows };
    }

    /// <summary>
    /// This optimizer for the weights of this network. For one made with <see cref="For"/>, the rules are looked up in
    /// the network and checked, and what comes back is what to call <see cref="Update"/> on; the same network gives the
    /// same optimizer, with what it remembers, every time. Any other optimizer works on every weight, and gives itself.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The rules are for another class of network, one of them matches no weight, or a weight is named twice.
    /// </exception>
    public Optimizer Of(Module network)
    {
        ArgumentNullException.ThrowIfNull(network);
        return Bind(network);
    }

    /// <summary>Which optimizer it is and its settings; of one bound to a network, which weight has which.</summary>
    public override string ToString() => Description;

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
    /// <see cref="Next(Tensor, Tensor, Memory)"/> then gets the used rows alone, as a table of them, and so do its memory and the gradients. One
    /// row may be there several times. So it must treat each row by itself.
    /// </para>
    /// </remarks>
    public bool OnlyUsedRows { get; init; }

    /// <summary>What a checkpoint says about it.</summary>
    internal string Description => OnlyUsedRows ? Named + " on used rows only" : Named;

    /// <summary>What a checkpoint says about it at one weight that it changes.</summary>
    internal virtual string DescriptionOf(Weight weight) => Description;

    private protected virtual Optimizer Bind(Module network) => this;

    /// <summary>Throws for one whose rules have not met a network.</summary>
    internal virtual void NeedBound() { }

    /// <summary>Whether <see cref="Update"/> changes this weight, or leaves it as it is. Throws if it knows nothing of it.</summary>
    internal virtual bool Trains(Weight weight) => true;

    internal virtual bool CanTakeRows(Weight weight) => TakesRows(weight) && _inside.All(i => i.CanTakeRows(weight));

    /// <summary>Its class, its rate, its settings and the optimizers inside it.</summary>
    private protected virtual string Named
    {
        get
        {
            var type = GetType();
            string name = type.Assembly == typeof(Optimizer).Assembly ? type.Name : type.ToString();
            return $"{name} with rate {Now}{RecordedSettings}{string.Concat(_inside.Select(i => $", inside it ({i.Description})"))}";
        }
    }

    /// <summary>
    /// The settings, as a checkpoint records them. The build writes this for a partial class, from the parameters after
    /// its name: do not write it yourself.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected virtual string RecordedSettings => "";

    /// <summary>One setting of <see cref="RecordedSettings"/>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static string Recorded(string name, object? value)
        => string.Create(CultureInfo.InvariantCulture, $", {name} {(value is string text ? $"\"{text}\"" : value ?? "none")}");

    /// <summary>
    /// Whether, with <see cref="OnlyUsedRows"/>, <see cref="Next(Tensor, Tensor, Memory)"/> can work on the used rows of
    /// this table alone. Say false where it needs all of it together. The optimizers inside this one are asked too.
    /// </summary>
    protected virtual bool TakesRows(Weight weight) => true;

    /// <summary>Whether this is a matrix, or the filters, of a layer that multiplies by them: what <see cref="Muon"/> works on.</summary>
    protected static bool Multiplies(Weight weight)
        => Decays(weight) && weight.Leaf!.Sizes.Length is 2 or 4 && !weight.LookedUp;

    private static bool Decays(Weight weight) => weight.Declared.Varies && weight.Leaf!.Sizes.Length >= 2;

    /// <summary>The ordinary loop says how many updates the run has.</summary>
    internal void Plan(long steps)
    {
        _steps = steps;
        _ = Now; // so that a schedule that does not fit the run is refused before it starts
        foreach (var optimizer in _inside)
            optimizer.Plan(steps);
    }

    /// <summary>The rate at an update.</summary>
    internal Tensor RateAt(Tensor count) => Now.At(count);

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
    /// not 0 at the last of them: until then the gradients are added up in the memory, and the weights stay. An optimizer
    /// has one such update in the making, also when several steps share it, and takes it in one call of a step.
    /// </param>
    /// <param name="rows">
    /// With <paramref name="apply"/>, how many rows the loss is the average of. The update is that of one batch with all
    /// the rows of all the batches, whose loss is the average over them: each gradient counts by the rows of its batch, and
    /// what is added up is divided by all the rows. A weight that only some of the batches use counts with a gradient of 0
    /// for the rows of the others, and is changed with the rest, also if the last batch does not use it. A weight that none
    /// of them uses is not changed, and nothing that is remembered about it.
    /// </param>
    public void Update(Gradients gradients, float? clipTotal = null, Tensor? apply = null, int rows = 1)
    {
        NeedBound();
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
        if (apply is not null && recording.Updates.Any(u => u.By == this && u.Apply is not null))
            throw new InvalidOperationException(
                "An optimizer that adds up batches takes all gradients of a step in one call of Update, with apply once: " +
                "weights that another call changes would count the rows of the step twice. Add up the losses, or give each " +
                "call an optimizer of its own.");
        // Frozen weights are left out before anything of theirs is computed or remembered.
        var trained = gradients.ByWeight.Keys.Where(Trains).ToHashSet();
        if (trained.Count == 0)
            throw new InvalidOperationException(
                "Every weight that the loss changes with is frozen, so this Update would change nothing. Leave the Update out, " +
                "or freeze less.");
        var found = gradients.As(weight
                => trained.Contains(weight) && OnlyUsedRows && gradients.HasRows(weight) && TakesRows(weight) && Unchanged(weight)
                   && (!_memory.TryGetValue(weight, out var memory) || memory.Lasting.All(Unchanged)))
            .Where(p => trained.Contains(p.Key)).ToDictionary();

        // Due: for a weight that this batch does not use, 1 when it is changed all the same, and else 0.
        var changes = new List<(Weight Weight, Gradient Gradient, Memory Memory, Tensor? Due)>();
        foreach (var (weight, gradient) in found)
            changes.Add((weight, gradient, Remember(weight), null));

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
            // Said first, so that also a weight that gets its numbers in this step is among those that add up.
            foreach (var (_, gradient, memory, _) in changes)
                memory.AddsUp(byRows: gradient.Lines is not null);
            // The rows of the batches so far: the same for every weight that adds up, save one that is new.
            Tensor before = 0f;
            foreach (var memory in Adding)
                before = Tensor.Where(memory.Rows > before, memory.Rows, before);
            var count = before + (float)rows;
            var absent = Adding.Where(m => !found.ContainsKey(m.Weight)).ToArray();

            for (int i = 0; i < changes.Count; i++)
            {
                var (weight, gradient, memory, due) = changes[i];
                if (gradient.Lines is null)
                {
                    var sum = memory.Sum + gradient.Numbers * rows;
                    changes[i] = (weight, new(sum / count), memory, due);
                    memory.Sum = Tensor.Where(now, 0f, sum);
                    memory.Used = Tensor.Where(now, 0f, 1f);
                }
                else
                {
                    var all = memory.Wait(recording, gradient.Lines, gradient.Numbers * gradient.First! * rows, now);
                    changes[i] = (weight, all with { Numbers = all.Numbers / count }, memory, due);
                }
                memory.Rows = Tensor.Where(now, 0f, count);
            }
            // What earlier batches added up for weights that this one does not use.
            foreach (var memory in absent)
            {
                memory.Rows = Tensor.Where(now, 0f, count);
                if (memory.ByRows)
                {
                    if (memory.WaitForMore(recording, now) is { } waiting)
                        changes.Add((memory.Weight, waiting with { Numbers = waiting.Numbers / count }, memory, now));
                }
                else
                {
                    var (sum, had) = (memory.Sum, memory.Used);
                    changes.Add((memory.Weight, new(sum / count), memory, now * had));
                    memory.Sum = Tensor.Where(now, 0f, sum);
                    memory.Used = Tensor.Where(now, 0f, had);
                }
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
        var late = new List<(List<Stored> Written, Tensor Due)>();
        Tensor? rate = null;
        foreach (var (weight, gradient, memory, due) in changes)
        {
            memory.CountUp();
            rate ??= RateAt(memory.Count);
            var all = recording.Read(weight);
            if (gradient.Lines is { } lines)
            {
                var before = Tensor.Take(all, lines);
                var next = memory.OnRows(lines, () => NewWeight(before, gradient.Numbers, memory), out var remembered);
                if (!next.Sizes.SequenceEqual(before.Sizes))
                    throw new InvalidOperationException($"Next got a weight of {before}, and must give the same shape, not {next}.");
                WriteRows(recording, weight, apply is null ? next : Tensor.Where(apply, next, before), gradient);
                foreach (var (state, numbers) in remembered)
                    WriteRows(recording, state, numbers, gradient);
            }
            else
            {
                var next = NewWeight(all, gradient.Numbers, memory);
                recording.Write(weight, apply is null ? next : Tensor.Where(apply, next, all));
            }
            if (due is null)
            {
                written.Add(weight);
                written.AddRange(memory.Lasting);
            }
            else
                late.Add(([weight, .. memory.Lasting], due));
        }
        recording.Updates.Add(new(this, written, late, given, used, apply, gradients.Loss, rate, taken));
    }

    /// <summary>What it remembers, in the order in which it added to it.</summary>
    internal IEnumerable<(Weight Weight, Memory Memory)> Remembered => _memory.Select(m => (m.Key, m.Value));

    /// <summary>How often what it remembers has been loaded anew: a step that adds up batches is then made again.</summary>
    internal int Loads { get; private set; }

    /// <summary>
    /// Remembers exactly this, in this order. What it remembers about other weights becomes 0, as before their first
    /// update, in the same arrays, which recorded steps hold.
    /// </summary>
    internal void Load(IReadOnlyList<(Weight Weight, List<Saved> Saved)> saved)
    {
        foreach (var memory in _memory.Values)
            memory.Reset();
        OrderedDictionary<Weight, Memory> ordered = [];
        foreach (var (weight, numbers) in saved)
        {
            var memory = Remember(weight);
            foreach (var one in numbers)
                memory.Restore(one.Name, one.Shape, one.Data);
            ordered.Add(weight, memory);
        }
        foreach (var (weight, memory) in _memory)
            ordered.TryAdd(weight, memory);
        _memory = ordered;
        Loads++;
    }

    private Memory Remember(Weight weight)
    {
        if (!_memory.TryGetValue(weight, out var memory))
        {
            _memory[weight] = memory = new(weight);
            // A checkpoint also says which weights were added up together, and those come back together.
            foreach (var other in weight.Run?.Adopt(weight, memory, this) ?? [])
                Remember(other);
        }
        return memory;
    }

    /// <summary>What is remembered about the weights whose gradients are added up, and that can still be changed.</summary>
    private IEnumerable<Memory> Adding
        => _memory.Values.Where(m => m.AddsUpBatches && m.Weight.Leaf is not null && m.Weight.Small is null);

    /// <summary>
    /// For how many weights gradients are added up. A step that does so is made again when this changes: it has to change
    /// every one of them when it makes the update.
    /// </summary>
    internal int AddingWeights => Adding.Count();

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

    /// <summary>
    /// The new numbers that an optimizer inside this one gives a weight, at its own rate. It shares the memory of the
    /// weight with this one, so hand a weight on as a whole, or remember under other names than it does.
    /// </summary>
    /// <param name="inner">One of the optimizers that were given to the constructor.</param>
    /// <param name="weight">The numbers of the weight.</param>
    /// <param name="gradient">Their gradient, which you may have changed.</param>
    /// <param name="memory">What is remembered about the weight.</param>
    protected Tensor Next(Optimizer inner, Tensor weight, Tensor gradient, Memory memory)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(memory);
        if (!_inside.Contains(inner))
            throw new ArgumentException(
                "This optimizer is not one inside that one. Give it to the base constructor, as in ': Optimizer(rate, inner)', " +
                "so that it is planned and recorded with it.", nameof(inner));
        return inner.NewWeight(weight, gradient, memory);
    }

    // Next, with the rate of this optimizer in the memory.
    private Tensor NewWeight(Tensor weight, Tensor gradient, Memory memory)
    {
        var outer = memory.By;
        memory.By = this;
        try
        {
            return Next(weight, gradient, memory);
        }
        finally
        {
            memory.By = outer;
        }
    }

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
        private const string LinesWaiting = Own + "lines", NumbersWaiting = Own + "numbers", SumName = Own + "sum",
            RowsName = Own + "rows", UsedName = Own + "used", ByRowsName = Own + "by rows";

        internal Memory(Weight weight) => _weight = weight;

        internal Weight Weight => _weight;

        // Whose Next is running.
        internal Optimizer? By { get; set; }

        /// <summary>The rate of this update: that of the optimizer whose Next is running, at <see cref="Count"/>.</summary>
        public Tensor Rate => (By ?? throw new InvalidOperationException("The rate can only be read inside Next.")).RateAt(Count);

        /// <summary>Whether gradients of this weight have been added up, as rows or as a whole.</summary>
        internal bool AddsUpBatches => _byRows is not null;

        internal bool ByRows => _byRows == true;

        /// <summary>1 while a batch of the update that is not made yet has used the weight. Not kept for rows.</summary>
        internal Tensor Used
        {
            get => Get(UsedName).Of();
            set => Get(UsedName).Set(value);
        }

        /// <summary>
        /// Whether weight decay works on this weight: a matrix or table that the layer said starts with numbers that
        /// differ, whatever <see cref="Stored.Start"/> says now.
        /// </summary>
        public bool Decays => Optimizer.Decays(_weight);

        /// <summary>Whether <see cref="Muon"/> works on this weight: a matrix or the filters of a layer that multiplies.</summary>
        public bool Multiplies => Optimizer.Multiplies(_weight);

        /// <summary>What an update changes, so that a step that is not applied leaves it. Not the added up gradients.</summary>
        internal IEnumerable<Stored> Lasting
            => _states.Where(s => !s.Key.StartsWith(Own, StringComparison.Ordinal)).Select(s => s.Value).Append(_count);

        internal Tensor Sum
        {
            get => Added.Of(_weight.Leaf!.Sizes);
            set => Added.Set(value);
        }

        internal Tensor Rows
        {
            get => Get(RowsName).Of();
            set => Get(RowsName).Set(value);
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

        /// <summary>
        /// The rows that wait, for a batch that does not use the weight, added up; null if none wait. The step is noted
        /// all the same, so that it is made again once some do.
        /// </summary>
        internal Gradient? WaitForMore(Recording recording, Tensor apply)
        {
            int room = RoomFor(WaitingRows), width = _weight.Leaf!.Sizes[1];
            var lines = room == 0 ? null : new Tensor(Op.Input, [room]);
            var numbers = room == 0 ? null : new Tensor(Op.Input, [room, width]);
            recording.Waiting.Add(new(this, room, lines, numbers, null, null, apply));
            return room == 0 ? null : Gradient.OfRows(lines!, numbers!);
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
        internal void Ran(bool applied, float[]? lines, float[]? numbers)
        {
            if (applied)
            {
                _waitingLines.Clear();
                _waitingNumbers.Clear();
            }
            else if (lines is not null)
            {
                _waitingLines.AddRange(lines);
                _waitingNumbers.AddRange(numbers!);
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
            // That gradients are added up as rows also when none wait.
            if (ByRows)
                saved.Add(new(ByRowsName, [0], []));
            if (WaitingRows > 0)
            {
                saved.Add(new(LinesWaiting, [WaitingRows], [.. _waitingLines]));
                saved.Add(new(NumbersWaiting, [WaitingRows, _waitingNumbers.Count / WaitingRows], [.. _waitingNumbers]));
            }
            return saved;
        }

        /// <summary>
        /// Throws <see cref="InvalidDataException"/> unless these can be what is remembered about a weight of this shape.
        /// </summary>
        internal static void Check(IReadOnlyList<Saved> saved, int[] weight)
        {
            InvalidDataException Wrong(Saved one) => new(
                $"'{one.Name}' is saved as {Tensor.Describe(one.Shape)} with {one.Data.Length} numbers, which does not fit " +
                $"a weight of {Tensor.Describe(weight)}.");

            foreach (var one in saved)
            {
                bool fits = one.Name switch
                {
                    ByRowsName => one.Data.Length == 0,
                    LinesWaiting => one.Shape.Length == 1 && one.Data.Length == one.Shape[0],
                    NumbersWaiting => weight.Length == 2 && one.Shape.Length == 2 && one.Shape[1] == weight[1]
                        && one.Data.Length == Tensor.Count(one.Shape)
                        && saved.Any(s => s.Name == LinesWaiting && s.Data.Length == one.Shape[0]),
                    "" or RowsName or UsedName => one.Data.Length == 1 && one.Shape.Length == 0,
                    _ => one.Shape.SequenceEqual(weight) && one.Data.Length == Tensor.Count(weight)
                };
                if (!fits)
                    throw Wrong(one);
            }
        }

        /// <summary>Back to before the first update, in the same arrays.</summary>
        internal void Reset()
        {
            foreach (var state in _states.Values.Append(_count))
                if (state.HasNumbers)
                    state.Restore(new float[state.Leaf!.Length]);
            _waitingLines.Clear();
            _waitingNumbers.Clear();
            _byRows = null;
        }

        internal void Restore(string name, int[] shape, float[] data)
        {
            if (name == ByRowsName)
                _byRows = true;
            else if (name is LinesWaiting or NumbersWaiting)
            {
                var waiting = name == LinesWaiting ? _waitingLines : _waitingNumbers;
                waiting.Clear();
                waiting.AddRange(data);
                _byRows = true;
            }
            else
            {
                if (name == SumName)
                    _byRows = false;
                (name.Length == 0 ? _count : Get(name)).Load(name, shape, data);
            }
        }

        // The added up gradients, which the devices that share the rows may each keep a part of until they are used.
        private State Added
        {
            get
            {
                var state = Shaped(SumName);
                state.Summed = true;
                return state;
            }
        }

        // What has a number for each number of the weight, and so is shared among devices as the weight is.
        private State Shaped(string name)
        {
            var state = Get(name);
            state.Follows = _weight;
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
