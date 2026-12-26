namespace HPD.ML.Serialization.Zip;

using System.Text;
using HPD.ML.Abstractions;

/// <summary>
/// Writes one component's data. Numbers keep their exact bits, NaN included, and strings their exact UTF-16 units.
/// </summary>
public sealed class ModelWriter : BinaryWriter
{
    private readonly ArchiveWriter _archive;

    internal ModelWriter(ArchiveWriter archive, Stream destination)
        : base(destination, Encoding.UTF8, leaveOpen: true) => _archive = archive;

    /// <summary>Saves another transform, such as a pipeline step, and writes a reference to it.</summary>
    public void WriteTransform(ITransform transform) => Write(_archive.Add(transform));

    /// <summary>
    /// Saves learned parameters and writes a reference to them. An instance shared by several
    /// transforms, or with the model, is stored once and is shared again after loading.
    /// </summary>
    public void WriteParameters(ILearnedParameters parameters) => Write(_archive.Add(parameters));

    /// <summary>Writes the length and the UTF-16 units, so that unpaired surrogates survive.</summary>
    public override void Write(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Write(value.Length);
        foreach (char c in value)
            Write((ushort)c);
    }

    public void WriteOptional(string? value)
    {
        Write(value is not null);
        if (value is not null) Write(value);
    }

    public void WriteArray(ReadOnlySpan<int> values)
    {
        Write(values.Length);
        foreach (int value in values) Write(value);
    }

    public void WriteArray(ReadOnlySpan<float> values)
    {
        Write(values.Length);
        foreach (float value in values) Write(value);
    }

    public void WriteArray(ReadOnlySpan<double> values)
    {
        Write(values.Length);
        foreach (double value in values) Write(value);
    }

    public void WriteArray(ReadOnlySpan<string> values)
    {
        Write(values.Length);
        foreach (string value in values) Write(value);
    }
}
