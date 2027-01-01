namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using HPD.Environment.Sandboxing.Network;

/// <summary>
/// The only way out of one sandbox: a program in it (<c>hpd-sandbox-relay</c>) listens, and hands every connection through its input and
/// output to this side, which passes it to the filter. An AppContainer without a network capability, and a container without a network, reach nothing but their own programs, so
/// when the relay ends there is no way out at all.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsNetworkRelay : IDisposable
{
    private const string Resource = "hpd-sandbox-relay.exe";
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly WindowsSandboxWorkspace? _folder;
    private readonly WindowsRestrictedProcess _process;
    private volatile bool _ended;

    private WindowsNetworkRelay(WindowsSandboxWorkspace? folder, WindowsRestrictedProcess process, int port) =>
        (_folder, _process, Port) = (folder, process, port);

    /// <summary>Where the programs in the sandbox reach the filter.</summary>
    public int Port { get; }

    public bool Ended => _ended;

    /// <summary>Puts the program into a folder that is not there yet, and gives the folder.</summary>
    public static string PutProgram(string folder)
    {
        Directory.CreateDirectory(folder);
        using var file = File.Open(Path.Combine(folder, Resource), FileMode.CreateNew, FileAccess.Write);
        using var carried = typeof(WindowsNetworkRelay).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"The library was built without {Resource}.");
        carried.CopyTo(file);
        return folder;
    }

    public static async Task<WindowsNetworkRelay> StartAsync(
        WindowsAppContainerProfile profile, int filterPort, CancellationToken cancellationToken)
    {
        var folder = WindowsSandboxWorkspace.Create(profile.Sid);
        try { return await StartAsync(profile, PutProgram(Path.Combine(folder.Path, "way-out")), folder.Path, folder, filterPort, cancellationToken).ConfigureAwait(false); }
        catch
        {
            Delete(folder);
            throw;
        }
    }

    /// <param name="programs">The folder that <see cref="PutProgram"/> gave, which the container was made to read.</param>
    /// <param name="temporary">Where it may write.</param>
    public static Task<WindowsNetworkRelay> StartAsync(
        WindowsContainer container, string programs, string temporary, int filterPort, CancellationToken cancellationToken) =>
        StartAsync(container, programs, temporary, null, filterPort, cancellationToken);

    private static async Task<WindowsNetworkRelay> StartAsync(WindowsConfinement sandbox, string programs, string temporary,
        WindowsSandboxWorkspace? own, int filterPort, CancellationToken cancellationToken)
    {
        WindowsRestrictedProcess? process = null;
        try
        {
            string program = Path.Combine(programs, Resource);
            process = WindowsRestrictedProcess.Start(null, program, $"\"{program}\"", programs,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["SystemRoot"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows),
                    ["LOCALAPPDATA"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    ["PATH"] = System.Environment.SystemDirectory,
                    ["TEMP"] = temporary,
                    ["TMP"] = temporary,
                },
                confinement: sandbox);
            _ = process.StandardError!.CopyToAsync(Stream.Null, CancellationToken.None);

            byte[] port = new byte[4];
            Stream output = process.StandardOutput;
            // A pipe's read cannot be cancelled, but it ends with the process.
            await Task.Run(() => output.ReadExactly(port), CancellationToken.None).WaitAsync(StartLimit, cancellationToken).ConfigureAwait(false);

            var relay = new WindowsNetworkRelay(own, process, BitConverter.ToInt32(port));
            new Thread(() => relay.Carry(filterPort)) { IsBackground = true, Name = "hpd-sandbox-relay" }.Start();
            return relay;
        }
        catch (Exception error)
        {
            process?.Dispose();
            if (error is TimeoutException or EndOfStreamException)
                throw new InvalidOperationException("The sandbox's way to the internet did not start.", error);
            throw;
        }
    }

    private void Carry(int filterPort)
    {
        try
        {
            new ConnectionCarrier(_process.StandardOutput, _process.StandardInput, async () =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, filterPort).ConfigureAwait(false);
                    return socket;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }).Run();
        }
        catch (InvalidDataException)
        {
            // Whatever speaks there now is not the relay.
        }
        finally
        {
            _ended = true;
            _process.StopProcessTree();
        }
    }

    public void Dispose()
    {
        _process.Dispose();
        Delete(_folder);
    }

    private static void Delete(WindowsSandboxWorkspace? folder)
    {
        try { folder?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
