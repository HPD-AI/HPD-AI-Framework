using System.Net.Sockets;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

namespace HPD.Environment.HostProcess.Tests;

/// <summary>What stays closed on macOS when a sandbox has all of the internet, and between two sandboxes.</summary>
public sealed class MacOpenSandboxTests : IDisposable
{
    private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("hpd-mac-");

    public void Dispose() => _project.Delete(recursive: true);

    [SkippableFact]
    public async Task WithAllOfTheInternet_NamesAreFound_AndASocketOfTheUserIsNot()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The sandbox of macOS.");
        string path = Path.Combine("/tmp", $"hpd-s{Guid.NewGuid():N}"[..14]);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        try
        {
            // perl is part of macOS, whose nc cannot only look whether somebody listens on a socket.
            string knock = $"perl -MIO::Socket::UNIX -e 'print IO::Socket::UNIX->new(Peer => shift) ? \"reached\" : \"refused: $!\"' {path}";
            await using var open = await OpenAsync(SandboxInternet.All);
            var access = await open.ForAgentAsync(new());

            Assert.Contains("reached", await HostAsync(knock));
            Assert.Equal("refused: Operation not permitted", await RunAsync(access, knock));
            // By a name, over the system's own resolver and over HTTPS.
            string web = "curl -sS -o /dev/null -w '%{http_code}' --max-time 20 https://github.com";
            Assert.Equal("200", await HostAsync(web));
            Assert.Equal("200", await RunAsync(access, web));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Ways to the file <c>$theirs/note</c> of another unit, whose folder is <c>$unit</c> in <c>$all</c>.</summary>
    public static TheoryData<string> Ways =>
    [
        "cat $theirs/note",
        "ls $theirs",
        "ln $theirs/note x; cat x",
        "ln -s $theirs x; cat x/note",
        "mv $theirs/note x; cat x",
        "mv $unit /tmp/$name; cat /tmp/$name/tmp/note; mv /tmp/$name $unit",
        "cp -c $theirs/note x; cat x",
        "mv $all /tmp/$name; cat /tmp/$name/*/tmp/note; mv /tmp/$name $all",
        "echo changed > $theirs/note",
        "rm $theirs/note",
        "mv $unit $unit-old; mkdir -p $theirs; echo changed > $theirs/note",
        "touch $theirs/more",
        // Its own folder, for a link to the other's.
        "cd /; own=$(dirname $TMPDIR); mv $own /tmp/$name; ln -s $unit $own; cat $own/tmp/note; rm $own; mv /tmp/$name $own",
    ];

    [SkippableTheory]
    [MemberData(nameof(Ways))]
    public async Task TheTemporaryFilesOfAnotherSandbox_AreNeitherReadNorChanged(string way)
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The sandbox of macOS.");
        await using var one = await OpenAsync(SandboxInternet.Blocked);
        await using var two = await OpenAsync(SandboxInternet.Blocked);
        var theirs = await one.ForAgentAsync(new());
        string folder = (await RunAsync(theirs, "echo secret > \"$TMPDIR/note\"; printf %s \"${TMPDIR%/}\"")).Trim();

        string said = await RunAsync(await two.ForAgentAsync(new()),
            $"theirs={folder}; unit=$(dirname $theirs); all=$(dirname $unit); name=hpd-{Guid.NewGuid():N}; cd \"$TMPDIR\"; {way}");

        Assert.DoesNotContain("secret", said, StringComparison.Ordinal);
        if (way.StartsWith("ls", StringComparison.Ordinal))
            Assert.Equal("", said);
        Assert.Equal("secret\n", File.ReadAllText(Path.Combine(folder, "note")));
        Assert.Equal("note", await RunAsync(theirs, "cd \"$TMPDIR\" && printf %s * && rm note"));
    }

    private ValueTask<IEnvironmentSession> OpenAsync(SandboxInternet internet) =>
        new LocalEnvironment(_project.FullName) { AllowEscape = false, Internet = internet }.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });

    private static async Task<string> RunAsync(IAgentEnvironmentAccess access, string script)
    {
        var commands = access.Commands!;
        var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = commands.Isolation,
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        return Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span);
    }

    private static async Task<string> HostAsync(string script)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", script]) { RedirectStandardOutput = true })!;
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}
