namespace HPD.ML.AspNetCore;

using HPD.ML.Runtime;

/// <summary>What an application serves: its models, the runtime's limits and the web's own.</summary>
public sealed class HPDMLBuilder
{
    internal List<(string Name, string Path, bool Pinned)> Models { get; } = [];

    /// <summary>The limits of the runtime.</summary>
    public ModelRuntimeOptions Runtime { get; set; } = new();

    /// <summary>The most bytes that one request may send, files included.</summary>
    public long MaxRequestBytes { get; set; } = 16 << 20;

    /// <summary>
    /// The folder that the model management addresses load from. They take the name of a file in it, never a path.
    /// </summary>
    public string? ModelFolder { get; set; }

    /// <summary>Loads a model when the application starts. The application does not start if it cannot be loaded.</summary>
    public HPDMLBuilder AddModel(string name, string path, bool pinned = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (name.Contains('/') || Models.Any(m => m.Name == name))
            throw new ArgumentException($"A model needs a name of its own without '/', not '{name}'.", nameof(name));
        Models.Add((name, path, pinned));
        return this;
    }
}
