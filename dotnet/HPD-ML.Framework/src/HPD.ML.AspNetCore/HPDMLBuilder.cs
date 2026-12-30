namespace HPD.ML.AspNetCore;

using HPD.ML.Runtime;

/// <summary>What an application serves: its models, the runtime's limits and the web's own.</summary>
public sealed class HPDMLBuilder
{
    internal List<(string Name, string Path, ModelLoadOptions Options)> Models { get; } = [];

    /// <summary>The limits of the runtime.</summary>
    public ModelRuntimeOptions Runtime { get; set; } = new();

    /// <summary>The most bytes that one request may send, files included.</summary>
    public long MaxRequestBytes { get; set; } = 16 << 20;

    /// <summary>
    /// The folder that the model management addresses load from. They take the name of a file in it, never a path.
    /// </summary>
    public string? ModelFolder { get; set; }

    /// <summary>
    /// Loads a model when the application starts. The application does not start if it cannot be loaded. A name that is
    /// added already takes further versions with a share or as a shadow.
    /// </summary>
    public HPDMLBuilder AddModel(string name, string path, ModelLoadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        options ??= new();
        bool beside = options.Share is not null || options.Shadow;
        if (name.Contains('/') || Models.Any(m => m.Name == name) != beside)
            throw new ArgumentException(beside
                ? $"Add the version that serves as '{name}' before one with a share or a shadow."
                : $"A model needs a name of its own without '/', not '{name}'.", nameof(name));
        Models.Add((name, path, options));
        return this;
    }
}
