# HPD-ML-Runtime

Keeps saved models ready and answers calls about them, in your own process.

```csharp
await using var models = new ModelRuntime(new() { MemoryLimit = 8L << 30 });
await models.LoadAsync("shop", "models/shop.zip");

var answer = await models["shop"].PredictAsync(rows);
var lists = await models["shop"].InvokeAsync("recommend", users, new() { ["count"] = 20 });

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
var next = await sales.PushAsync(newDays, new() { ["horizon"] = 30 });
```

- Pushes to one session run in the order made. One that fails changes nothing.
- A forecast has no rows until the session has seen as much history as the model's window.
- A session leaves memory after 30 minutes without a push (`SessionIdle`). **With no `StateStore` it is gone then**, as
  it is when the program ends. `StateStore = new FileStateStore("sessions")` keeps them.
- A session belongs to the version of the model that began it. After a replacement, delete it and begin again.
- Without a runtime, `model.OpenSession("forecast")` does the same in your own code, with `Save` and `Restore`.

## To know

- `ModelInfo.Bytes` is an estimate: the size of what the model file holds, unpacked. An engine that compiles a network
  holds more, so leave room below what the machine has.
- What an engine holds outside of .NET is freed when .NET collects an unloaded model, which may be later.
- A call without a session starts a stateful model from the same state every time.
- An unloaded model whose file has changed is not loaded in silence: call `LoadAsync` again.
- A model with steps of your own needs their codecs: give the runtime a `ZipSerializer` that has them.
