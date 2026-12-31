namespace HPD.ML.Runtime;

using System.Diagnostics.Metrics;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

/// <summary>The limits of a <see cref="ModelRuntime"/>.</summary>
public sealed record ModelRuntimeOptions
{
    /// <summary>
    /// The most bytes that the loaded models may hold together, by <see cref="ModelInfo.Bytes"/>. A load that does not fit
    /// unloads the models that were used longest ago. Null for no limit.
    /// </summary>
    public long? MemoryLimit { get; init; }

    /// <summary>A model that no call has used for this long is unloaded. It loads again on its next call.</summary>
    public TimeSpan? IdleUnload { get; init; }

    /// <summary>The most rows that one call may give.</summary>
    public int MaxRowsPerCall { get; init; } = 100_000;

    /// <summary>The most calls that one model computes at once. More of them wait.</summary>
    public int MaxConcurrentCalls { get; init; } = Environment.ProcessorCount;

    /// <summary>The most calls that may wait for one model. One more fails at once with <see cref="ModelBusyException"/>.</summary>
    public int MaxWaiting { get; init; } = 100;

    /// <summary>
    /// The most rows that calls which waited run together. 1 to never group. A call with more rows runs by itself.
    /// </summary>
    public int MaxGroupRows { get; init; } = 64;

    /// <summary>
    /// A model is grouped on its own only if a call of it takes at least this long to compute: for one that answers
    /// faster, handing rows to a group costs about what it saves, and calls wait longer.
    /// </summary>
    public TimeSpan GroupAbove { get; init; } = TimeSpan.FromMicroseconds(50);

    /// <summary>
    /// Where what each name serves is kept, so that a promotion still holds after a restart. Null to not keep it: every
    /// name then serves the file that it is loaded with.
    /// </summary>
    public IServingStore? ServingStore { get; init; }

    /// <summary>The most sessions that are kept in memory.</summary>
    public int MaxSessions { get; init; } = 10_000;

    /// <summary>
    /// A session that was not pushed to for this long leaves memory. Without a <see cref="StateStore"/> it is gone then.
    /// </summary>
    public TimeSpan? SessionIdle { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Where sessions are written after each push. Null to keep them in memory only.</summary>
    public IStateStore? StateStore { get; init; }

    /// <summary>
    /// The stretch of time that drift is measured over. Null to not count, which saves a little work on every call.
    /// </summary>
    public TimeSpan? DriftWindow { get; init; } = TimeSpan.FromHours(24);

    /// <summary>When a column counts as drifted.</summary>
    public DriftOptions Drift { get; init; } = new();

    /// <summary>
    /// What is done to every model once its file is read, whenever that is: also when it is loaded again after it was
    /// unloaded, or made by learning. It gets the name and the model, and gives what serves, which must take and give the
    /// same. It is how a model is put on devices:
    /// <code>Prepare = (name, model) => name == "writer" ? model.On(placement) : model</code>
    /// </summary>
    public Func<string, HPD.ML.Abstractions.IModel, HPD.ML.Abstractions.IModel>? Prepare { get; init; }

    /// <summary>What reads the model files. Set one with your own codecs if your models have steps of your own.</summary>
    public ZipSerializer? Serializer { get; init; }

    /// <summary>Makes the meter that the metrics go to. Null for one of the runtime's own.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    /// <summary>The clock that <see cref="IdleUnload"/> goes by.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;
}
