namespace HPD.Environment.Runtime.Tests;

using Xunit;

public sealed class HostCommandTests
{
    private const string System32 = @"C:\Windows\System32";

    [Fact]
    public void AName_IsFoundInFullFoldersOfThePathOnly()
    {
        string[] there = ["bin/tool", "./tool", "/opt/tool"];
        Assert.Equal(["/opt/tool", "a b"], HostCommand.Resolve(["tool", "a b"], "bin:.::/usr/bin:/opt", null, there.Contains));
        Assert.Throws<FileNotFoundException>(() => HostCommand.Resolve(["tool"], "bin:.:", null, there.Contains));
        Assert.Throws<FileNotFoundException>(() => HostCommand.Resolve(["tool"], null, null, there.Contains));
    }

    [Fact]
    public void APath_IsTakenAsItIs()
    {
        Assert.Equal(["./server", "x"], HostCommand.Resolve(["./server", "x"], "/usr/bin", null, static _ => false));
        Assert.Equal([@"tools\server.exe"], HostCommand.Resolve([@"tools\server.exe"], "", System32, static _ => false));
    }

    [Fact]
    public void OnWindows_ANameHasItsEnding_AndRelativeFoldersDoNotCount()
    {
        string[] there = [@"tools\node.exe", @"\node.exe", @"D:\Node\node.exe", @"D:\Node\node.cmd"];
        Assert.Equal([@"D:\Node\node.exe", "server.js"],
            HostCommand.Resolve(["node", "server.js"], @"tools;.;\;""D:\Node\"";", System32, there.Contains));
    }

    [Fact]
    public void OnWindows_ABatchFile_IsStartedByTheSystemsShell()
    {
        string[] there = [@"C:\Program Files\nodejs\npx.cmd"];
        Assert.Equal(
            [@"C:\Windows\System32\cmd.exe", "/d", "/v:off", "/c", "call", @"C:\Program Files\nodejs\npx.cmd", "-y", "@scope/server"],
            HostCommand.Resolve(["npx", "-y", "@scope/server"], @"C:\Program Files\nodejs", System32, there.Contains));
        foreach (string argument in new[] { "a&calc", "%PATH%", "\"", "a>b", "a\nb" })
            Assert.Throws<ArgumentException>(() => HostCommand.Resolve(["npx", argument], @"C:\Program Files\nodejs", System32, there.Contains));
    }

    [Fact]
    public void ThisSystemsPrograms_AreFound() =>
        Assert.True(Path.IsPathFullyQualified(HostCommand.Resolve([OperatingSystem.IsWindows() ? "ipconfig" : "sh"])[0]));
}
