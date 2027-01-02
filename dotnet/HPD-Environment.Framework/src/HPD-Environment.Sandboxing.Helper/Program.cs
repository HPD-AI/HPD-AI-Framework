using System.Runtime.InteropServices;
using HPD.Environment.Sandboxing.Container;
using HPD.Environment.Sandboxing.Helper;

try
{
    switch (args)
    {
        case ["serve", var socket]:
            await ServeAsync(socket, project: null);
            return 0;
        case ["serve", var socket, var project]:
            await ServeAsync(socket, project);
            return 0;
        case ["unpack", var folder]:
            await using (var input = Console.OpenStandardInput())
                return Report(await FolderArchive.ReadAsync(input, folder));
        case ["pack", var folder]:
            await using (var output = Console.OpenStandardOutput())
                return Report(await FolderArchive.WriteAsync(folder, output));
        default:
            Console.Error.WriteLine("Usage: hpd-sandbox-helper serve SOCKET [PROJECT] | unpack FOLDER < TAR | pack FOLDER > TAR");
            return 2;
    }
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
{
    Console.Error.WriteLine($"hpd-sandbox-helper: {error.Message}");
    return 1;
}

static int Report(IReadOnlyList<string> leftOut)
{
    foreach (string entry in leftOut)
        Console.Error.WriteLine(entry);
    return leftOut.Count == 0 ? 0 : 1;
}

static async Task ServeAsync(string socket, string? project)
{
    using var stopping = new CancellationTokenSource();
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    // As the container's first process it inherits what sandboxes leave behind. It has no children of its own to wait for.
    LinuxProcess.LetChildrenGo();

    await using var server = new SandboxHelperServer(AppContext.BaseDirectory, project);
    await server.ServeAsync(socket, stopping.Token);

    void Stop(PosixSignalContext signal)
    {
        signal.Cancel = true;
        stopping.Cancel();
    }
}
