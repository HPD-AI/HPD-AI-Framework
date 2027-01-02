# HPD-ML-NeuralNetworks

Your own neural networks, as an ordinary step of an HPD ML pipeline.

A neural network learns from examples. You show it rows with the right answer, such as customers of whom you know whether they left,
and it changes its own numbers, the *weights*, until its answers come close. Then you ask it about new rows.

```bash
dotnet add package HPD-ML-NeuralNetworks
dotnet add package HPD-ML-DataSources        # reads files
dotnet add package HPD-ML-Transforms         # prepares columns
dotnet add package HPD-ML-Serialization-Zip  # saves models
```

You need the .NET 10 SDK or later. There is nothing else to install or to set up.

**For now this package is for small tables.** It computes on all cores of the processor, but not yet on a graphics card. That comes later, and
your networks will not have to change for it. See [what it cannot do yet](#what-it-cannot-do-yet).

## The ordinary way

Say that `customers.csv` starts like this:

```text
Age,City,Left
42,Paris,true
31,Rome,false
```

First the network. A layer turns the numbers of a row into other numbers, and `|` means "then":

```csharp
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.NeuralNetworks;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;
using static HPD.ML.NeuralNetworks.Tensor;

public partial class ChurnNet : Module
{
    readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => x | hidden | Relu | output;
}
```

- What the network computes is written in `Compute`. It is called through `Forward`, which the library has.
- `Dense(16)` gives 16 new numbers per row, each a weighted sum of all numbers that come in.
- `Relu` replaces everything below 0 by 0. Without such a step in between, several layers can do no more than one.
- The last layer gives one number, because there is one question: did this customer leave?
- The class is `partial`, so that the build can find its layers and write the code that saves them.
- You never say how many numbers come in. That follows from the data.

Then the pipeline:

```csharp
var data = IDataHandle.LoadCsv("customers.csv");
var (train, check) = data.Split(0.2, seed: 1);

var model = (ILearner.MinMaxNormalize("Age")
    | ILearner.OneHotEncode("City")
    | ITransform.Concatenate("Features", "Age", "City")
    | ILearner.NeuralNetwork("Left", () => new ChurnNet()))
    .Fit(train, validation: check);

var answer = model.PredictOne(("Age", 42f), ("City", "Paris"));  // one row, asked column by column
Console.WriteLine($"Leaves: {answer.Get<bool>("PredictedLabel")}, how likely: {answer.Get<float>("Probability"):P0}");
```

- `MinMaxNormalize` brings `Age` to between 0 and 1. A network starts with small random weights and changes them in small steps, so it
  learns well from numbers near 1 and badly from numbers like 45,000. Use `MinMaxNormalize` or `MeanVarianceNormalize` on every column of
  numbers. If you forget it, training tells you about values above 1,000, but 80 beside 0.5 is not good either.
- `Split` keeps a fifth of the rows apart. The network does not learn from them. They show whether it also does well on rows it has
  not seen. Training stops when that no longer gets better, and the best weights are kept.
- Always write `() => new ChurnNet()`. Every fit needs a new network, or it would remember what it learned before.

### What the label decides

| The label is | End the network with | You get |
| --- | --- | --- |
| `bool` | `Dense(1)` | `Score`, `Probability`, `PredictedLabel` |
| whole numbers from 0, and you say `classes: 5` | `Dense(5)` | `Score` (how likely each class is), `PredictedLabel` |
| any other number | `Dense(1)` | `Score` |
| vector of 3 floats | `Dense(3)` | `Score` (3 numbers) |

End the network with the plain `Dense`:

- For yes/no and for classes, do not add `Sigmoid` or `Softmax`. They turn scores into probabilities, and that is done for you.
- For amounts, do not add `Relu` or anything else that cannot go below 0. Learn a price in euros as it is: the average and the spread of
  the prices are learned from the training rows, and the network works in between, where 0 is the average price. `Score` is in euros again.

An `int` without `classes` is an amount, also if it is only ever 0 or 1. Use a `bool` for yes/no.

### Settings of the training

```csharp
var options = new NetworkOptions { Epochs = 100, Rate = 0.005f, Seed = 1 };
var priced = ILearner.NeuralNetwork("Price", () => new ChurnNet(), options: options);
```

An *epoch* goes through all rows once. The *rate* (learning rate) is the size of the steps: too large and training breaks down, too
small and it takes long. The same `Seed` and data give the same model. On a GPU with the PJRT engine that costs some speed,
and `Repeatable = false` gives it up: see that package.

### The recipe

Larger networks usually train better with a rate that grows at first and falls later, with a little *weight decay*, and with a
limit on how much one update may change:

```csharp
var recipe = new NetworkOptions
{
    Optimizer = () => new Adam(Rate.Cosine(3e-3f, warmupSteps: 500), decay: 0.1f),
    ClipTotal = 1f,   // the size of all gradients together
    BatchParts = 4    // one update from 4 batches, for a batch that does not fit in memory
};
```

- A **rate** is a number, or `Rate.Constant`, `Rate.Cosine` or `Rate.Linear`, each with `warmupSteps`. Without a schedule, set
  `Rate = Rate.Cosine(0.01f)` and leave `Optimizer` out. A step is one update. In warmup, step t of w has the rate peak × t / w.
  After it, with p = (t − w) / (n − w) for n steps in all, cosine gives peak × (1 + cos πp) / 2 and linear gives peak × (1 − p).
  The last step and all after it have the rate 0. The ordinary loop knows n. It counts all `Epochs`, also those that early stopping
  leaves out.
- **`decay`** pulls weights towards 0 apart from the gradient (AdamW): each step also takes away rate × decay × weight. It works
  on weights with two or more dimensions that the layer declares with random [starting numbers](#starting-numbers), so not on
  biases and normalizations. `Adam` also takes `slow` (0.9) and `slowSize` (0.999), how much of the earlier direction and sizes
  it keeps, and `epsilon` (1e-8).
- **`ClipTotal`**: if the square root of the sum of all squared gradients is above it, all gradients are made smaller by one
  factor. `Gradients.Clip` cuts each number on its own, and stays.
- **`BatchParts`**: the gradients of so many batches are added up, weighted by their rows, and used once. `BatchSize = 8` with
  `BatchParts = 4` gives the weights of `BatchSize = 32`, within rounding (below 0.00001 in our tests), also with a short last
  batch. **Not so** with layers that see a batch as a whole: `BatchNorm` uses the average and spread of each part (and updates
  its running averages once per part), and `Dropout` drops other numbers than it would in one large batch. A `Loss` of your own
  must be an average over the rows. An epoch ends its last update, however few batches that has.

### Large tables

An `Embedding` has a row for every word, and an ordinary update changes all of them, also those that the batch did not look up.
With a large vocabulary, that is most of the time of a step. An optimizer can change the used rows only:

```csharp
var large = new NetworkOptions { Optimizer = () => new Adam(0.01f) { OnlyUsedRows = true } };
```

A step then costs about the same with a million rows as with twenty thousand. **The results are not the same**, so it is off
unless you say so.

- It works on every weight that the loss reads only by looking rows up, with `Embedding` or `Take`. A weight that is also
  read as a whole, such as a table that the last layer multiplies with again, is changed as a whole.
- A row is **used** when the batch looks it up, even if its gradient is 0. A text filled up with the word 0 uses row 0.
- A row that is **not used is left exactly as it is**, and so is what `Adam` remembers about it. It does not move on in its
  earlier direction, its remembered sizes do not fade, and it gets no weight decay. So a rare word is decayed less often than
  a common one. `Adam` counts updates for the whole table, not for each row.
- `ClipTotal`, `BatchParts` and checkpoints work with it. With `BatchParts`, the used rows of the batches are kept until the
  update, and the rows of any of them change.
- An optimizer of your own gets the used rows alone as its `weight`, `gradient` and `memory`. A row can be there more than
  once, so it must treat each row by itself, or say in `TakesRows` that it needs a table as a whole. The same holds for
  `Gradients.Each`.
- What still grows with the table: its memory, a checkpoint, saving, and keeping the best weights after an epoch.

### Muon

`Muon` moves a matrix of weights along its gradient with every direction in it given about the same size (Keller Jordan's method).
In our two tests it reached a lower held-out loss than `Adam` with weight decay, at the same number of steps:

```csharp
var withMuon = new NetworkOptions
{
    Optimizer = () => new Muon(Rate.Cosine(0.02f, warmupSteps: 100), decay: 0.1f,
        others: new Adam(Rate.Cosine(3e-3f, warmupSteps: 100), decay: 0.1f))
};
```

| Held-out loss, 5 seeds (mean ± standard deviation) | Adam | Muon |
|---|---|---|
| Characters of a 1 MB text, a transformer of 2 layers, 2,000 steps | 1.802 ± 0.019 | 1.713 ± 0.007 |
| The forest cover table (Covertype), 3 layers of 256, 5,000 steps | 0.319 ± 0.001 | 0.278 ± 0.002 |

- It works on the matrices of layers and on the filters of convolutions. Biases, normalizations and the tables of `Embedding`
  go to `others`: an `Adam` if left out, or any optimizer that was not made with `Optimizer.For`.
- Its rate is about how far a matrix moves in one step, whatever the size of its gradient. So it is chosen apart from Adam's.
  Try 0.01 to 0.03.
- **A step costs more.** It multiplies matrices more than ten times for each weight. For the table above, with batches of 128
  rows, a step took about 2.4 times as long as one of Adam on one CPU thread. Adam given four times the steps reached 0.287 there, still above Muon.
  For the text model a step took about 1.3 times as long.
- With `OnlyUsedRows`, set on `Muon` itself, the tables that `others` works on change in their used rows. A matrix that `Muon`
  works on is always changed as a whole.
- Not measured: filters of convolutions, other networks, other data, longer runs.

### Plain SGD

`Sgd` moves every weight against its gradient, with momentum if you give one:

```csharp
var withSgd = new NetworkOptions
{
    Optimizer = () => new Sgd(Rate.Cosine(0.1f, warmupSteps: 100), momentum: 0.9f, nesterov: true, decay: 1e-4f)
};
```

- With momentum, m = momentum × m + gradient is remembered for every weight, and the step is m, or gradient + momentum × m
  with `nesterov`. The weight becomes weight − rate × (step + decay × weight). Without momentum nothing is remembered.
- The rate is 0.01 if left out. It is not kept in m, as in PyTorch. Momentum is from 0 to below 1.
- `decay` means what it means in `Adam`: apart from the gradient, on the same weights. PyTorch's SGD adds it to the
  gradient instead and decays every weight, so with decay the two give other numbers; without it, the same.
- It also serves inside `Muon`: `new Muon(0.02f, others: new Sgd(0.1f, momentum: 0.9f))`.

### Different parts of a network

One optimizer can change parts of a network in different ways, and leave some as they are:

```csharp
public partial class Classifier : Module
{
    readonly Embedding words = new(10_000, 64);
    readonly Dense encoder = new(64), head = new(2);

    public Embedding Words => words;
    public Dense Encoder => encoder;
    public Dense Head => head;

    protected override Tensor Compute(Tensor x) => Mean(x | words, 1) | Flatten | encoder | Relu | head;
}
```

```csharp
var tuned = new NetworkOptions
{
    Optimizer = () => Optimizer.For<Classifier>(otherwise: new Muon(0.02f), (use, net) =>
    {
        use.With(new Adam(0.001f), net.Words, net.Head);
        use.Frozen(net.Encoder);
    })
};
```

- A rule names layers, each with all its weights, or single weights such as `net.Head.Bias`. A rule that matches no weight
  is an error, and so is a weight that two rules name: a rule for one weight does not go over a rule for its layer.
- The fit looks the rules up in its network. In your own loop, call `Update` on `optimizer.Of(network)`, which gives the same
  optimizer each time; without `Of` it is an error. `Console.WriteLine(optimizer.Of(network))` lists every weight with its
  optimizer.
- It is still one `Update`: `clipTotal` is the size of the gradients of all weights that are not frozen, together, and
  `apply` and the skipping of a bad update work for all at once. (`Gradients.ClipTotal` knows nothing of the rules.)
- A frozen weight is not changed and nothing is remembered about it. Running averages, as of `BatchNorm`, are not weights and
  still change.
- `OnlyUsedRows` is said once, as `Optimizer.For<...>(..., onlyUsedRows: true)`.
- Checkpoints record which optimizer each weight has, and other rules are another run.

### Starting numbers

A layer says what its weights are before any training, `new Weight(Start.Zeros)`, and you can choose another until a weight
has numbers:

```csharp
var classifier = new Classifier();
classifier.Head.Weights.Start = Start.Zeros;
classifier.Words.Table.Start = Start.TruncatedNormal(0.02f);
```

| `Start.` | |
|---|---|
| `Glorot` | Evenly spread, by inputs and outputs. The default |
| `He`, `LeCun` | Evenly spread with standard deviation √(2 / inputs) and √(1 / inputs) |
| `Uniform(limit)`, `Normal(std)`, `TruncatedNormal(std)` | The truncated one is cut at 2 and still has the standard deviation `std` |
| `Orthogonal(gain)` | Rows or columns at right angles |
| `Zeros`, `Ones`, `Constant(value)` | The default of a `State` is `Zeros` |
| `From(shape => numbers)` | Your own |

For a matrix, inputs and outputs are its two sizes, `[inputs, outputs]`. Filters are `[outputs, inputs, height, width]`.

Random numbers come from the seed and from the name of the weight in its network, not from the order in which weights are
made: a layer added to a network leaves the numbers of the others as they were, and a `Step` and a fit with the same seed
start a network alike. Two networks of one class in **one** step still differ. In **steps of their own** with the same seed
they start equal.

Weight decay and `Muon` follow what the **layer** declares, not what you chose: a matrix that you start at zeros still decays.

### Watching a run

`Progress` tells, at the end of each epoch, `Loss` and `ValidationLoss`. Every `ReportEverySteps` updates (100) it also tells, with
`Step` set, `StepLoss`, `GradientSize` (of all gradients together, before clipping), `Rate` and `RowsPerSecond`. `LossSpike` says
that a loss was far above the recent ones; nothing else happens then.

**A step whose gradients are not finite is not applied.** Weights, running averages and what the optimizer remembers stay as they
were, so the schedule does not move either. It is reported as `SkippedStep`, with how many there have been, and its loss is left
out of `Loss`. After 10 in a row the fit stops and says so. With `BatchParts`, a bad batch drops the whole update that it is part
of (the running averages of good batches in it stay).

### Stopping and going on

A long training can be stopped: the computer restarts, or you press Ctrl+C. Name a folder, and the run is saved as it goes:

```csharp
var saved = new NetworkOptions { Epochs = 200, Seed = 1, Checkpoints = new("runs/churn") { EveryMinutes = 5 } };
var resumable = (ILearner.MinMaxNormalize("Age")
    | ILearner.OneHotEncode("City")
    | ITransform.Concatenate("Features", "Age", "City")
    | ILearner.NeuralNetwork("Left", () => new ChurnNet(), options: saved))
    .Fit(train);
```

Run the same program again and it goes on from the last checkpoint. It ends with the same weights, to the last bit, as a run
that was never stopped, on the same machine. A finished run gives its model again without training. To train again, delete the
folder or name another one. Each run needs a folder of its own.

- A checkpoint is from one run. Another network, other settings, columns, batch size, `BatchParts`, `ClipTotal`, rate, optimizer,
  seed, `from:` model, training rows or validation rows are an error that says what changed. With a rate that falls, more `Epochs`
  are another run too, because every step would have had another rate. Without a `Seed`, the run goes on with the one it
  started with.
- You may ask for more `Epochs`, and it trains the further ones. A run that stopped early stays stopped. Fewer epochs than were
  already trained are an error.
- **Not checked:** the code of your network (beyond the names and sizes of its weights), the code of your own loop and of
  your own optimizer, and what an optimizer of your own does not get as a setting.
- Photos are read once more at the start, to recognize them.
- A checkpoint is written beside the old one and renamed into place, and the one before it is kept. A damaged checkpoint gives
  way to the one before.
- The progress events carry `Checkpoint`: the model that the run would give if it stopped there. It is the network alone,
  without the steps before it in a pipeline. After a restart, earlier epochs are not reported again.

With a loop of your own, checkpoints are written between epochs only. What a checkpoint holds is the network, what optimizers
keep in their `memory`, and the best weights. So:

- Loop with `foreach (var epoch in data.Epochs(n))`, once, and change weights only inside it.
- Train only the network you were given. A second network would not be saved, so it is refused.
- Give each weight one optimizer.
- A variable that your loop carries from one epoch to the next is not saved, and nothing notices. Compute it from
  `epoch.Number`. A rate that changes is a `Rate`: the optimizer's memory holds where it is.

### Several columns

Give `Compute` a parameter for each column. The parameter `photo` reads the column `Photo`:

```csharp
public partial class HouseNet : Module
{
    readonly Dense look = new(16), know = new(16), output = new(1);

    private Tensor Compute(Tensor photo, Tensor facts) => Look(photo | Flatten) + Know(facts) | Relu | output;
}
```

```csharp
var houses = ILearner.NeuralNetwork("Price", () => new HouseNet(), features: ["Photo", "Facts"]);
```

`Look(...)` is written by the build, for the layer in the field `look`. Use it where a network branches and `|` is not enough.

### Photos and texts

Each has a package of its own, with a complete example:

| | The step | The column that the network reads |
| --- | --- | --- |
| [HPD-ML-Images](https://www.nuget.org/packages/HPD-ML-Images) | `ITransform.LoadImage("File", width: 64, height: 64)` | Red, green and blue × height × width, for `Conv2D` |
| [HPD-ML-Text](https://www.nuget.org/packages/HPD-ML-Text) | `ILearner.Words("Review", max: 10_000)` | A list of the numbers of the words, for `Embedding` |

`RandomFlip` is a layer that mirrors half of the photos while the network trains, and does nothing when it predicts.

## A layer of your own

A layer is a `Module` too. Put numbers that training improves in a `Weight`. Put numbers that the layer keeps by itself, such as an
average, in a `State`. The parameters after the class name are its settings:

```csharp
public partial class Residual(int size) : Module
{
    readonly Dense inner = new(size), back = new(size);
    readonly Weight amount = new(Start.Zeros);

    protected override Tensor Compute(Tensor x) => x + (x | inner | Relu | back) * amount.Of(size);
}

public partial class DeepNet(int size, int depth) : Module
{
    readonly Dense start = new(size), output = new(1);
    readonly Residual[] middle = [.. Enumerable.Range(0, depth).Select(_ => new Residual(size))];

    protected override Tensor Compute(Tensor x)
    {
        x |= start;
        foreach (var layer in middle) x |= layer;
        return x | output;
    }
}
```

`amount.Of(size)` says how many numbers there are. Layers and weights are found in fields and properties, in arrays, lists and
dictionaries of them, and in base classes.

You write `Compute`, and a layer is called with `Forward`, as in `inner.Forward(x)`, or with `|`. `Forward` notes which layer, and which
call of it, computes each value, so that the layers can still be told apart in the recorded computation. So do not declare a `Forward`
of your own, and do not call the `Compute` of another layer: the build reports both. A layer with more inputs declares a `Compute` with
them, such as `private Tensor Compute(Tensor x, Tensor mask)`, and the build writes the `Forward` for it.

## An operation of your own

When the built-in operations cannot say what you mean, write one. You give what it takes and gives, its C#, and its
gradient; it then works in a network like a built-in one.

```csharp
public static partial class MyOperations
{
    /// <summary>The product of each row of a with the same row of b.</summary>
    [Operation("rk, rk -> r", Adds = "k")]
    public static partial Tensor RowDot(Tensor a, Tensor b);

    static void RowDotCpu(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> result, int r, int k)
    {
        for (int row = 0; row < r; row++)
        {
            float sum = 0;
            for (int i = row * k; i < (row + 1) * k; i++)
                sum += a[i] * b[i];
            result[row] = sum;
        }
    }

    static (Tensor?, Tensor?) RowDotGradient(Tensor a, Tensor b, Tensor output, Tensor gradient)
        => (Tensor.Reshape(gradient, -1, 1) * b, Tensor.Reshape(gradient, -1, 1) * a);
}
```

```csharp
MyOperations.RowDotOperation.Check();   // the gradient, and what may be cut, tried on made-up numbers
var similarity = new Step(x => [MyOperations.RowDot(x[0], x[1])]);
```

- **The shape** has a letter for each axis. Axes with one letter have one size.
- **`Adds`** names axes along which parts of the work add up. An axis of the output needs no naming: cut there, the results
  lie side by side. This is what lets several devices, and several cores, share the work. `Check` tries it.
- **`...Cpu`** takes each input, the output, and an `int` for each axis whose size it wants. Rows may come in parts, so take
  sizes from these. It may run on several threads at once.
- **`...Gradient`** gives one gradient for each input, or `NoGradient = true` says that there is none.

The build checks that all of this fits together. Without the attribute, `new TensorOperation(...)` declares the same.

It runs on the built-in engine, and on XLA's plugin for the processor. **For an NVIDIA GPU**, give its code in CUDA too:
a `const string RowDotCuda` beside the method, and `Threads = "r"` in the attribute to say how many threads it starts.

```csharp
public static partial class MyGpuOperations
{
    [Operation("n -> n", NoGradient = true, Threads = "n")]
    public static partial Tensor Halved(Tensor x);

    static void HalvedCpu(ReadOnlySpan<float> x, Span<float> result)
    {
        for (int i = 0; i < x.Length; i++)
            result[i] = x[i] * 0.5f;
    }

    const string HalvedCuda = """
        extern "C" __global__ void kernel(const float* x, float* result, int n)
        {
            int i = blockIdx.x * blockDim.x + threadIdx.x;
            if (i < n)
                result[i] = x[i] * 0.5f;
        }
        """;

    const string HalvedMetal = """
        uint i = thread_position_in_grid.x;
        output[i] = input0[i] * 0.5f;
        """;
}
```

The kernel is named `kernel` and takes each input, the output, and an `int` for every axis of the shape, in the order in
which the shape first names them. NVIDIA's runtime compiler (NVRTC) compiles it when it first runs; `pip install jax[cuda12]`
brings it, or set `HPD_ML_NVRTC`. `Check` compares it with your C# when the installed engine runs on the GPU. It has been run on an NVIDIA T4.

**For a Mac's graphics processor**, give a `const string HalvedMetal` with the same `Threads`. It is the body of the kernel
alone, as MLX takes it: `input0`, `input1` and so on, `output`, and each axis as a constant of its name. It has been run on a Mac with Apple silicon. A step whose operation has no code for the GPU it runs on is refused.

**Or write no GPU code.** With `Gpu = true` your C# is translated into both when the program is built:

```csharp
public static partial class MyPlainOperations
{
    [Operation("n -> n", NoGradient = true, Gpu = true)]
    public static partial Tensor Clipped(Tensor x);

    static void ClippedCpu(ReadOnlySpan<float> x, Span<float> result)
    {
        for (int i = 0; i < result.Length; i++)
            result[i] = MathF.Max(-1f, MathF.Min(1f, x[i]));
    }
}
```

This is for work that one loop over the output does, each turn alone, since each turn becomes a thread:

- The body is local values, then one `for (int i = 0; i < ...; i++)`. It ends at the length of the output or of an input, a
  size, or a product of sizes.
- A turn writes only `result[i]`, and changes only values declared inside the loop.
- It uses `float`, `int` and `bool`, `if`, `for`, `continue`, `break` in an inner loop, and the usual methods of `MathF`.

Anything else does not build, and the message is on the line that has it. It is not for fast matrix work, which needs
tiles of memory that a plain loop says nothing about. A GPU does not check places: reading past the end of an input gives
a wrong number there, not an error, so run `Check` on your C# first.

## Another way to learn

The *loss* says how wrong an answer is. Training makes it smaller. Override `Loss` to count mistakes differently, or `TrainStep` to
change what happens with them:

```csharp
public partial class CarefulNet : Module
{
    readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => x | hidden | Relu | output;

    // Missing a customer who leaves is three times as bad as a false alarm.
    protected override Tensor Loss(Tensor predicted, Tensor target)
        => Mean((Softplus(predicted) - predicted * target) * (1f + target * 2f));

    protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        trainer.Update(Gradients.Of(loss).Clip(0.05f)); // no single batch may change much
        return loss;
    }
}
```

A *gradient* says for every weight which way makes the loss larger. An *optimizer* turns gradients into new weights. The ordinary one is
`Adam`. Your own takes one method, and gives its rate to `Optimizer`:

```csharp
public partial class Slowing(Rate rate, float slowing = 0.01f) : Optimizer(rate)
{
    // memory.Count is 1 at the first update, then 2, and so on. So the steps get smaller.
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        => weight - gradient * memory.Rate / (1f + memory.Count * slowing);
}
```

```csharp
var slowing = new NetworkOptions { Optimizer = () => new Slowing(Rate.Cosine(0.1f)) };
```

- `memory.Rate` is the rate of this update, so a schedule works as it does for `Adam`.
- The class is `partial`, and its settings are after its name. The build records them, so that a checkpoint is not gone on
  from with other settings. A setting is a number, text, true/false, an enum, a `Rate` or an optimizer.
- `memory["name"]` is what you remember about a weight. `memory.Decays` and `memory.Multiplies` say whether `Adam` would
  decay it and whether `Muon` would work on it.
- An optimizer around another one gives it to `Optimizer`, which plans and records it too, and hands weights on with `Next`.
  The two share the memory of a weight:

```csharp
public partial class Halved(Optimizer inner) : Optimizer(1, inner)
{
    // Its own rate, 1, is what progress reports; inner steps at its own.
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        => Next(Inside[0], weight, gradient * 0.5f, memory);
}
```

For classes, the target is not one number for each class but the number of the right class of each row: scores of
`[rows, classes]` and a target of `[rows]`. `Losses.Classes` takes that, in your own `Loss` and in your own step. It also
takes more places than rows, such as scores of `[rows, length, words]` with the next word numbers as `[rows, length]`,
and averages over the places. A class number of `-1` marks a place without an answer, such as the padding after a short
text: it adds nothing and is not counted; if no place has an answer, the loss is 0. No list of 1s and 0s is ever made,
so a loss over 50,000 words takes no memory for them. Class numbers travel as floats, which are exact up to 16,777,216
classes. Where the right answer is a share of each class instead (distillation, mixed classes), use
`Losses.Probabilities(predicted, shares)`, whose target has the shape of the prediction.

For amounts, a `Loss` of your own gets both the prediction and the target in the units of the label, such as euros. In a
`TrainStep`, both are scaled, so that 0 is the average, and `trainer.LossOf` turns them into euros for your `Loss`.

## Full control

A `Step` is something you do again and again. Inside it you write everything yourself:

```csharp
var network = new DeepNet(size: 8, depth: 2);
var rule = new Adam(0.01f);

var step = new Step(x =>
{
    Tensor rows = x[0], answers = x[1], strength = x[2];
    var predicted = rows | network;
    var loss = Losses.Amount(predicted, answers) + Mean(predicted * predicted) * strength;
    rule.Update(Gradients.Of(loss, network));
    return [loss];
});

Values rows = new([1, 2, 3, 4, 5, 6, 7, 8], 4, 2), answers = new([3, 7, 11, 15], 4, 1); // 4 rows of 2 numbers, and of 1
float strength = 0.1f;
for (int i = 0; i < 100; i++)
{
    float loss = step.Run(rows, answers, strength)[0];
    if (i % 20 == 0) Console.WriteLine($"{i}: {loss:F3}");
    strength *= 0.95f;
}
```

There are two kinds of values. Mixing them up is the most common mistake:

| | |
| --- | --- |
| `Tensor` | Inside a step or a network. It describes a computation and holds no numbers. `if` does not work on it. Use `Where` and `While`. |
| `Values` | Goes into `Run` and comes out. Real numbers, on which ordinary C# works. |

**The code in a step runs once.** It is recorded, and only the recording runs again. So a variable that changes later, like `strength`
here, has to go through `Run`. Read directly inside the step, it would stay 0.1 forever. The build warns about the usual form of this
mistake (`HPDNN006`): a loop that both runs the step and changes the variable. It does not look into other methods.

With `train:` your own loop takes the place of the ordinary one in a pipeline:

```csharp
var own = ILearner.NeuralNetwork("Left", () => new ChurnNet(), train: (net, table) =>
{
    var adam = new Adam();
    var learn = new Step(x =>
    {
        var loss = Losses.YesNo(x[0] | net, x[1]);
        adam.Update(Gradients.Of(loss));
        return [loss];
    });
    foreach (var epoch in table.Epochs(50))
        foreach (var batch in epoch.Batches(32))
            learn.Run(batch["Features"], batch.Target);
});
```

`Rate`, `ClipTotal` and `BatchParts` of the options belong to the ordinary loop. In yours:

```csharp
var scored = new ChurnNet();
var falling = new Adam(Rate.Cosine(0.01f, warmupSteps: 100, steps: 2000), decay: 0.1f);   // you give the number of steps
var learnInParts = new Step(x =>
{
    var loss = Losses.YesNo(x[0] | scored, x[1]);
    // Added up until x[2] is 1, and then used once. rows makes a short batch count for less.
    falling.Update(Gradients.Of(loss), clipTotal: 1, apply: x[2], rows: x[1].Shape[0]);
    return [loss];
});
// ... learnInParts.Run(batch["Features"], batch.Target, i % 4 == 3 ? 1f : 0f);
```

One update of `falling` is that of one batch with all the rows added up since the last: a weight that only some of the
batches used counts with a gradient of 0 for the others and is changed with the rest, and a weight that none of them used
stays. Steps that share an optimizer add up into the same update, and each takes all its gradients in one call of `Update`.

**A run that fails** (it throws) because of what it was given, such as a class number that is no class, changes no weight
and nothing that the optimizer remembers, so it can be run again. So does any failed run on the processor and MLX engines.
If the step writes into caches, as when text is read word by word, all its caches are emptied, and the text is read from
its start.

**On the PJRT engine, which GPUs use, a run that fails for another reason can lose the weights.** To train without room for
a second copy of every weight, state and what the optimizer remembers, it writes the new numbers over the old ones. If
the device fails while it does (or runs out of memory then, or the write of a table's rows fails), the error says that they
are lost, and reading, saving or training them throws from there on. Nothing is ever filled with zeros in their place.
Load them again from a file, with `TrainingState.Load` or `Module.Load`, or start again. If you would rather spend the
memory and have every failed run change nothing, say so to the step:

```csharp
var careful = new Step(x =>
{
    var loss = Losses.YesNo(x[0] | scored, x[1]);
    falling.Update(Gradients.Of(loss));
    return [loss];
}, keepOnFailure: true);
```

Weights that a placement keeps in the computer's memory are not written over, and neither are any in a step that calls an
operation of your own, which may refuse its numbers.

Steps that are not applied are left out here too, `learnInParts.Skipped` counts them, and after 10 updates in a row `Run` throws. Inside
a fit the progress events come as for the ordinary loop. Added up gradients are part of the optimizer's memory, so a checkpoint
holds them. The loss of the events is the one that `Gradients.Of` was given.

Your own loop gets everything as it is: amounts are not scaled for it. `epoch.Report` tells followers of the progress the
loss, and `epoch.KeepBest` remembers the best weights and says when to stop.

Random numbers, such as those of `Dropout`, are computed from the seed and from how often the step has run (inside
`data.Epochs`, from the epoch and how often it has run in it), so a run can be repeated.

A `Step` starts new weights from the seed 0, unless you give it another: `new Step(..., seed: 7)`. So two equal networks in steps of
their own [start equal](#starting-numbers). If you train several networks to combine their answers, give each step its own seed.

### Stopping your own loop and going on

Outside a fit, a `TrainingState` saves what your loop needs:

```csharp
var lasting = new ChurnNet();
var lastingAdam = new Adam();
var lastingStep = new Step(x =>
{
    var loss = Losses.YesNo(x[0] | lasting, x[1]);
    lastingAdam.Update(Gradients.Of(loss));
    return [loss];
});

var state = new TrainingState(lasting) { Optimizers = [lastingAdam], Steps = [lastingStep] };
long done = state.TryLoad("runs/state", out var reached) ? reached["batch"] : 0;
// ... train from that batch on, and now and then:
state.Save("runs/state", new Dictionary<string, long> { ["batch"] = done });
```

The loop goes on with the same bits as one that never stopped, on the same machine, engine, devices and placement, also between
the batches of an update. Other devices, or another number of them, add in another order and may give other last bits. On a
GPU this also needs `repeatable`, which is on unless you give it up.

- The file holds every weight and state, what each optimizer remembers (also gradients that are being added up), how often each
  step has run, its seed and its skipped updates, and your own numbers. Where your loop is, is yours to say.
- Several of anything have names: `new TrainingState(("generator", a), ("critic", b)) { Optimizers = [("generator", x), ("critic", y)], ... }`.
  Nothing is matched by its place.
- `Load` is strict and all or nothing. It checks the classes and their settings, every name and shape, each optimizer's settings
  and which weights it changes, and the seeds, and lists all that does not fit before it changes anything. `Load` throws if
  there is no file, `TryLoad` gives false.
- `Save` throws if something would be lost: a listed step that uses an optimizer you did not list, or changes a weight that is in
  none of the networks.
- It loads into new objects, and into ones whose steps have run.
- **Caches are not saved**; loading empties them. Nor is what an optimizer of your own changes in fields rather than in `memory`.

## What a network can compute with

Besides `+ - * /`, `>` and `<`, these are functions of `Tensor`, the same on every engine:

| | |
| --- | --- |
| Numbers | `Exp` `Log` `Sqrt` `ReciprocalSqrt` `Square` `Pow` `Abs` `Sign` `Sin` `Cos` `Tanh` `Sigmoid` `Floor` `Ceiling` `RoundToWhole` `Clamp` |
| Comparing and choosing | `Equal` `NotEqual` `GreaterOrEqual` `LessOrEqual` `And` `Or` `Not` `Minimum` `Maximum` `Where` |
| Networks | `Relu` `Gelu` `Silu` `Softplus` `Softmax` `LogSoftmax` `OneHot` `Conv` `MaxPool` `AveragePool` `MatMul` `Take` `Attend` (attention) |
| Sound and images | `Fourier` `Resize` |
| Linear algebra | `Cholesky` `SolveTriangular` `Solve` `Inverse` `LogDeterminant` `QR` `SymmetricEigen` `SVD` |
| Over axes | `Sum` `CumSum` `Mean` `Max` `Min` `Variance` `Norm` `LogSumExp` |
| Choosing by size | `ArgMax` `ArgMin` `TopK` `Sort` `ArgSort` |
| Shapes | `Reshape` `Flatten` `Permute` `Transpose` `Slice` `Split` `Concat` `Stack` `Repeat` `Tile` `Reverse` `Roll` `Pad` |

Layers: `Dense` `Conv2D` `Embedding` `MultiHeadAttention` `LayerNorm` `RmsNorm` `GroupNorm` `BatchNorm` `Dropout` `RandomFlip`.

`Conv2D` and `Conv` take a `dilation` and `groups`; with as many groups as channels, every channel has filters of its own.
A convolution along one axis, over rows × channels × length, is one of images of height 1. A layer of your own does it with
filters of height 1, and adds the padding beside the images with `Pad`, because the `padding` of `Conv` goes on both axes:

```csharp
public partial class Conv1D(int filters, int size = 3, int dilation = 1) : Module
{
    private readonly Weight weights = new(), bias = new(Start.Zeros);

    // rows, channels, length. An odd size keeps the length.
    protected override Tensor Compute(Tensor x)
    {
        int reach = dilation * (size / 2);
        var images = Pad(Reshape(x, x.Shape[0], x.Shape[1], 1, x.Shape[2]), 3, reach, reach);
        var seen = Conv(images, weights.Of(filters, x.Shape[1], 1, size), dilation: dilation) + bias.Of(filters, 1, 1);
        return Reshape(seen, x.Shape[0], filters, x.Shape[2]);
    }
}
```

To look only at what came before, pad `dilation * (size - 1)` in front and nothing behind.

In linear algebra, axes before the last two are a batch. A matrix that has no answer that 32 bits can be trusted with, such as a
singular one, gives NaN.

## Writing text

A model that writes reads its own words back one at a time. Without memory it would read the whole text again for each new word.
`Positions` and a `MultiHeadAttention` with `remember` keep what has been read:

```csharp
public partial class Writer : Module
{
    readonly Embedding meaning = new(1000, 64);
    readonly Positions places = new(256);                                            // the longest text
    readonly MultiHeadAttention attention = new(heads: 4, causal: true, remember: 256);
    readonly Dense output = new(1000);

    protected override Tensor Compute(Tensor x)
    {
        var y = x | meaning | places;
        return y + (y | attention) | output;
    }
}
```

Run a predicting `Step` with the start of the text, then with each new word alone. It gives what it would give for the whole text.
`ClearCaches` starts a new text. Training takes whole texts and remembers nothing.

A `Generator` does this for you. It works on word numbers, not yet on text:

```csharp
var generator = new Generator(new Gpt2(words: 100, positions: 64, width: 32, layers: 2, heads: 4), new() { Temperature = 0.8f, TopP = 0.9f, MaxNewTokens = 200, EndTokens = [0] });
foreach (int id in generator.Run([5, 17, 3])) { }
```

It reads the prompt in as few runs as its length allows: as many full chunks of `PromptChunk` words (32) as there are,
and what is left in pieces whose lengths are powers of two. So an engine that compiles a program for each shape compiles
at most six for prompts of any length.

`step.ReorderCaches(2, 2, 0)` gives each row what another row remembered, for a search of your own that goes on from the
best of several texts. To write on several GPUs, give the `Generator` a placement (see the Pjrt package).

Without a temperature it takes the likeliest word every time. `GenerationOptions` also has penalties for repeats, banned and
forced words and several answers to one prompt, and `generator.Filters` takes an `ITokenFilter` of your own. It stops
where what the network remembers is full.

## A published network

GPT-2 can be run with the weights OpenAI and others published. Put its `config.json` and `model.safetensors` in a folder:

```csharp
var gpt2 = Gpt2.FromFolder("gpt2");
var reads = new Step(x => [gpt2.Forward(x[0])], training: false);
var scores = reads.Run(new Values([15496, 995], 1, 2))[0];    // a score for every word to come next
```

For a network of your own, `Load` takes each weight from a `SafeTensorsFile`: you say in which tensor each one is.

## Weights in 8 or 4 bits

A trained network predicts with much less memory, and faster, with its matrices in 8 or 4 bits:

```csharp
var tiny = Gpt2.FromFolder("gpt2", WeightFormat.Int4);    // made small as it is read, one matrix at a time
var writes = new Generator(tiny, new() { MaxNewTokens = 200 });

var trained = new Gpt2(words: 100, positions: 64, width: 32, layers: 2, heads: 4);
new Step(x => [trained.Forward(x[0])], training: false).Run(new Values([1, 2], 1, 2));
trained.Shrink(WeightFormat.Int8);                        // or change one that is already there
trained.Save("small.hpd");                                // stays small in the file
var loaded = Module.Load<Gpt2>("small.hpd");
```

That is the only place where you choose: `Generator`, `Step` and `network.Write` of `HPD.ML.Text` follow the weights.
The floats are dropped, so a shrunk network only predicts: to train it further, train in floats and shrink the result.
Layers that are still in floats can be trained on top of it, with `Gradients.Of(loss, layer)`.

| `WeightFormat` | A matrix takes | What changes |
| --- | --- | --- |
| `Int8` | a little over a quarter | The likeliest word of GPT-2 small is another one about 1 time in 6 |
| `Int4` | about a seventh | About 1 time in 5. Tables of words stay in 8 bits, as they lose much more in 4 |

Scales, biases, the table of positions and filters for images stay in floats. What a matrix is multiplied with is rounded to
8 bits in every run, and the same bits come out on every processor. Other engines make floats of the small matrices, and so
does a gradient that goes back through one. A model from a pipeline cannot be shrunk yet.

## Saving

```csharp
model.Save("churn.hpdml");
var again = IModel.Load("churn.hpdml");
```

The file holds the whole pipeline: the settings and weights of the network, and what the steps before it have learned. The program that
loads it needs a reference to the project with your network. It does not have to mention the network anywhere.

If you change the layers or the settings of a network, its old files no longer fit. Loading then says so. Train again.

Only the settings after the class name and the weights are saved, not other values of the class. The build refuses a value that can be
set later and that the network computes with (`HPDNN011`). It cannot see everything: when a method changes what is *inside* an array or
another object, or a base class from another project changes its own fields, the loaded model does not have that change. Keep numbers
that change in a `State`.

A `State` changes only in training. What a layer keeps of what it has read while predicting, such as the text so far, belongs
in a `Cache`: each `Step` has its own, it starts at 0 (inside a fit, at every run), `step.ClearCaches()` empties it, and it is not saved. `Cache.Write`
puts new values into a part of it, at the cost of what is written.

With a loop of your own, save the network with `network.Save(path)`. A file that is there is replaced only when the new one is
complete.

## Messages while building

| | What is wrong | What to do |
| --- | --- | --- |
| `HPDNN001` | The network is not `partial` | Write `partial class` |
| `HPDNN002` | A setting cannot be saved | Use only numbers, text and true/false after the class name. Create layers in fields |
| `HPDNN003` | A setting is in another place, such as `public int Size { get; set; }` | Write it after the class name: `partial class Net(int size) : Module` |
| `HPDNN004` | The class is generic, `file`, or inside another class | Make it an ordinary class |
| `HPDNN005` | There is no `Compute` | Write `protected override Tensor Compute(Tensor x)`, or one with a parameter for each column |
| `HPDNN006` | A warning: a loop runs a step and changes a variable that the step reads. The step only sees the first value | Give the variable to `Run` |
| `HPDNN007` | The type of a field says that it holds layers, but not where, such as `Lazy<Dense>`, a set, or a class of yours that is not a `Module` | Use fields, arrays, lists and dictionaries, or make that class a `Module` |
| `HPDNN008` | A layer is `static` | Remove `static` |
| `HPDNN009` | A layer is created while the network computes, so its weights would be lost | Create it in a field |
| `HPDNN010` | `Mean(x)` could be your layer `mean` or the function | Write `mean.Forward(x)` or `Tensor.Mean(x)` |
| `HPDNN011` | The network computes with a value that can be set after it is created. A loaded model would not have it | Make it `readonly`, and let a setting after the class name decide |
| `HPDNN012` | Two engine packages are referenced, `-Pjrt` and `-Mlx` | Remove one of them |
| `HPDNN013` | The shape of an `[Operation]` cannot be read | Write it like `"rk, kn -> rn"` |
| `HPDNN014` | The method of an `[Operation]` is not the partial method that the build can write | `static partial Tensor`, one `Tensor` for each input |
| `HPDNN015` | The operation has no `...Cpu`, or one that does not fit | Each input, the output, then the sizes it needs |
| `HPDNN016` | The operation has no `...Gradient`, or one that does not fit | Write it, or say `NoGradient = true` |
| `HPDNN017` | The GPU code of an operation cannot be used | A `const string ...Cuda` or `...Metal`, and `Threads` naming axes of the shape |
| `HPDNN018` | `Gpu = true`, but the C# cannot be translated | Write it as one loop over the output, or give the CUDA or Metal yourself |
| `HPDNN019` | The `Compute` of another layer is called, or one's own from a training step, a loss or what others can call | Call `Forward` |
| `HPDNN020` | A network declares a `Forward` of its own | Name it `Compute`. The build writes the `Forward` |
| `HPDNN021` | An optimizer is not `partial`, or is `file` | Write `partial class`, also for the classes around it |
| `HPDNN022` | A setting of an optimizer cannot be recorded | Use a number, text, true/false, an enum, a `Rate` or an optimizer |
| `HPDNN023` | A setting of an optimizer is not after its name | Write it after the class name: `partial class Mine(float keep) : Optimizer(0.1f)` |

Some layers only show up while the program runs. For a list of layers in a field of type `object`, training in a pipeline and `network.Save`
stop with an error. For a layer inside an object of yours that you only know by its interface or base type, or one that a function has
captured, only training in a pipeline does. **With a loop of your own, `network.Save` does not notice those**, and the loaded network starts
there with new random weights. So keep layers in fields of their own.

The build cannot see that a network gives the wrong number of answers, because sizes come from the data. You hear about that when training
starts.

## Ahead-of-time publishing

With `PublishAot`, the instructions of the processor are chosen when you build, and .NET by default chooses those of an old x86 processor.
Matrix multiplication would then run about a hundred times slower. So this package sets `IlcInstructionSet` to `x86-64-v3` for x64 applications.

Such an application needs an Intel or AMD processor with AVX2 and FMA: most from 2013 on, though some low-end ones came later without them.
On a processor without them it does not start. An `IlcInstructionSet` of your own is left as it is, but with one below `x86-64-v3`
the multiplication is slow again. Arm processors and ordinary .NET applications are not affected.
An ordinary application on an x86 processor without FMA runs, but its matrix multiplication is slow too.

## What it cannot do yet

- **Use a graphics card.** It uses all cores of the processor, which is enough for tables and small photos, but not for large networks.
  The package [`HPD-ML-NeuralNetworks-Pjrt`](../HPD.ML.NeuralNetworks.Pjrt/README.md) adds NVIDIA cards. It has passed its tests on one
  kind of card, and its speed has not been measured.
- **Learn a very large vocabulary as if every row counted.** An ordinary training step goes through the whole table of an
  `Embedding`, so a table with a million words costs that time and memory in each. [`OnlyUsedRows`](#large-tables) avoids it, with other
  results.
- **Start from an existing model** from another library.
