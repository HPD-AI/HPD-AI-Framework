namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// How an optional package of HPD ML saves its transforms and parameters. A serializer looks for it by name, so that
/// it works with the package but does not bring it to everyone.
/// </summary>
public interface IPackageCodecs
{
    void AddTo(ICodecRegistry registry);
}

/// <summary>Takes codecs. An id is stored with the model, so it never changes. A codec reads exactly what it wrote.</summary>
public interface ICodecRegistry
{
    void AddTransform<T>(string typeId, int version, Action<T, BinaryWriter> write, Func<BinaryReader, T> read) where T : class, ITransform;

    void AddParameters<T>(string typeId, int version, Action<T, BinaryWriter> write, Func<BinaryReader, T> read) where T : class, ILearnedParameters;
}
