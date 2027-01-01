namespace HPD.Environment.Containers.Docker;

using System.IO.Pipes;
using System.Net.Sockets;

/// <summary>
/// Where a container engine on this machine listens: a Unix socket, or on Windows a named pipe (<c>\\.\pipe\docker_engine</c>). Both are a path.
/// </summary>
internal static class EngineSocket
{
    private const string Pipes = @"\\.\pipe\";

    /// <summary>The usual places, those of this user first.</summary>
    public static IReadOnlyList<string> WellKnown()
    {
        if (OperatingSystem.IsWindows())
            return WellKnownPipes(Exists);

        string user = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        string? runtime = System.Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return
        [
            Path.Combine(user, ".docker", "run", "docker.sock"),
            .. string.IsNullOrWhiteSpace(runtime)
                ? Array.Empty<string>()
                : [Path.Combine(runtime, "docker.sock"), Path.Combine(runtime, "podman", "podman.sock")],
            "/var/run/docker.sock",
            "/run/docker.sock",
        ];
    }

    /// <summary>
    /// The pipes of Docker Desktop's and Podman's engine for Linux containers. Either also listens on <c>docker_engine</c>, which can as well be an
    /// engine for Windows containers, and counts only without them.
    /// </summary>
    internal static IReadOnlyList<string> WellKnownPipes(Func<string, bool> exists)
    {
        string[] linux = [Pipes + "dockerDesktopLinuxEngine", Pipes + "podman-machine-default"];
        return linux.Any(exists) ? linux : [Pipes + "docker_engine"];
    }

    public static bool IsPipe(string path) => path.StartsWith(Pipes, StringComparison.OrdinalIgnoreCase);

    // To look at a pipe by its name would connect to it, and take a turn of its server.
    public static bool Exists(string path) =>
        IsPipe(path) ? OperatingSystem.IsWindows() && Directory.EnumerateFiles(Pipes).Contains(path, StringComparer.OrdinalIgnoreCase) : File.Exists(path);

    /// <summary>The address as the Docker command line takes it.</summary>
    public static string Address(string path) => IsPipe(path) ? "npipe://" + path.Replace('\\', '/') : "unix://" + path;

    public static async ValueTask<Stream> ConnectAsync(string path, CancellationToken cancellationToken)
    {
        if (IsPipe(path))
        {
            var pipe = new NamedPipeClientStream(".", path[Pipes.Length..], PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
