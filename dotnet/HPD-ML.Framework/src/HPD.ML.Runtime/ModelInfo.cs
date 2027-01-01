namespace HPD.ML.Runtime;

using HPD.ML.Abstractions;

/// <summary>A model that a runtime serves.</summary>
/// <param name="Name">The name that calls use.</param>
/// <param name="Version">The SHA-256 of the model file, in hexadecimal. It changes when the file does.</param>
/// <param name="Path">The file that the model was loaded from.</param>
/// <param name="Bytes">
/// What the model is counted as holding: the size of what its file holds, unpacked. It is an estimate. An engine that
/// compiles a network, or keeps a second copy of its weights, holds more.
/// </param>
/// <param name="Loaded">False after the model was unloaded to make room or for being idle.</param>
/// <param name="Pinned">True if it is never unloaded on its own.</param>
/// <param name="Contract">What the model takes and gives.</param>
public sealed record ModelInfo(
    string Name, string Version, string Path, long Bytes, bool Loaded, bool Pinned, ModelContract Contract)
{
    /// <summary>Every version that the name holds, the serving one first. What comes above is of that one.</summary>
    public IReadOnlyList<VersionInfo> Versions { get; init; } = [];
}

/// <summary>What a version of a model is there for.</summary>
public enum ModelRole
{
    /// <summary>It answers every call that no other version takes.</summary>
    Serving,
    /// <summary>It answers a share of the calls.</summary>
    Share,
    /// <summary>It answers copies of calls, to be compared with the serving version.</summary>
    Shadow,
    /// <summary>It served before. It takes no calls but those of sessions that began with it.</summary>
    Former
}

/// <summary>A version that a name holds.</summary>
/// <param name="Share">Its share of the calls, if it has one, else 0.</param>
/// <param name="Comparison">For a shadow, what it has done beside the serving version. Null for the others.</param>
public sealed record VersionInfo(
    string Version, string Path, long Bytes, bool Loaded, bool Pinned, ModelRole Role, double Share,
    ShadowComparison? Comparison);

/// <summary>What a shadow has done since it was loaded, or since another version was promoted.</summary>
/// <param name="Calls">The calls that it answered.</param>
/// <param name="Rows">The rows of those calls.</param>
/// <param name="Failed">The calls that it failed to answer.</param>
/// <param name="Dropped">The calls that it was not given, because the model was busy.</param>
/// <param name="Columns">How each output compares.</param>
public sealed record ShadowComparison(
    long Calls, long Rows, long Failed, long Dropped, IReadOnlyList<ColumnComparison> Columns);

/// <summary>How an output of a shadow compares with the answer given.</summary>
/// <param name="Different">The rows where the two are not the same.</param>
/// <param name="MeanDifference">For numbers, how far apart they are on average. Null for other values.</param>
public sealed record ColumnComparison(string Column, long Rows, long Different, double? MeanDifference);

/// <summary>What a call gave back. Dispose it: its rows hold memory that returns to the pool then.</summary>
/// <param name="Rows">The columns that the operation gives, in memory, in the order of the rows that were asked about.</param>
/// <param name="Version">The version of the model that answered.</param>
public sealed record ModelAnswer(IDataHandle Rows, string Version) : IDisposable
{
    public void Dispose() => (Rows as IDisposable)?.Dispose();

    /// <summary>
    /// What feedback names these rows by, where the model learns and the rows of this call were kept. Else null.
    /// </summary>
    public string? Id { get; init; }
}

/// <summary>A model has as many calls computing and waiting as it may.</summary>
public sealed class ModelBusyException(string message) : InvalidOperationException(message);

/// <summary>A model does not fit in the memory limit beside those that may not be unloaded.</summary>
public sealed class ModelDoesNotFitException(string message) : InvalidOperationException(message);

/// <summary>A version takes other inputs, or gives other outputs, than the one that serves.</summary>
public sealed class ModelContractException(string message) : InvalidOperationException(message);

/// <summary>A model was unloaded and its file has changed since, so it is not served until it is loaded again.</summary>
public sealed class ModelChangedException(string message) : InvalidOperationException(message);
