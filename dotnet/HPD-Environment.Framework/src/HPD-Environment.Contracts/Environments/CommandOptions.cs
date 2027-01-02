using System.Text;

namespace HPD.Environment.Contracts;

/// <summary>How <see cref="AgentEnvironmentExtensions"/> runs a command. What is left out has a good default.</summary>
public sealed record CommandOptions
{
    /// <summary>A path as in <see cref="AgentEnvironmentExtensions.ResolvePath"/>; null for the folder the agent works in.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>What the program reads; null for nothing. For a program that stays, write it with <see cref="RunningCommand.WriteAsync"/>.</summary>
    public string? Input { get; init; }

    /// <summary>Variables of the program besides those its sandbox has; null takes one away.</summary>
    public IReadOnlyDictionary<string, string?> Variables { get; init; } = new Dictionary<string, string?>();

    /// <summary>
    /// When the program is ended. Null is two minutes for <c>RunAsync</c> and no limit for <c>StartAsync</c>;
    /// <see cref="Timeout.InfiniteTimeSpan"/> is no limit for both.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>How much is kept of each of the two outputs: the beginning with <c>RunAsync</c>, the end with <c>StartAsync</c>.</summary>
    public int MaxOutputBytes { get; init; } = 1_048_576;
}

/// <summary>How a command ended, and what it wrote.</summary>
public sealed record CommandResult
{
    public required ProcessCompletionKind Ended { get; init; }

    /// <summary>Null unless the program ended by itself.</summary>
    public int? ExitCode { get; init; }

    public string Output { get; init; } = "";

    public string Error { get; init; } = "";

    /// <summary>A part of what it wrote is left out, because it was more than <see cref="CommandOptions.MaxOutputBytes"/>.</summary>
    public bool Truncated { get; init; }

    /// <summary>The program ended, and the rest of its output did not arrive in time.</summary>
    public bool OutputIncomplete { get; init; }

    /// <summary>What the environment has to say, such as why the program did not start.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>It ended by itself, with exit code 0.</summary>
    public bool Succeeded => Ended is ProcessCompletionKind.Completed;

    internal static CommandResult Of(ProcessInvocationResult result) => new()
    {
        Ended = result.CompletionKind,
        ExitCode = result.CompletionKind is ProcessCompletionKind.Completed or ProcessCompletionKind.Exited ? result.ExitCode : null,
        Output = Text(result.Output.Stdout),
        Error = Text(result.Output.Stderr),
        Truncated = result.Output.Stdout.Truncated || result.Output.Stderr.Truncated,
        OutputIncomplete = result.Output.OutputDrainTimedOut,
        Notes = [.. result.Diagnostics.Where(static one => one.Severity >= DiagnosticSeverity.Warning).Select(static one => one.Message).OfType<string>()],
    };

    private static string Text(ProcessStreamOutput stream) => OutputText.Read(stream.CapturedBytes.Span, endsCut: stream.Truncated, beginsCut: false);
}

/// <summary>Output as text. A sign that the limit has cut apart is left out.</summary>
internal static class OutputText
{
    public static string Read(ReadOnlySpan<byte> bytes, bool endsCut, bool beginsCut)
    {
        if (beginsCut)
        {
            int next = 0;
            while (next < bytes.Length && next < 3 && (bytes[next] & 0xC0) == 0x80)
                next++;
            bytes = bytes[next..];
        }

        if (!endsCut)
            return Encoding.UTF8.GetString(bytes);
        char[] text = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        return new string(text, 0, Encoding.UTF8.GetDecoder().GetChars(bytes, text, flush: false));
    }
}
