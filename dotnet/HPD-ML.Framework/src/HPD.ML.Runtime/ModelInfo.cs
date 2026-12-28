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
    string Name, string Version, string Path, long Bytes, bool Loaded, bool Pinned, ModelContract Contract);

/// <summary>What a call gave back.</summary>
/// <param name="Rows">The columns that the operation gives, in memory, in the order of the rows that were asked about.</param>
/// <param name="Version">The version of the model that answered.</param>
public sealed record ModelAnswer(IDataHandle Rows, string Version);

/// <summary>A model has as many calls computing and waiting as it may.</summary>
public sealed class ModelBusyException(string message) : InvalidOperationException(message);

/// <summary>A model does not fit in the memory limit beside those that may not be unloaded.</summary>
public sealed class ModelDoesNotFitException(string message) : InvalidOperationException(message);

/// <summary>A model was unloaded and its file has changed since, so it is not served until it is loaded again.</summary>
public sealed class ModelChangedException(string message) : InvalidOperationException(message);
