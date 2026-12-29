namespace HPD.ML.Runtime;

using HPD.ML.Abstractions;

/// <summary>
/// A session of a model of a runtime: what a stateful operation has seen under one key, such as the sales of one store.
/// Its pushes run one after another, in the order made.
/// </summary>
public sealed class RuntimeSession
{
    private readonly ModelRuntime _runtime;

    internal RuntimeSession(ModelRuntime runtime, string model, string operation, string key)
        => (_runtime, Model, Operation, Key) = (runtime, model, operation, key);

    public string Model { get; }
    public string Operation { get; }
    public string Key { get; }

    /// <summary>Gives the session new rows and gets what the operation gives after them. A push that fails changes nothing.</summary>
    /// <exception cref="SessionNotFoundException">The session was deleted, or dropped from memory with no store to keep it.</exception>
    /// <exception cref="SessionVersionException">The model was replaced since the session began.</exception>
    public Task<ModelAnswer> PushAsync(IDataHandle rows, Dictionary<string, object>? settings = null, CancellationToken ct = default)
        => _runtime.PushAsync(this, rows, settings, ct);

    /// <summary>Forgets the session, in memory and in the store.</summary>
    /// <returns>False if there was none.</returns>
    public Task<bool> DeleteAsync(CancellationToken ct = default) => _runtime.DeleteAsync(this, ct);
}

/// <summary>There is no session of this key.</summary>
public sealed class SessionNotFoundException(string message) : KeyNotFoundException(message);

/// <summary>A session was begun with another version of its model, whose state means nothing to this one.</summary>
public sealed class SessionVersionException(string message) : InvalidOperationException(message);
