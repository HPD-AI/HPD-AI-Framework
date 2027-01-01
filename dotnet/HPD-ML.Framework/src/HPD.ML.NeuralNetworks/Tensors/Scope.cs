namespace HPD.ML.NeuralNetworks;

using System.ComponentModel;

/// <summary>
/// One call of a module while a computation is recorded. Every tensor keeps the one it was made in, so that the layers
/// of a network can still be told apart in the graph.
/// </summary>
/// <param name="module">The module that is called.</param>
/// <param name="parent">The call it is made in, or null for a call outside all others.</param>
/// <param name="call">How many times this module was called in the parent before this call.</param>
/// <param name="network">The network whose training step is recorded, or null.</param>
internal sealed class Scope(Module module, Scope? parent, int call, Module? network)
{
    [ThreadStatic]
    private static Scope? _current;

    [ThreadStatic]
    private static bool _backward;

    private Dictionary<Module, int>? _calls;
    private string? _name;

    /// <summary>The call that is being recorded, or null outside all of them.</summary>
    public static Scope? Current { get => _current; set => _current = value; }

    /// <summary>Whether what is recorded now computes a gradient.</summary>
    public static bool InBackward { get => _backward; set => _backward = value; }

    public Module Module => module;
    public Scope? Parent => parent;
    public int Call => call;

    /// <summary>
    /// The name of the module as its weights are saved under it, such as "blocks[0].attention", and "" for the network
    /// itself. A layer that is held under two names has the first one. One that no module around the call holds is named
    /// after its type.
    /// </summary>
    public string Name => _name ??= FindName();

    /// <summary>A new call of a module, made where the recording is now.</summary>
    public static Scope Next(Module module)
    {
        var parent = _current;
        var recording = Recording.Current;
        IDictionary<Module, int>? calls = parent is null ? recording?.Calls : parent._calls ??= [];
        int call = 0;
        if (calls is not null)
        {
            calls.TryGetValue(module, out call);
            calls[module] = call + 1;
        }
        return new(module, parent, call, recording?.Network);
    }

    private string FindName()
    {
        for (var around = parent; around is not null; around = around.Parent)
        {
            if (around.Module == module)
                return around.Name;
            if (around.Module.NameOf(module) is { } name)
                return Under(around.Name, name);
        }
        if (module != network && network?.NameOf(module) is { } own)
            return own;
        return parent is null ? "" : Under(parent.Name, module.GetType().Name);

        static string Under(string outer, string name) => outer.Length == 0 ? name : outer + "." + name;
    }

    public override string ToString() => $"{Name}#{Call}";
}

/// <summary>Leaves a call of a module again. Only the library and the code that the build writes use it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct ScopeExit : IDisposable
{
    private readonly Scope? _scope;
    private readonly bool _backward;

    private ScopeExit(Scope? scope, bool backward)
    {
        (_scope, _backward) = (Scope.Current, Scope.InBackward);
        (Scope.Current, Scope.InBackward) = (scope, backward);
    }

    /// <summary>Enters a call of a module. Every Forward does, around its Compute.</summary>
    public static ScopeExit Enter(Module module) => new(Scope.Next(module), Scope.InBackward);

    /// <summary>Records what stands in for a tensor, or moves it, where the tensor was recorded.</summary>
    internal static ScopeExit As(Tensor tensor) => new(tensor.Scope, tensor.IsBackward);

    /// <summary>Records the gradient of a tensor: backwards, in the call that made the tensor.</summary>
    internal static ScopeExit Undoing(Tensor tensor) => new(tensor.Scope, backward: true);

    /// <summary>Records outside every call.</summary>
    internal static ScopeExit Outside() => new(null, backward: false);

    /// <summary>Goes back to where the recording was before.</summary>
    public void Dispose() => (Scope.Current, Scope.InBackward) = (_scope, _backward);
}
