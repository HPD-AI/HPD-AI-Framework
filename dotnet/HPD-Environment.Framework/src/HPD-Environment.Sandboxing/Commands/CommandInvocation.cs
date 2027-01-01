namespace HPD.Environment.Sandboxing;

/// <summary>
/// Structured process invocation before platform process-isolation wrapping.
/// </summary>
public sealed record CommandInvocation(
    string FileName,
    IReadOnlyList<string> ArgumentList)
{
    public string? WorkingDirectory { get; init; }

    /// <summary>The ports of 127.0.0.1 it offers outside its sandbox, see <see cref="SandboxPorts"/>.</summary>
    public IReadOnlyList<int> Ports { get; init; } = [];

    public static CommandInvocation From(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        return new CommandInvocation(fileName, arguments.ToArray())
        {
            WorkingDirectory = workingDirectory
        };
    }
}
