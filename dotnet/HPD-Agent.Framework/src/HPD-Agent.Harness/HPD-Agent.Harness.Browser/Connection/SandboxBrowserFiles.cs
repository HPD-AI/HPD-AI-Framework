using System.Collections.Concurrent;
using System.Text;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>
/// Files in the temporary folder of a browser's sandbox, moved by commands that run beside the browser. So they move the same way on this
/// machine, in a container and in a virtual machine, and the browser needs none of the agents' folders.
/// </summary>
/// <param name="windows">The sandbox is one of Windows, and not of Linux or macOS.</param>
internal sealed class SandboxBrowserFiles(IAgentEnvironmentAccess sandbox, bool windows) : IBrowserFiles
{
    private const int Missing = 44;
    private readonly ConcurrentDictionary<string, bool> _folders = new(StringComparer.Ordinal);

    public async ValueTask<string> CreateFolderAsync(CancellationToken cancellationToken = default)
    {
        using var output = new MemoryStream();
        // On Windows each process has a temporary folder of its own; what the sandbox's processes share is its app folder.
        await RunAsync(
            """folder=$(mktemp -d "${TMPDIR:-/tmp}/hpd-files-XXXXXX") && cd "$folder" && pwd -P""",
            "$folder = [IO.Path]::Combine($env:LOCALAPPDATA, 'hpd-files-' + [Guid]::NewGuid().ToString('N')); [void][IO.Directory]::CreateDirectory($folder); $bytes = [Text.Encoding]::UTF8.GetBytes($folder); [Console]::OpenStandardOutput().Write($bytes, 0, $bytes.Length)",
            "", null, output, cancellationToken).ConfigureAwait(false);
        var folder = Encoding.UTF8.GetString(output.ToArray()).TrimEnd('\n');
        _folders[folder] = true;
        return folder;
    }

    public async ValueTask WriteAsync(string path, Stream content, CancellationToken cancellationToken = default) =>
        await RunAsync("""cat > "$1" """, "$file = [IO.File]::Create($env:HPD_FILE); [Console]::OpenStandardInput().CopyTo($file); $file.Dispose()",
            Check(path), content, null, cancellationToken).ConfigureAwait(false);

    public async ValueTask ReadAsync(string path, Stream into, CancellationToken cancellationToken = default)
    {
        if (await RunAsync($"""[ -f "$1" ] || exit {Missing}; exec cat "$1" """,
                $"if (-not [IO.File]::Exists($env:HPD_FILE)) {{ exit {Missing} }}; $file = [IO.File]::OpenRead($env:HPD_FILE); $file.CopyTo([Console]::OpenStandardOutput()); $file.Dispose()",
                Check(path), null, into, cancellationToken).ConfigureAwait(false) == Missing)
            throw new FileNotFoundException("The browser has no such file.", path);
    }

    public async ValueTask DeleteFolderAsync(string folder, CancellationToken cancellationToken = default)
    {
        if (_folders.TryRemove(folder, out _))
            await RunAsync("""rm -rf -- "$1" """, "[IO.Directory]::Delete($env:HPD_FILE, $true)", folder, null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A name directly in a folder that was made here; a file's name can come from a page.</summary>
    private string Check(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 && _folders.ContainsKey(path[..slash]) && path[(slash + 1)..] is var name and not ("" or "." or "..") && !name.Contains('\0')
            && !(windows && name.AsSpan().ContainsAny('\\', ':'))
            ? path
            : throw new ArgumentException($"'{path}' is not in a folder made for the browser.", nameof(path));
    }

    /// <returns>0, or <see cref="Missing"/>.</returns>
    private async Task<int> RunAsync(string script, string onWindows, string argument, Stream? input, Stream? output, CancellationToken cancellationToken)
    {
        var commands = sandbox.Commands ?? throw new InvalidOperationException("The browser's sandbox runs no commands.");
        await using var process = await commands.Processes.StartAsync(new()
        {
            Target = commands.Target,
            Isolation = commands.Isolation,
            Command = windows
                ? new()
                {
                    FileName = "powershell.exe",
                    Arguments = ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command", "$ErrorActionPreference = 'Stop'; " + onWindows],
                    Environment = new Dictionary<string, string?> { ["HPD_FILE"] = argument },
                }
                : new() { FileName = "/bin/sh", Arguments = ["-c", script, "sh", argument] },
            Io = new()
            {
                StandardInput = input is null ? ProcessInputSpec.None : new() { Kind = ProcessInputKind.Stream },
                StandardOutput = new() { Capture = false, Stream = output is not null },
                StandardError = new() { Capture = true, MaxCapturedBytes = 4096 },
            },
        }, output is null ? null : new Into(output), cancellationToken).ConfigureAwait(false);
        if (input is not null)
        {
            var buffer = new byte[1 << 16];
            try { for (int read; (read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0;) await process.WriteStdinAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false); }
            catch (IOException) { }                   // it ended early; its exit says why
        }

        await process.CloseStdinAsync(cancellationToken).ConfigureAwait(false);
        var result = await process.WaitAsync(cancellationToken).ConfigureAwait(false);
        return result.ExitCode is { } exit and (0 or Missing)
            ? exit
            : throw new IOException($"The browser's files could not be reached: {Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span).Trim()}");
    }

    private sealed class Into(Stream stream) : IProcessOutputSink
    {
        public async ValueTask OnOutputAsync(ProcessOutputChunk chunk, CancellationToken cancellationToken = default)
        {
            if (chunk.Stream == ProcessOutputStream.Stdout) await stream.WriteAsync(chunk.Bytes, cancellationToken).ConfigureAwait(false);
        }
    }
}
