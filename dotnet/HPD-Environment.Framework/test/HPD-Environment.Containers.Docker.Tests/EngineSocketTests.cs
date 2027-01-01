using System.IO.Pipes;
using System.Text;
using Xunit;

namespace HPD.Environment.Containers.Docker.Tests;

public sealed class EngineSocketTests
{
    private const string Desktop = @"\\.\pipe\dockerDesktopLinuxEngine", Podman = @"\\.\pipe\podman-machine-default", Shared = @"\\.\pipe\docker_engine";

    [Theory]
    [InlineData("/var/run/docker.sock", "unix:///var/run/docker.sock")]
    [InlineData(Shared, "npipe:////./pipe/docker_engine")]
    public void AnEngine_IsNamedAsItsCommandLineTakesIt(string path, string address) => Assert.Equal(address, EngineSocket.Address(path));

    [Theory]
    [InlineData("/var/run/docker.sock", "unix:///var/run/docker.sock", "/var/run/docker.sock")]
    [InlineData(Shared, "npipe:////./pipe/docker_engine", Shared)]
    [InlineData("/var/run/hpd/engine/docker.sock", "unix:///var/run/hpd/engine/docker.sock", "/var/run/hpd/engine/docker.sock")]
    public void WhatIsSaidToAnEngine_NamesTheOneThatRuns(string path, string address, string mounted) => Assert.Equal(
        ["--host", address, mounted + ":/x"],
        DockerContainersProcessProvider.RewriteArguments(["--host", "unix:///run/hpd/engine/docker.sock", "/run/hpd/engine/docker.sock:/x"], "docker", path));

    [Theory]
    [InlineData(Shared, Shared)]
    [InlineData(Desktop, Desktop, Shared)]
    [InlineData(Podman, Podman, Shared)]
    public void OnWindows_TheEngineForLinuxContainers_IsFoundOnce(string found, params string[] open) =>
        Assert.Equal(found, Select(open));

    [Fact]
    public void OnWindows_TwoEngines_AreForTheUserToChoose()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Select([Desktop, Podman, Shared]));

        Assert.Contains("Several container engines", error.Message);
    }

    [Fact]
    public async Task AnEngine_IsReachedThroughItsPipe()
    {
        if (!OperatingSystem.IsWindows())
            return; // only Windows has pipes at a path
        string name = "hpd-engine-test-" + Guid.NewGuid().ToString("N"), path = @"\\.\pipe\" + name;
        Assert.False(EngineSocket.Exists(path));
        await using var engine = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Assert.True(EngineSocket.Exists(path));

        await using var connection = await EngineSocket.ConnectAsync(path, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        await engine.WaitForConnectionAsync();
        var asked = new byte[3];
        // A write to a pipe without a buffer ends when it is read.
        await Task.WhenAll(connection.WriteAsync("ask"u8.ToArray()).AsTask(), engine.ReadExactlyAsync(asked).AsTask());

        Assert.Equal("ask", Encoding.ASCII.GetString(asked));
    }

    private static string Select(string[] open) =>
        DockerCompatibleEngineProbe.SelectSocketPath(null, enableWellKnownDiscovery: true, EngineSocket.WellKnownPipes(open.Contains), open.Contains);
}
