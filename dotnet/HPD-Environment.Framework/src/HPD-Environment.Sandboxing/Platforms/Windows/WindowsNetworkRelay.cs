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
    public const string FileName = "hpd-sandbox-relay.exe";
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly WindowsRestrictedProcess _process;
    private volatile bool _ended;

    private WindowsNetworkRelay(WindowsRestrictedProcess process, int port) => (_process, Port) = (process, port);

    /// <summary>Where the programs in the sandbox reach the filter.</summary>
    public int Port { get; }

    public bool Ended => _ended;

    /// <summary>Where it is. It comes with the package, and an application may have signed it.</summary>
    internal static string? Find(string? directory = null)
    {
        directory ??= AppContext.BaseDirectory;
        return new[] { Path.Combine(directory, "runtimes", "win", "native", FileName), Path.Combine(directory, FileName) }.FirstOrDefault(File.Exists);
    }

    /// <summary>Puts a copy into a folder that is not there yet, and gives the folder. A sandbox cannot read the application's own.</summary>
    public static string PutProgram(string folder)
    {
        string program = Find() ?? throw new FileNotFoundException(
            $"{FileName} is missing beside the application ({AppContext.BaseDirectory}). It comes with the package HPD-Environment.Sandboxing, and sandboxes on Windows need it.");
        Directory.CreateDirectory(folder);
        File.Copy(program, Path.Combine(folder, FileName));
        return folder;
    }

    /// <summary>Starts the program, which with a port connects to that and without one is the way out.</summary>
    internal static WindowsRestrictedProcess StartProgram(WindowsConfinement sandbox, string programs, string temporary, string? port = null)
    {
        string program = Path.Combine(programs, FileName);
        return WindowsRestrictedProcess.Start(null, program, port is null ? $"\"{program}\"" : $"\"{program}\" {port}", programs,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SystemRoot"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows),
                ["LOCALAPPDATA"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                ["PATH"] = System.Environment.SystemDirectory,
                ["TEMP"] = temporary,
                ["TMP"] = temporary,
            },
            confinement: sandbox);
    }

    /// <param name="programs">The folder that <see cref="PutProgram"/> gave, which the sandbox can read.</param>
    /// <param name="temporary">Where it may write.</param>
    public static async Task<WindowsNetworkRelay> StartAsync(
        WindowsConfinement sandbox, string programs, string temporary, int filterPort, CancellationToken cancellationToken)
    {
        WindowsRestrictedProcess? process = null;
        try
        {
            process = StartProgram(sandbox, programs, temporary);
            _ = process.StandardError!.CopyToAsync(Stream.Null, CancellationToken.None);

            byte[] port = new byte[4];
            Stream output = process.StandardOutput;
            // A pipe's read cannot be cancelled, but it ends with the process.
            await Task.Run(() => output.ReadExactly(port), CancellationToken.None).WaitAsync(StartLimit, cancellationToken).ConfigureAwait(false);

            var relay = new WindowsNetworkRelay(process, BitConverter.ToInt32(port));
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

    public void Dispose() => _process.Dispose();
}
