namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using HPD.Environment.Sandboxing.Network;

/// <summary>
/// The only way out of one AppContainer: a program in it (<c>hpd-sandbox-relay</c>) listens, and hands every connection through its input and
/// output to this side, which passes it to the filter. An AppContainer without a network capability reaches nothing but its own programs, so
/// when the relay ends there is no way out at all.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsNetworkRelay : IDisposable
{
    private const string Resource = "hpd-sandbox-relay.exe";
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly WindowsSandboxWorkspace _folder;
    private readonly WindowsRestrictedProcess _process;
    private volatile bool _ended;

    private WindowsNetworkRelay(WindowsSandboxWorkspace folder, WindowsRestrictedProcess process, int port) =>
        (_folder, _process, Port) = (folder, process, port);

    /// <summary>Where the programs in the AppContainer reach the filter.</summary>
    public int Port { get; }

    public bool Ended => _ended;

    public static async Task<WindowsNetworkRelay> StartAsync(
        WindowsAppContainerProfile profile, int filterPort, CancellationToken cancellationToken)
    {
        var folder = WindowsSandboxWorkspace.Create(profile.Sid);
        WindowsRestrictedProcess? process = null;
        try
        {
            string program = Path.Combine(folder.Path, Resource);
            await using (var file = File.Open(program, FileMode.CreateNew, FileAccess.Write))
            await using (var carried = typeof(WindowsNetworkRelay).Assembly.GetManifestResourceStream(Resource)
                ?? throw new InvalidOperationException($"The library was built without {Resource}."))
                await carried.CopyToAsync(file, cancellationToken).ConfigureAwait(false);

            process = WindowsRestrictedProcess.Start(null, program, $"\"{program}\"", folder.Path,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["SystemRoot"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows),
                    ["LOCALAPPDATA"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    ["PATH"] = System.Environment.SystemDirectory,
                    ["TEMP"] = folder.Path,
                    ["TMP"] = folder.Path,
                },
                appContainer: profile);
            _ = process.StandardError!.CopyToAsync(Stream.Null, CancellationToken.None);

            byte[] port = new byte[4];
            Stream output = process.StandardOutput;
            // A pipe's read cannot be cancelled, but it ends with the process.
            await Task.Run(() => output.ReadExactly(port), CancellationToken.None).WaitAsync(StartLimit, cancellationToken).ConfigureAwait(false);

            var relay = new WindowsNetworkRelay(folder, process, BitConverter.ToInt32(port));
            new Thread(() => relay.Carry(filterPort)) { IsBackground = true, Name = "hpd-sandbox-relay" }.Start();
            return relay;
        }
        catch (Exception error)
        {
            process?.Dispose();
            Delete(folder);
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

    private static void Delete(WindowsSandboxWorkspace folder)
    {
        // Windows keeps a program's file for a moment after the program has ended.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                folder.Dispose();
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 20)
                    return;
                Thread.Sleep(50);
            }
        }
    }
}
