namespace HPD.ML.NeuralNetworks;

using System.Collections;
using System.ComponentModel;

/// <summary>Collects the parts of a module. Only generated code uses it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleParts
{
    private string _prefix = "";

    internal ModuleParts() { }

    internal List<(string Name, Stored Stored)> Found { get; } = [];

    /// <summary>Every layer with its name, at any depth. One that two layers share is here twice.</summary>
    internal List<(string Name, Module Layer)> Layers { get; } = [];

    // A field may be null, such as a layer that only some settings ask for.
    public void Add(string name, Stored? stored)
    {
        if (stored is not null)
            Found.Add((_prefix + name, stored));
    }

    public void Add(string name, Module? module)
    {
        if (module is null)
            return;
        Layers.Add((_prefix + name, module));
        string outer = _prefix;
        _prefix += name + ".";
        module.Describe(this);
        _prefix = outer;
    }

    public void Add(string name, IEnumerable<Module?>? modules)
    {
        foreach (var (i, module) in (modules ?? []).Index())
            Add($"{name}[{i}]", module);
    }

    /// <summary>For a field that can hold anything, such as one of type object.</summary>
    public void Add(string name, object? value)
    {
        if (value is Module module)
            Add(name, module);
        else if (value is Stored stored)
            Add(name, stored);
        else if (HoldsParts(value))
            throw new InvalidOperationException(
                $"'{_prefix}{name}' holds layers or weights in a {value!.GetType().Name}, but its type does not say so, and they would " +
                "not be saved. Give it a type that does, such as Dense[] or List<Dense>.");
    }

    // Only what is already there: a sequence that is made while it is read may never end.
    private static bool HoldsParts(object? value) => value switch
    {
        IDictionary dictionary => HoldsParts(dictionary.Values),
        Array array when array.GetType().GetElementType()!.IsPrimitive => false,
        ICollection or IReadOnlyCollection<object> => ((IEnumerable)value).Cast<object?>().Any(o => o is Module or Stored || HoldsParts(o)),
        _ => false
    };
}
