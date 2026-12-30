namespace HPD.Environment.HostProcess.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Search.Ripgrep;

/// <summary>What is refused before anything runs, and what is kept on this machine.</summary>
public sealed class ProgramDefinitionTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "programs-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Make(string name, params byte[] start)
    {
        string file = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [.. start, .. new byte[256]]);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    private static byte[] Elf(byte machine) => [0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, machine, 0];

    private static string Refused(Action act, string code)
    {
        var error = Assert.Throws<AgentEnvironmentException>(act);
        Assert.Equal(code, error.Code);
        return error.Message;
    }

    [Fact]
    public void AFile_SaysWhatItWasMadeFor()
    {
        Assert.Equal("linux-x64", ProgramFiles.MadeFor(Make("a", Elf(62))));
        Assert.Equal("linux-arm64", ProgramFiles.MadeFor(Make("b", Elf(183))));
        Assert.Equal("osx-arm64", ProgramFiles.MadeFor(Make("c", 0xcf, 0xfa, 0xed, 0xfe, 0x0c, 0, 0, 1)));
        Assert.Equal("osx", ProgramFiles.MadeFor(Make("d", 0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, 2)));
        byte[] windows = new byte[0x90];
        (windows[0], windows[1], windows[60], windows[0x80], windows[0x81], windows[0x84], windows[0x85]) = ((byte)'M', (byte)'Z', 0x80, (byte)'P', (byte)'E', 0x64, 0x86);
        Assert.Equal("win-x64", ProgramFiles.MadeFor(Make("e", windows)));
        Assert.Null(ProgramFiles.MadeFor(Make("f", (byte)'#', (byte)'!')));
    }

    [Fact]
    public void ABuildForAnotherSystem_IsRefusedWithBothNames()
    {
        var program = new ProgramDefinition(Make("tool", Elf(62)));

        Assert.NotNull(ProgramFiles.Resolve("tool", program, "linux-x64"));
        string said = Refused(() => ProgramFiles.Resolve("tool", program, "linux-arm64"), EnvironmentErrorCodes.FeatureMissing);

        Assert.Contains("'linux-x64'", said);
        Assert.Contains("'linux-arm64'", said);
    }

    [Fact]
    public void EachSystem_HasItsOwnBuild()
    {
        string file = Make("tool", Elf(62));
        var program = new ProgramDefinition { For = new Dictionary<string, string> { ["linux-x64"] = file } };

        Assert.Equal(ProgramFiles.Real(file), ProgramFiles.Resolve("tool", program, "linux-x64")!.Source);
        Refused(() => ProgramFiles.Resolve("tool", program, "osx-arm64"), EnvironmentErrorCodes.FeatureMissing);
        Assert.Null(ProgramFiles.Resolve("tool", program with { Optional = true }, "osx-arm64"));
    }

    /// <summary>One whose sandboxes run on either processor, which is only known once it is open.</summary>
    private sealed class Elsewhere() : ProvisionedEnvironment(null)
    {
        protected override IReadOnlyList<NetworkEgressMode> InternetModes => [NetworkEgressMode.Blocked];
        protected override ProcessIsolationPolicy BaseIsolation => ProcessIsolationPolicy.Default;
        protected override ISandboxProvisioningProvider CreateProvider() => throw new NotSupportedException();
        protected override string ExecutionPath(string name, FolderDefinition folder) => throw new NotSupportedException();
    }

    [Fact]
    public void WhereTheProcessorIsNotKnownYet_OneBuildIsEnough_AndTheOtherProcessorRefusesIt()
    {
        var environment = new Elsewhere();
        environment.Programs["tool"] = Make("tool", Elf(62));

        Assert.True(environment.Features.Has(EnvironmentFeatureIds.Programs));
        Assert.Equal("tool", Assert.Single(environment.ProgramsFor("linux-x64")).Program.Name);
        Assert.Contains("'linux-arm64'", Refused(() => environment.ProgramsFor("linux-arm64"), EnvironmentErrorCodes.FeatureMissing));

        var wrong = new Elsewhere();
        wrong.Programs["tool"] = Make("mac", 0xcf, 0xfa, 0xed, 0xfe, 0x0c, 0, 0, 1);
        Refused(() => _ = wrong.Features, EnvironmentErrorCodes.FeatureMissing);
    }

    [Fact]
    public void WhatIsNotThere_IsRefusedWhenTheEnvironmentIsUsed()
    {
        var environment = new LocalEnvironment();
        environment.Programs["gone"] = Path.Combine(_root, "gone");

        Assert.Contains("'gone'", Refused(() => _ = environment.Features, EnvironmentErrorCodes.PartMissing));
    }

    [Fact]
    public void AFolder_MustSayWhatRuns()
    {
        Make("set/bin/tool");
        var environment = new LocalEnvironment();
        environment.Programs["set"] = Path.Combine(_root, "set");

        Assert.Contains(nameof(ProgramDefinition.Commands), Refused(() => _ = environment.Features, EnvironmentErrorCodes.PartMissing));
        foreach (string path in (string[])["bin/a tool", "../tool", "/bin/sh", "bin\\tool", "bin/", ""])
            Assert.Throws<ArgumentException>(() => new LocalEnvironment().Programs["set"] = new(_root) { Commands = [path] });
    }

    [Fact]
    public void TwoProgramsWithTheSameCommand_AreRefused()
    {
        Make("set/tool");
        var environment = new LocalEnvironment();
        environment.Programs["tool"] = Path.Combine(_root, "set", "tool");
        environment.Programs["set"] = new(Path.Combine(_root, "set")) { Commands = ["tool"] };

        Refused(() => _ = environment.Features, EnvironmentErrorCodes.PartExists);
    }

    [Fact]
    public void AProgramAroundAFolderOfTheAgents_IsRefused()
    {
        Make("set/tool");
        var environment = new LocalEnvironment(Directory.CreateDirectory(Path.Combine(_root, "set", "work")).FullName);
        environment.Programs["set"] = new(Path.Combine(_root, "set")) { Commands = ["tool"] };

        Refused(() => _ = environment.Features, EnvironmentErrorCodes.LimitNotEnforceable);
    }

    [Fact]
    public void ASandboxThatNamesAnUnknownProgram_IsRefused()
    {
        var environment = new LocalEnvironment();
        environment.Sandboxes["locked"] = new() { Programs = ["nothing"] };

        Assert.Contains("'nothing'", Refused(() => _ = environment.Features, EnvironmentErrorCodes.PartMissing));
    }

    [Fact]
    public void Ripgrep_CanBeTakenOut_AndNeedNotExist()
    {
        var environment = new LocalEnvironment();
        Assert.Equal("rg", Assert.Single(environment.Programs).Key);
        Assert.True(environment.Programs.Remove("rg"));
        Assert.Null(environment.Features[EnvironmentFeatureIds.Programs]);
        Assert.Null(new RipgrepProgram().Find("solaris-sparc"));
    }

    [SkippableTheory]
    [InlineData("linux-x64", "rg")]
    [InlineData("linux-arm64", "rg")]
    [InlineData("osx-x64", "rg")]
    [InlineData("osx-arm64", "rg")]
    [InlineData("win-x64", "rg.exe")]
    [InlineData("win-arm64", "rg.exe")]
    public void Ripgrep_HasABuildForEverySystem(string system, string file)
    {
        var program = new RipgrepProgram();
        Skip.If(program.Find(system) is null, "Run prepare-ripgrep-binaries.cs before this test.");

        var found = ProgramFiles.Resolve("rg", program, system)!;

        Assert.Equal(file, found.Commands["rg"]);
        Assert.Equal(found.Source, ProgramFiles.Resolve("rg", program, system)!.Source);
    }
}
