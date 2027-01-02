using System.Text;
using HPD.Environment.Contracts;

namespace HPD.Environment.Sandboxing;

/// <summary>
/// Tells a program that could not be started in its sandbox from one that ran and failed. Whoever should have started it says so, as the only
/// thing in the program's error output: <c>hpd-sandbox-init</c> on Linux, <c>sandbox-exec</c> on macOS.
/// </summary>
internal sealed class StartFailure
{
    private const string Linux = "hpd-sandbox-init: could not start ", MacOS = "sandbox-exec: execvp() of ";
    private readonly byte[] _beginning = new byte[4096];
    private int _length;
    private bool _more;

    /// <summary>Another piece of the error output.</summary>
    public void Add(ReadOnlySpan<byte> piece)
    {
        int taken = Math.Min(piece.Length, _beginning.Length - _length);
        piece[..taken].CopyTo(_beginning.AsSpan(_length));
        _length += taken;
        _more |= taken < piece.Length;
    }

    /// <summary>Why the program did not start; null when it did.</summary>
    public string? Read(int? exitCode)
    {
        if (_more || exitCode is not (126 or 127 or 71))
            return null;
        string said = Encoding.UTF8.GetString(_beginning, 0, _length).TrimEnd();
        string? start = said.StartsWith(Linux, StringComparison.Ordinal) ? Linux : said.StartsWith(MacOS, StringComparison.Ordinal) ? MacOS : null;
        return start is null || said.Contains('\n') ? null : $"The program could not be started: {said[start.Length..]}";
    }

    /// <summary>The result of a program that did not start; <paramref name="result"/> itself when it did.</summary>
    public ProcessInvocationResult Apply(ProcessInvocationResult result) =>
        result.CompletionKind is ProcessCompletionKind.Exited && Read(result.ExitCode) is { } why ? Of(result, why) : result;

    public static ProcessInvocationResult Of(ProcessInvocationResult result, string why) => result with
    {
        CompletionKind = ProcessCompletionKind.FailedToStart,
        ExitCode = null,
        // The reason is no output of the program.
        Output = result.Output with { Stdout = new ProcessStreamOutput(), Stderr = new ProcessStreamOutput() },
        Diagnostics =
        [
            .. result.Diagnostics,
            new Condition("ProcessFailedToStart", ConditionStatus.True, "StartFailed", why,
                result.ExitedAt ?? DateTimeOffset.UtcNow, new ResourceGeneration(0), DiagnosticSeverity.Error),
        ],
    };
}
