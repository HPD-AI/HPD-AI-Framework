namespace HPD.ML.Serialization.Zip;

using System.Diagnostics.CodeAnalysis;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The codecs of packages that not every program has, because they are large. This package does not depend on them,
/// and uses them if they are there, also when the program itself never mentions them.
/// </summary>
internal static class PackageCodecs
{
    public static void Register(ZipSerializer serializer)
    {
        // Written out in full, so that publishing with trimming or ahead of time finds the types.
        Add(serializer, Type.GetType("HPD.ML.Images.ImageCodecs, HPD.ML.Images"));
        Add(serializer, Type.GetType("HPD.ML.Text.TextCodecs, HPD.ML.Text"));
    }

    /// <summary>The package that has the codec for an id, if it is one of those.</summary>
    public static string? PackageOf(string typeId) => typeId switch
    {
        "hpd.ml.load-image" => "HPD-ML-Images",
        "hpd.ml.words" or "hpd.ml.word-list" or "hpd.ml.tokenize" => "HPD-ML-Text",
        _ => null
    };

    private static void Add(
        ZipSerializer serializer, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type? codecs)
    {
        if (codecs is not null)
            ((IPackageCodecs)Activator.CreateInstance(codecs)!).AddTo(new Registry(serializer));
    }

    private sealed class Registry(ZipSerializer serializer) : ICodecRegistry
    {
        public void AddTransform<T>(string typeId, int version, Action<T, BinaryWriter> write, Func<BinaryReader, T> read) where T : class, ITransform
            => serializer.RegisterTransformCodec(new Codec<T>(typeId, version, write, read));

        public void AddParameters<T>(string typeId, int version, Action<T, BinaryWriter> write, Func<BinaryReader, T> read) where T : class, ILearnedParameters
            => serializer.RegisterParameterCodec(new Codec<T>(typeId, version, write, read));
    }

    private sealed class Codec<T>(string typeId, int version, Action<T, BinaryWriter> write, Func<BinaryReader, T> read) : IModelCodec<T>
        where T : class
    {
        public string TypeId => typeId;
        public int Version => version;
        public void Write(T value, ModelWriter writer) => write(value, writer);
        public T Read(ModelReader reader) => read(reader);
    }
}
