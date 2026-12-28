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

## To know

- `ModelInfo.Bytes` is an estimate: the size of what the model file holds, unpacked. An engine that compiles a network
  holds more, so leave room below what the machine has.
- What an engine holds outside of .NET is freed when .NET collects an unloaded model, which may be later.
- A stateful model, such as a time series detector, starts from the same state on every call. State that continues from
  call to call is not here yet.
- An unloaded model whose file has changed is not loaded in silence: call `LoadAsync` again.
- A model with steps of your own needs their codecs: give the runtime a `ZipSerializer` that has them.
