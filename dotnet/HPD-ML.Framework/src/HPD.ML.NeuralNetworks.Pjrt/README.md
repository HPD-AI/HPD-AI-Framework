# HPD-ML-NeuralNetworks-Pjrt

An engine for HPD ML that compiles each step with XLA and runs it through a PJRT plugin.

**On a GPU it has run on one card:** an NVIDIA Tesla T4 on x64 Linux, where the suite that every engine must pass does
pass. Its loop cases are given more room there, 2e-5, because rounding adds up over the rounds. No speed has been
measured, and no other card has been tried. The same suite runs with XLA's plugin for the CPU. It has not run on Windows,
macOS or Arm.

## Turning it on

Reference the package. No code is needed: every step and prediction then runs on this engine. If it cannot run, the first
step or prediction fails and says why. It never goes back to the built-in engine by itself.

The plugin is not part of the package:

- For an NVIDIA card on Linux, the plugin that `pip install "jax[cuda12]"` brings is looked for in the active virtual or
  conda environment, and a `pjrt_c_api_gpu_plugin.so` beside the application. **Not tried**, including whether such a
  plugin finds NVIDIA's libraries when it is loaded outside Python.
- `HPD_ML_PJRT` names a plugin file, or its folder. A plugin that runs on the CPU is only used when it is named.
- The plugin must speak version 0.81 of the PJRT interface or a newer 0.x.

Compiled steps are kept in `HPD-ML/pjrt` under the local application data folder, so that the next start does not compile
them again. `HPD_ML_PJRT_CACHE` names another folder, or `0` to keep nothing. A kept step is code that will be run, so a
folder that other users can write to is not used. A step is kept for the processor that compiled it: a folder that
machines share holds one for each kind.

## Several GPUs

Training uses every GPU of the machine, and nothing has to be said. A batch keeps its meaning: its rows are shared among
the GPUs, which add up their gradients, so the weights are those of one GPU, up to the order in which numbers are added.
Each GPU holds all the weights. Predicting uses one GPU. With `apply:`, the
gradients are added up among the GPUs after every batch, so that what waits for the update is the same on all of them and a
saved file holds all of it.

- **It has only run on the several devices that the CPU plugin offers, never on two GPUs.** Nothing was measured, so no
  speed is claimed.
- Any batch is shared, a smaller last one too. Where the GPUs cannot take as many rows each, some take one more, and every
  GPU still needs the room and time of the largest share, so a `BatchSize` that their number divides wastes none.
- Values that have no rows, such as a table every row looks into, are not shared: `new Values(...) { PerRow = false }`.
- One machine only, and at most 127 devices.

To use fewer, say which: `new NetworkOptions { Placement = Placement.OneDevice }`, or
`Placement.Rows(Devices.First(2))`, or `Placement.Rows(Devices.Numbered(2, 3))`.

### A model that does not fit one GPU

A placement says where the parts of a network go. The GPUs are arranged in a mesh of one or more directions; rows are
shared along one, and weights split or stored in pieces along another:

```csharp
var mesh = Mesh.Over(Devices.All).Axes(2, 2, out var data, out var model);
var placement = Placement.For<Gpt2>(mesh, (p, net) =>
{
    p.Rows(data);
    foreach (var block in net.Blocks)
    {
        p.Split(block.Attention, Shard.Heads, model);   // each GPU: half of the heads
        p.Split(block.Wide, Shard.Outputs, model);      // half of the numbers between the two layers,
        p.Split(block.Back, Shard.Inputs, model);       // which this one takes where they are
    }
    p.Weights(net.Table).Store(data, Memory.Host);      // the table: in pieces, in the computer's memory
});
```

Give it to a fit with `new NetworkOptions { Placement = placement, OnPlacement = Console.WriteLine }`, or to your own
step with `new Step(..., placement: placement.Of(network))`.

- **Split** means each GPU along the direction has a part and computes with it. By a way the layer names (`Shard.Heads`,
  `Outputs`, `Inputs`, `Channels`), or any weight by an axis: `p.Split(weight, 1, model)`.
- **Store** means each GPU keeps a piece, of the weight and of what the optimizer remembers of it, and they are put
  together for each use, the backward pass's again, and let go after it. It takes less memory and moves more.
- `p.Weights(part).Store(Memory.Host)` keeps weights in the computer's memory. A run takes them to the GPU in turns: it is
  cut into several programs, run one after another, each with the weights it needs (32 MB of them, or what one operation
  needs). It costs a copy of each weight for each turn that reads it, and a program start for each turn.
- `p.Recompute(block)` does not keep what a layer computes for the backward pass; it is computed again there, with the
  same random numbers, and written averages are written once. Say it for each block, not for the whole network. It also
  works without splits, and on the built-in and MLX engines:
  `Placement.For<Gpt2>(Mesh.Over(Devices.First(1)).Axis(out _), (p, net) => { foreach (var b in net.Blocks) p.Recompute(b); })`.
- A weight that several layers use has one placement, and two that disagree are an error. Numbers added to a weight, as
  those of a low rank adapter, are split with it: the layer says so in `Splits`.
- A layer of your own names its ways of splitting by overriding `Splits`, with `Shard`s of the library or its own
  (`new Shard("experts")`).
- `placement.Of(network)` is data: print it, compare it, `Save` and `Load` it, change it with `Without` and `Change`. A
  saved model says nothing about placement.
- `step.Report(inputs)`, or `OnPlacement` of a fit, says before anything runs what each GPU holds and how many bytes it
  receives in a run. Its working memory is an estimate from the order of the operations. What cannot be done is refused then: a split that would give one GPU all of an 8 or 4 bit weight
  (cuts fall at multiples of 32 and of the head size), a split whose weight is put together again before use, and a step
  that certainly does not fit a device that says how much memory it has.
- An operation of your own is split along an axis only if every GPU gets as much, so that it never sees made-up rows. Where
  your code throws on one GPU, the step fails with its words and nothing changes.
- A training step writes the new weights, and what the optimizer remembers, over the old ones, so a GPU does not need room
  for both. What a check refuses and gradients that are not finite leave them as they were. A run that fails in another way
  after it has started, such as on a GPU that fails, loses them and says so: load them again from a file.
  `new Step(..., keepOnFailure: true)` keeps them instead, for the memory of a second copy. What a report says of working
  memory does not count what is saved this way.
- A split that does not fit the network, such as two `Outputs` layers in a row, moves numbers between GPUs and saves less.
- Nothing is chosen for you by memory, and a placement decides only how fast a run is, never what comes out.
- The whole weight is still built, saved and loaded in the main memory of the machine, in one piece.
- Not built yet: splitting positions and stages of layers, and a search that keeps several texts, such as beam search.

### Predicting and writing text

The placement that trained a network also predicts with it and writes with it:

```csharp
var writes = new Generator(gpt2, new() { MaxNewTokens = 200 }, placement: placement);
Console.WriteLine(writes.Report(promptLength: 500));      // what each GPU holds, the caches included

var placed = model.On(placement);                         // a model: what Apply computes runs on these GPUs
var reads = new Step(x => [gpt2.Forward(x[0])], training: false, placement: placement.Of(gpt2));
var fits = Placement.Suggest(gpt2, new GenerationOptions { MaxNewTokens = 200 });
```

- **Saying nothing uses one GPU** for predicting and writing, unlike training, which shares rows over all of them. One
  text that is written has nothing to share by rows, and splitting it moves numbers in every layer, which only pays when
  the network does not fit one GPU. `Placement.Suggest` says whether it does.
- What a network remembers (`Cache`) is spread as what is written into it: split heads mean each GPU keeps the keys and
  values of its heads, and shared rows its rows. `PlacementReport.CacheBytes` counts them.
- The words are those of one GPU. Scores are close, not the same to the last bit, so two words that are almost equally
  likely can, in principle, come out differently.
- `p.Recompute` does nothing where nothing is learned, so one placement can say it for training. Weights in pieces and in
  the computer's memory work, and cost their moves and copies for every word.
- 8 and 4 bit weights write the same words split as not, but this engine holds them as floats, so they save no GPU memory
  here.
- Several devices run one program at a time: generators that share GPUs take turns.

## Repeatable, or faster

A step is compiled with XLA's `xla_gpu_deterministic_ops`, so that on a GPU the same numbers give the same bits in every
run. XLA then adds up in a fixed order, which is slower. To give that up, say so where you make the step:

```csharp
var options = new NetworkOptions { Repeatable = false };                      // a fit
var step = new Step(x => [network.Forward(x[0])], repeatable: false);         // a step of your own
var generator = new Generator(network, repeatable: false);                    // writing
```

- With `false`, the last bits of a result may differ from run to run. Over many updates the weights do: two fits with one
  seed are then two models. This goes for everything that is otherwise the same only up to the order of additions: a block
  computed again (`p.Recompute`) need not give the bits of the first time, and a run on several GPUs those of another.
  A generator may, where two words are almost equally likely, pick the other one.
- What a fitted model predicts (`Apply`) is compiled repeatably, whatever the fit was.
- The two settings are different programs: each is compiled and kept in the cache of compiled steps on its own.
- A checkpoint does not say which was used, so a fit may go on with the other.
- The setting is one for GPUs. The built-in and MLX engines do not look at it, and on XLA's CPU plugin no difference was
  looked for.

## What is different from the built-in engine

- Results are close, not the same to the last bit. A model whose training depends on the last bits, such as one with a
  weight that has no effect on the loss, ends up with other numbers. So does a bias right before `BatchNorm`, between one
  GPU and several too.
- A row can differ in its last digits with how many rows go through the network with it, on a GPU and on the CPU plugin:
  XLA adds up the numbers of a matrix product in another order for another number of rows. So `PredictOne` and the table,
  or one row and many, give nearly the same answer, about 6 digits of it, not the same bits. What does give the same bits
  is the same rows in the same batches, on the same machine: a table predicted again, also by the saved and loaded model.
  A program without this package predicts the saved model with the built-in engine, and so also only nearly the same.
- On the CPU plugin, a number smaller than the smallest normal float (about 1.2e-38) is taken for 0. So 0 times infinity,
  and NaN, can come out where the built-in engine gives infinity. The GPU plugin keeps such numbers.
- Under the suite, a training run is not a measurement: no speed was measured, against the built-in engine or otherwise.
- The tests of the library run on this engine too, with `-p:HpdMlEngine=Pjrt` on the test project. The few that compare
  bits which only the built-in engine promises use that engine.
- Every shape of a step is compiled. A program with many batch sizes compiles many times: batches are not yet rounded up
  to a few sizes.
- Random numbers are the same as the built-in engine's. They are drawn on the CPU and sent to the device in every step.
- A number that is not a line of its table is found after the step has run, not at once. Nothing of such a step is kept.
- Weights are floats only. A ternary weight is stored as 2 bits a number and is on the device as floats.
- `Print`, waiting optimizer rows and the checks of gradients read numbers back from the device in every step.
