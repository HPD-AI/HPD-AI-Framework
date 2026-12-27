namespace HPD.ML.Serialization.Zip;

/// <summary>
/// Saves and loads one type of transform or learned parameters.
/// Register it with <see cref="ZipSerializer.RegisterTransformCodec"/> or
/// <see cref="ZipSerializer.RegisterParameterCodec"/>.
/// </summary>
public interface IModelCodec<T> where T : class
{
    /// <summary>
    /// Stable id stored in the archive, such as "acme.log-scale". It must not change when the type is renamed.
    /// </summary>
    string TypeId { get; }

    /// <summary>Version of the data this codec writes. An archive with another version is rejected.</summary>
    int Version { get; }

    /// <summary>Writes everything <see cref="Read"/> needs. Throws if the value cannot be saved faithfully.</summary>
    void Write(T value, ModelWriter writer);

    /// <summary>Reads exactly what <see cref="Write"/> wrote, in the same order.</summary>
    T Read(ModelReader reader);
}
