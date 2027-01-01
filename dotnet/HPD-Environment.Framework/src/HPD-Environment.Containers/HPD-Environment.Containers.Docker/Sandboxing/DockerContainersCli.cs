namespace HPD.Environment.Containers.Docker;

using System.Diagnostics;
using System.Text;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Container;

internal static class DockerContainersCli
{
    public static string ResolvePath(
        DockerContainersProviderOptions options)
    {
        string[] candidates = string.IsNullOrWhiteSpace(
            options.DockerCliPath)
            ? OperatingSystem.IsWindows()
                ? [
                    InProgramFiles(@"Docker\Docker\resources\bin\docker.exe"),
                    // Installed for this user only.
                    Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), @"Programs\DockerDesktop\resources\bin\docker.exe"),
                    InProgramFiles(@"Docker\docker.exe"),
                    Path.Combine(System.Environment.SystemDirectory, "docker.exe"),
                ]
                : ["/usr/local/bin/docker", "/opt/homebrew/bin/docker", "/usr/bin/docker"]
            : [Path.GetFullPath(options.DockerCliPath)];
        return candidates.FirstOrDefault(File.Exists) ??
            throw new InvalidOperationException(
                $"DockerContainers.DockerCliUnavailable: the Docker command line was not found at {string.Join(", ", candidates)}. Install it there, or set DockerCliPath.");
    }

    public static string InProgramFiles(string path) =>
        Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), path);

    /// <summary>
    /// Gives the program nothing of this process's environment but what every program needs, and <paramref name="home"/> as the user's folder, so
    /// that the user's own settings and logins for the engine are not used.
    /// </summary>
    public static void SetEnvironment(ProcessStartInfo start, string home)
    {
        start.Environment.Clear();
        if (!OperatingSystem.IsWindows())
        {
            start.Environment["PATH"] = "/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin";
            start.Environment["HOME"] = home;
            return;
        }

        string windows = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        start.Environment["PATH"] = System.Environment.SystemDirectory;
        start.Environment["SystemRoot"] = windows;
        start.Environment["ProgramFiles"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles);
        start.Environment["ProgramData"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData);
        start.Environment["USERPROFILE"] = home;
        start.Environment["TEMP"] = start.Environment["TMP"] = home;
    }

    /// <summary>The configured socket, or the only one at a well-known place.</summary>
    public static string ResolveEngineSocket(DockerContainersProviderOptions options) =>
        new DockerCompatibleEngineProbe(options).ResolveSocketPath();

    public static IReadOnlyList<string> EngineArguments(
        string? socketPath,
        IEnumerable<string> arguments)
    {
        var result = new List<string>();
        if (socketPath is not null)
        {
            result.Add("--host");
            result.Add(EngineSocket.Address(socketPath));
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
        Func<Stream, CancellationToken, Task>? input = null,
        Func<Stream, CancellationToken, Task>? output = null)
    {
        using var process = Start(options, socketPath, arguments, withInput: input is not null);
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
        return (await stdout.ConfigureAwait(false)).Trim();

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

    /// <summary>
    /// Runs a command that carries a connection on its standard input and output, and ends when its input does.
    /// </summary>
    /// <param name="first">What it gets ahead of the connection's own bytes.</param>
    /// <returns>The connection, and, once the command has ended, what it said on its standard error.</returns>
    public static async Task<(CarriedConnection Connection, Task<string> Said)> ConnectAsync(
        DockerContainersProviderOptions options, string? socketPath, IReadOnlyList<string> arguments, ReadOnlyMemory<byte> first,
        CancellationToken cancellationToken)
    {
        var process = Start(options, socketPath, arguments, withInput: true);
        var said = process.StandardError.ReadToEndAsync(CancellationToken.None);
        Stream input = process.StandardInput.BaseStream, output = process.StandardOutput.BaseStream;
        var connection = new CarriedConnection(output.ReadAsync, WriteAsync, CloseAsync);
        try
        {
            await connection.WriteAsync(first, cancellationToken).ConfigureAwait(false);
            return (connection, said);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            await input.WriteAsync(bytes, token).ConfigureAwait(false);
            await input.FlushAsync(token).ConfigureAwait(false);
        }

        async Task CloseAsync()
        {
            try
            {
                input.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static Process Start(
        DockerContainersProviderOptions options, string? socketPath, IReadOnlyList<string> arguments, bool withInput)
    {
        string docker = ResolvePath(options);
        var start = new ProcessStartInfo
        {
            FileName = docker,
            RedirectStandardInput = withInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = options.WorkloadStateRoot ??
                Path.GetTempPath(),
        };
        SetEnvironment(start, start.WorkingDirectory);
        if (socketPath is not null)
            start.Environment["DOCKER_HOST"] = EngineSocket.Address(socketPath);
        foreach (string argument in
                 EngineArguments(socketPath, arguments))
        {
            start.ArgumentList.Add(argument);
        }
        Directory.CreateDirectory(start.WorkingDirectory);

        return Process.Start(start) ??
            throw new InvalidOperationException(
                "DockerContainers.DockerCliStartFailed: the Docker CLI process did not start.");
    }
}
