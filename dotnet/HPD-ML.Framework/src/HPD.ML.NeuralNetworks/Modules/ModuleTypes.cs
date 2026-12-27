namespace HPD.ML.NeuralNetworks;

using System.Collections.Concurrent;
using System.ComponentModel;

/// <summary>Knows how to create every network of the program. Generated code fills it, so loading needs no reflection.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ModuleTypes
{
    private static readonly ConcurrentDictionary<string, Func<BinaryReader, Module>> Types = new();
    private static readonly ConcurrentDictionary<string, bool> Twice = new();

    public static void Add(string name, Func<BinaryReader, Module> create)
    {
        // Not an error yet: most programs never load this one.
        if (Types.GetOrAdd(name, create) != create)
            Twice[name] = true;
    }

    /// <summary>Creates a network from its saved settings.</summary>
    internal static Module Create(string name, byte[] options)
    {
        if (!Types.TryGetValue(name, out var create))
            throw new InvalidOperationException(
                $"This model uses the network '{name}', which this program does not know. Reference the project that defines it. " +
                "If the class was renamed or moved to another namespace, train the model again.");
        if (Twice.ContainsKey(name))
            throw new InvalidOperationException(
                $"This model uses the network '{name}', but two projects of this program define a class of that name, and the " +
                "model does not say which one it means. Rename one of them or move it to another namespace, and train its models again.");

        using var reader = new BinaryReader(new MemoryStream(options));
        Module? network = null;
        try
        {
            network = create(reader);
        }
        catch (EndOfStreamException)
        {
        }
        return network is not null && reader.BaseStream.Position == options.Length
            ? network
            : throw new InvalidOperationException(
                $"The settings after the class name of '{name}' are not the ones it was saved with. " +
                "Change them back, or train the model again.");
    }
}

/// <summary>Written by the build on every assembly that has networks: the class that registers them.</summary>
[EditorBrowsable(EditorBrowsableState.Never), AttributeUsage(AttributeTargets.Assembly)]
public sealed class HasModulesAttribute(Type registration) : Attribute
{
    public Type Registration => registration;
}
