namespace HPD.ML.Abstractions;

/// <summary>Convenience overloads for Stream-based callers.</summary>
public static class SerializerExtensions
{
    public static void Save(this ISerializer serializer, IModel model, SaveContent content,
        ISerializationFormat format, Stream destination)
        => serializer.Save(new SaveRequest(model, content, format, new StreamBufferWriter(destination)));

    public static IModel Load(this ISerializer serializer, ISerializationFormat format, Stream source)
        => serializer.Load(ReadRequest(format, source));

    public static ITransform LoadTransform(this ISerializer serializer, ISerializationFormat format, Stream source)
        => serializer.LoadTransform(ReadRequest(format, source));

    public static ILearnedParameters LoadParameters(this ISerializer serializer, ISerializationFormat format, Stream source)
        => serializer.LoadParameters(ReadRequest(format, source));

    private static LoadRequest ReadRequest(ISerializationFormat format, Stream source)
        => new(format, BufferHelpers.ReadToSequence(source));
}
