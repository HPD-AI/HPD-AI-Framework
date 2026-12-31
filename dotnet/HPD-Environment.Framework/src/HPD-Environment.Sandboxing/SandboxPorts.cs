namespace HPD.Environment.Sandboxing;

using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Environment.Sandboxing.Platforms.Linux;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// The ports that processes in a Linux sandbox offer. A sandbox has no network, so <see cref="LinuxSandboxInit"/> makes a Unix socket for each
/// in a folder of the sandbox that only its services and this user can open, and carries what connects there to the port.
/// </summary>
internal static partial class SandboxPorts
{
    /// <summary>The folder inside a sandbox, only for a process that offers ports.</summary>
    public const string InSandbox = "/dev/hpd/ports";

    /// <summary>The same folder outside.</summary>
    /// <param name="privateTemp">The sandbox's directory, see <see cref="SandboxPrivateTemp"/>.</param>
    public static string Folder(string privateTemp) => Path.Combine(privateTemp, "ports");

    public static string Name(int port) => port.ToString(CultureInfo.InvariantCulture);

    [SupportedOSPlatform("linux")]
    public static async Task<Stream> ConnectAsync(string privateTemp, int port, CancellationToken cancellationToken)
    {
        // What runs in the sandbox can put something else at this path, so a link there is not followed. It is also shorter than the path.
        using var file = open(Path.Combine(Folder(privateTemp), Name(port)), PathOnly | CloseOnExec | NoFollow);
        if (file.IsInvalid)
            throw NothingAnswers(port);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint($"/proc/self/fd/{file.DangerousGetHandle()}"), cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException error)
        {
            socket.Dispose();
            throw NothingAnswers(port, error);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return await AnsweredAsync(new NetworkStream(socket, ownsSocket: true), port, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the port answered: one byte comes ahead of what the process itself sends. Closes the connection when it did not.
    /// </summary>
    /// <param name="reason">Completes with why there is no answer when the connection has ended.</param>
    public static async Task<Stream> AnsweredAsync(Stream connection, int port, CancellationToken cancellationToken, Task<string>? reason = null)
    {
        try
        {
            byte[] answer = new byte[1];
            // Not every connection stops a read that is under way; closing it does.
            if (await connection.ReadAsync(answer, cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false) == 1)
                return connection;
            throw NothingAnswers(port, reason: reason is null ? null : await reason.WaitAsync(ReasonLimit, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception error)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            if (error is TimeoutException or IOException { InnerException: SocketException })
                throw NothingAnswers(port, error);
            throw;
        }
    }

    public static IOException NothingAnswers(int port, Exception? error = null, string? reason = null) =>
        new($"Nothing answers at port {port} of the sandbox{(string.IsNullOrWhiteSpace(reason) ? "." : $": {reason.Trim()}")}", error);

    private static readonly TimeSpan ReasonLimit = TimeSpan.FromSeconds(5);

    private const int PathOnly = 0x200000, CloseOnExec = 0x80000;

    // The one of these flags that has another number on ARM.
    private static readonly int NoFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? 0x8000 : 0x20000;

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial SafeFileHandle open(string path, int flags);
}
