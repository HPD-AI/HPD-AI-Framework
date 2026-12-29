namespace HPD.Environment.Containers.Docker;

using System.Diagnostics;
using System.Text;

internal static class DockerContainersCli
{
    public static string ResolvePath(
        DockerContainersProviderOptions options)
    {
        string[] candidates = string.IsNullOrWhiteSpace(
            options.DockerCliPath)
            ?
            [
                "/usr/local/bin/docker",
                "/opt/homebrew/bin/docker",
                "/usr/bin/docker",
            ]
            : [Path.GetFullPath(options.DockerCliPath)];
        return candidates.FirstOrDefault(File.Exists) ??
            throw new InvalidOperationException(
                "DockerContainers.DockerCliUnavailable: configure DockerCliPath or install the Docker CLI in a supported location.");
    }

    public static string? ResolveEngineSocket(
        DockerContainersProviderOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.EngineSocketPath))
        {
            return null;
        }
        string socket = Path.GetFullPath(options.EngineSocketPath);
        if (!File.Exists(socket))
        {
            throw new InvalidOperationException(
                $"DockerContainers.EngineSocketUnavailable: '{socket}' does not exist.");
        }
        return socket;
    }

    public static IReadOnlyList<string> EngineArguments(
        string? socketPath,
        IEnumerable<string> arguments)
    {
        var result = new List<string>();
        if (socketPath is not null)
        {
            result.Add("--host");
            result.Add($"unix://{socketPath}");
        }
        result.AddRange(arguments);
        return result;
    }

    /// <param name="input">Writes the command's standard input.</param>
    /// <param name="output">Reads its standard output, which is then not returned.</param>
    public static async ValueTask<string> RunAsync(
        DockerContainersProviderOptions options,
        string? socketPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool includeStandardError = false,
        Func<Stream, CancellationToken, Task>? input = null,
        Func<Stream, CancellationToken, Task>? output = null)
    {
        string docker = ResolvePath(options);
        var start = new ProcessStartInfo
        {
            FileName = docker,
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = options.WorkloadStateRoot ??
                Path.GetTempPath(),
        };
        start.Environment.Clear();
        start.Environment["PATH"] =
            "/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin";
        start.Environment["HOME"] =
            options.WorkloadStateRoot ?? Path.GetTempPath();
        if (socketPath is not null)
        {
            start.Environment["DOCKER_HOST"] =
                $"unix://{socketPath}";
        }
        foreach (string argument in
                 EngineArguments(socketPath, arguments))
        {
            start.ArgumentList.Add(argument);
        }
        Directory.CreateDirectory(start.WorkingDirectory);

        using var process = new Process
        {
            StartInfo = start,
        };
        if (!process.Start())
        {
            throw new InvalidOperationException(
                "DockerContainers.DockerCliStartFailed: the Docker CLI process did not start.");
        }
        Task<string> stderr =
            process.StandardError.ReadToEndAsync(cancellationToken);
        using var deadline =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
        deadline.CancelAfter(timeout);
        Task sent = input is null ? Task.CompletedTask : SendAsync();
        Task<string> stdout = output is null
            ? process.StandardOutput.ReadToEndAsync(deadline.Token)
            : ReceiveAsync();
        try
        {
            await process.WaitForExitAsync(deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            throw;
        }
        string error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            if (error.Length > 1024)
            {
                error = error[..1024];
            }
            throw new InvalidOperationException(
                $"DockerContainers.DockerEngineOperationFailed: Docker exited with code {process.ExitCode}: {error.Trim()}");
        }
        // Only now: when the command failed, that is why these did.
        await sent.ConfigureAwait(false);
        string text = await stdout.ConfigureAwait(false);
        return includeStandardError
            ? (text.Trim() + "\n" + error.Trim()).Trim()
            : text.Trim();

        async Task SendAsync()
        {
            await using Stream stream = process.StandardInput.BaseStream;
            await input(stream, deadline.Token).ConfigureAwait(false);
        }

        async Task<string> ReceiveAsync()
        {
            Stream stream = process.StandardOutput.BaseStream;
            try
            {
                await output(stream, deadline.Token).ConfigureAwait(false);
            }
            finally
            {
                // The command would otherwise wait for a reader that has stopped.
                await stream.CopyToAsync(Stream.Null, deadline.Token).ConfigureAwait(false);
            }
            return string.Empty;
        }
    }

    public static string ContainerName(
        string executionUnitId)
    {
        string identity = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(executionUnitId)))
            .ToLowerInvariant()[..24];
        return $"hpd-sandbox-{identity}";
    }
}
