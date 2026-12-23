namespace HPD.ML.NeuralNetworks;

using System.ComponentModel;

/// <summary>Collects the parts of a module. Only generated code uses it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleParts
{
    private string _prefix = "";

    internal ModuleParts() { }

    internal List<(string Name, Stored Stored)> Found { get; } = [];

    // A field may be null, such as a layer that only some settings ask for.
    public void Add(string name, Stored? stored)
    {
        if (stored is not null)
            Found.Add((_prefix + name, stored));
    }

    public void Add(string name, Module? module)
    {
        string outer = _prefix;
        _prefix += name + ".";
        module?.Describe(this);
        _prefix = outer;
    }

    public void Add(string name, IEnumerable<Module?>? modules)
    {
        foreach (var (i, module) in (modules ?? []).Index())
            Add($"{name}[{i}]", module);
    }
}
