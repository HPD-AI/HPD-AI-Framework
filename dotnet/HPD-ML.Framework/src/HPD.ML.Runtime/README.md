# HPD-ML-Runtime

Keeps saved models ready and answers calls about them, in your own process.

```csharp
await using var models = new ModelRuntime(new() { MemoryLimit = 8L << 30 });
await models.LoadAsync("shop", "models/shop.zip");

using var answer = await models["shop"].PredictAsync(rows);   // dispose it: its rows are pool memory
using var lists = await models["shop"].InvokeAsync("recommend", users, new() { ["count"] = 20 });

answer.Rows;    // the columns that the operation gives, in the order of the rows you gave
answer.Version; // which file answered: the SHA-256 of it
```

## What it does

- **Checks a call before the model sees it** and names every problem at once: a missing column, text where a number is
  needed, a setting out of range.
- **Replaces a model while it answers.** `LoadAsync` with a name in use sends new calls to the new model; calls already
  made finish on the old one. If the load fails, the old one stays.
- **Limits** rows per call, calls computed at once and calls waiting (`ModelBusyException`), and the bytes held by loaded
  models. When a load does not fit, the models used longest ago are unloaded; they load again on their next call. A
  pinned model is never unloaded. `IdleUnload` unloads what nobody uses.
- **Reports** calls, rows, failures, rejections, loads, unloads, call time, memory and active calls through
  `System.Diagnostics`, under `HPD.ML.Runtime`.

## Versions

A name serves one version, and can hold others beside it.

```csharp
await models.LoadAsync("price", "price-v2.zip", new() { Share = 0.1 });    // a tenth of calls
await models.LoadAsync("price", "price-v3.zip", new() { Shadow = true });  // runs on copies, never answers
await models.PromoteAsync("price", version);                               // it serves now
await models.PromoteAsync("price", before);                                // and back
models.Remove("price", version);
```

* Loading with neither a share nor a shadow replaces: the new file serves and the other versions are dropped.
* A version has to take the same inputs and give the same outputs as the serving one, unless `AllowContractChange`.
* A call may carry a `key`: the same key is answered by the same version while the shares stay as they are.
* A session stays on the version it began with, also after a promotion, until that version is dropped.
* The version that served before a promotion is kept, one deep, so that it can be promoted back.
* `models["price"].Info.Versions` says how each shadow compares, column by column. A shadow is given calls of
  `InvokeAsync` and `PredictAsync`, not pushes to sessions, and is skipped while calls are waiting.
* Every version that is held counts towards `MemoryLimit`.
* Which versions are held is not saved: after a restart, load them again.

### After a restart

```csharp
new ModelRuntime(new() { ServingStore = new FileServingStore("serving") });
```

With a serving store, a promotion still holds after a restart: the application loads the file it always loads, and the
name serves what it was changed to, with the loaded file kept to be promoted back.

* Without a store, which is the default, a name serves the file it is loaded with.
* Loading a different file at start wins over what was promoted. `Remove` forgets the name's record, also
  for a name that did not load.
* The promoted file has to be there, unchanged. If it is not, the load fails; an older model does not stand in.
* Shares and shadows are not kept. One application uses a store at a time.

## Drift

A model keeps a summary of what it was trained on. The runtime counts what it is asked and what it answers the same way,
over the last 24 hours (`DriftWindow`), and compares the two. No row is kept.

```csharp
var report = models["price"].Drift();
foreach (var column in report.Columns)
    Console.WriteLine($"{column.Column}: {column.State} {column.Distance:0.00}");
```

* `Distance` is the Jensen-Shannon distance, from 0 to 1. Missing values count as a value of their own, and values never
  seen in training count among "all others".
* A column is `Drifted` if it is at least 0.1 apart **and** farther than this many rows come by chance. A small sample is
  far from anything by chance, so a fixed limit alone raises false alarms. Under 100 rows nothing is judged.
* Numbers are compared by ranges, text that does not repeat by its length, vectors by their length. Pictures and files
  are not compared, nor are the answers of stateful models.
* The distances go to the `hpd.ml.drift` metric. Counts start over when a version is replaced, and are lost on restart.
* Without a runtime: `model.MeasureDrift(rows)`.

## Sessions

A stateful operation, such as forecasting or anomaly detection, can be given its rows as they arrive.

```csharp
var sales = await models["sales"].OpenAsync("forecast", key: "store-7");
using var next = await sales.PushAsync(newDays, new() { ["horizon"] = 30 });
```

- Pushes to one session run in the order made. One that fails changes nothing.
- A forecast has no rows until the session has seen as much history as the model's window.
- A session leaves memory after 30 minutes without a push (`SessionIdle`). **With no `StateStore` it is gone then**, as
  it is when the program ends. `StateStore = new FileStateStore("sessions")` keeps them.
- A session belongs to the version of the model that began it. After a replacement, delete it and begin again.
- Without a runtime, `model.OpenSession("forecast")` does the same in your own code, with `Save` and `Restore`.

## Learning

A served model learns from the true answers to what it was asked. The model that answers is never changed: an update
makes a new version, loaded as a shadow.

```csharp
var pipeline = ITransform.Concatenate("Features", "Size", "Rooms") | ILearner.OnlineGradientDescent("Price");
await models.LoadAsync("price", "price.zip", new() { Learning = new() { Learner = pipeline, Label = "Price" } });

using var answer = await models["price"].PredictAsync(rows);
await models["price"].FeedbackAsync(answer.Id!, actualPrices);   // days later
var update = await models["price"].UpdateAsync();               // a shadow, with its error next to the serving one's
await models.PromoteAsync("price", update.Version);
```

* **You give the learner.** A model file does not say what fitted it. It has to be able to train a model further:
  online gradient descent, the averaged perceptron, a neural network, or a pipeline that ends in one. Another is refused
  at load.
* **Feedback** names the `Id` of an answer, and may name single rows of it. `AddExamplesAsync` takes rows that come with
  their answers.
* **A `Store` of your own** copies the rows that `SaveAsync` gets, which are disposed afterwards, and gives rows that the
  runtime disposes. The built-in stores cannot keep sparse, struct, map or large columns.
* **An update learns from all the rows kept**, the newest share (`HoldOut`) excepted, so that it does not lose what the
  newest do not show. Both versions are judged on that share.
* `UpdateAfter` starts updates by itself, and `Promote` puts a version into service when it is better by your measure.
* **Kept rows are what callers sent**, in many uses personal data. They leave with age (`Keep`) and number (`MaxRows`),
  `ForgetAsync` removes them, and `Sample` keeps only some calls. They are in memory unless `Store` says otherwise
  (`FileFeedbackStore` writes files, which are not encrypted). A model that has learned from a row keeps that.
* Each update writes a new file beside the serving one. Old files are not removed. A promoted update serves after a
  restart only with a serving store.
* `MaxRows` counts rows, not bytes, and an update takes what threads and memory the learner takes.

## Grouping

While a model computes, calls that arrive wait, and then run together. Nothing waits for a group to fill, so a model that
is not busy answers as it did.

* It is on by itself for a model whose call takes at least `GroupAbove` (50 µs) to compute and whose steps all say that
  their rows are independent, as the built-in ones do. In a measurement on 4 cores with 64 callers, a network of three
  layers of 1024 answered 2 to 2.8 times as many calls a second; linear, tree and small network models gained 12 to 20 percent
  but their slowest calls waited three times longer, so they are left apart.
* `Group = true` in the load options groups from the first call, also with steps of your own; `false` never does.
* The first group of each version is also run call by call. If the answers differ, that version is not grouped again, and
  `hpd.ml.group.stopped` counts it. This catches a network whose rows see each other; it cannot catch every one, so set
  `Group = false` for such a network.
* Rows are only grouped with rows whose arrays have the same lengths. A model that fails on three groups in a row, while
  each of their calls runs alone, is not grouped again.
* Only `predict` without settings is grouped. A group holds at most `MaxGroupRows` (64) rows.

## Where a model runs

`Prepare` changes every model that the runtime reads, before it serves: when it is loaded, loaded again, and after an
update. A file says nothing about devices, so this is where a network is put on several:

```csharp
new ModelRuntimeOptions { Prepare = (name, model) => name == "large" ? model.On(placement) : model }
```

## To know

- `ModelInfo.Bytes` is an estimate: the size of what the model file holds, unpacked. An engine that compiles a network
  holds more, so leave room below what the machine has.
- What an engine holds outside of .NET is freed when .NET collects an unloaded model, which may be later.
- A call without a session starts a stateful model from the same state every time.
- An unloaded model whose file has changed is not loaded in silence: call `LoadAsync` again.
- A model with steps of your own needs their codecs: give the runtime a `ZipSerializer` that has them.
