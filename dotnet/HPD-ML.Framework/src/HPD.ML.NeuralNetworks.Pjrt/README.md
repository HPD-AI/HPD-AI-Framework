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
folder that other users can write to is not used.

A step on several GPUs that adds up batches (`Update` with `apply:`) is not kept and is compiled at every start: the CPU
plugin, reading such a step back, writes past its memory.

## Several GPUs

Training uses every GPU of the machine. Nothing has to be said, and `NetworkOptions.Devices` or the `devices:` of a `Step`
says otherwise: `Devices.One`, or `Devices.First(2)`. A batch keeps its meaning. Its rows are shared among the GPUs, which
add up their gradients, so the weights are those of one GPU, up to the order in which numbers are added. Predicting uses
one GPU unless told otherwise.

- **It has only run on the several devices that the CPU plugin offers, never on two GPUs.** Nothing was measured, so no
  speed is claimed.
- Any batch is shared, a smaller last one too. Where the GPUs cannot take as many rows each, some take one more, and every
  GPU still needs the room and time of the largest share, so a `BatchSize` that their number divides wastes none.
- Values that have no rows, such as a table every row looks into, are not shared: `new Values(...) { PerRow = false }`.
- One machine only, and at most 127 devices.

### A model that does not fit one GPU

By default every GPU holds all the weights. A layer can instead be split, so that each GPU holds a part:

```csharp
var wide = new Dense(4096) { Split = Shard.Outputs };   // each GPU: its share of the 4096 outputs
var narrow = new Dense(768) { Split = Shard.Inputs };   // the same share, coming in
var words = new Embedding(50_000, 768) { Split = Shard.Outputs };
```

`Outputs` then `Inputs` is the pair to use: between the two layers nothing moves, and only a sum of 768 numbers per row is
exchanged after them. A weight of your own is split with `new Weight { Split = 0 }`, or 1: the axis. What Adam remembers
about a split weight is split with it.

- You choose what is split. Nothing is chosen for you by memory.
- With split weights and 4 GPUs or more that can be arranged in two directions, the rows are shared along one and the
  weights split along the other: with 4 GPUs, 2 share the rows and each pair splits the weights. With 2 or 3, or another
  prime number, all of them split the weights and each takes the whole batch.
- A size that the GPUs cannot share evenly, such as 12 heads on 8, is split into parts that differ by at most one; a
  smaller part takes the room of the largest. Weights in 8 or 4 bits are cut at multiples of 32 and ternary ones at
  multiples of 4, so a small axis of those may give some GPUs nothing.
- An operation of your own that adds up along an axis is split along it only if every GPU gets as much.
- What is split goes by the numbers alone: a result is that of one GPU whatever you split. A split that does not fit the
  network, such as two `Outputs` layers in a row, moves whole weights between GPUs and saves less.
- The whole weight is still built, saved and loaded in the main memory of the machine, in one piece.
- Predicting with a trained model uses one GPU, so the model must fit there.

## What is different from the built-in engine

- Results are close, not the same to the last bit. A model whose training depends on the last bits, such as one with a
  weight that has no effect on the loss, ends up with other numbers. So does a bias right before `BatchNorm`, between one
  GPU and several too.
- On a GPU, a row can differ in its last digits between alone and in a batch.
- On the CPU plugin, a number smaller than the smallest normal float (about 1.2e-38) is taken for 0. So 0 times infinity,
  and NaN, can come out where the built-in engine gives infinity. The GPU plugin keeps such numbers.
- Under the suite, a training run is not a measurement: no speed was measured, against the built-in engine or otherwise.
- Every shape of a step is compiled. A program with many batch sizes compiles many times: batches are not yet rounded up
  to a few sizes.
- Random numbers are the same as the built-in engine's. They are drawn on the CPU and sent to the device in every step.
- A number that is not a line of its table is found after the step has run, not at once. Nothing of such a step is kept.
- Weights are floats only. A ternary weight is stored as 2 bits a number and is on the device as floats.
- `Print`, waiting optimizer rows and the checks of gradients read numbers back from the device in every step.
