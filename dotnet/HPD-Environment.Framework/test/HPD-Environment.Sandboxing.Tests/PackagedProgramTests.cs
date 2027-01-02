using System.Runtime.InteropServices;

namespace HPD.Environment.Sandboxing.Tests;

public sealed class PackagedProgramTests : IDisposable
{
    private readonly DirectoryInfo _application = Directory.CreateTempSubdirectory("hpd-packaged-");

    public void Dispose() => _application.Delete(recursive: true);

    [Fact]
    public void AProgramOfAPackage_IsFoundWhereNuGetPutsIt_AndCanRun()
    {
        string system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string name = OperatingSystem.IsWindows() ? "tool.exe" : "tool";
        Assert.Null(PackagedProgram.Find("tool", _application.FullName));

        string shared = Put(Path.Combine("runtimes", $"{system}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}", "native", name));
        Assert.Equal(shared, PackagedProgram.Find("tool", _application.FullName));
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(shared).HasFlag(UnixFileMode.UserExecute));

        // An application that is published for one system has it in its own folder.
        Assert.Equal(Put(name), PackagedProgram.Find("tool", _application.FullName));
    }

    [Fact]
    public void OneThatIsNotThere_IsNamed() => Assert.Equal("no-such-program", PackagedProgram.Command("no-such-program"));

    [Theory]
    [InlineData(@"C:\app\tool.exe", true, @"C:\app\tool.exe")]
    [InlineData(@"C:\Program Files\app\tool.exe", true, @"& 'C:\Program Files\app\tool.exe'")]
    [InlineData(@"C:\O'Brien\tool.exe", true, @"& 'C:\O''Brien\tool.exe'")]
    [InlineData(@"C:\$edition\tool.exe", true, @"& 'C:\$edition\tool.exe'")]
    [InlineData("/opt/app/tool", false, "/opt/app/tool")]
    [InlineData("/Applications/My App/tool", false, "'/Applications/My App/tool'")]
    [InlineData("/Applications/O'Brien $x/tool", false, @"'/Applications/O'\''Brien $x/tool'")]
    public void WhatToType_RunsInTheSystemsShell(string path, bool powerShell, string typed) =>
        Assert.Equal(typed, PackagedProgram.Quote(path, powerShell));

    private string Put(string path)
    {
        string full = Path.Combine(_application.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return full;
    }
}
