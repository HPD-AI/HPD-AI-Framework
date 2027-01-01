using HPD.Agent.ToolHarness.Coding;
using Xunit;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>The paths of a Linux container, also where the application runs on Windows.</summary>
public sealed class ExecutionPathsTests
{
    [Theory]
    [InlineData("/workspace/main.py")]
    [InlineData("/workspace/my project/a#b?c%20d+e(1).py")]
    [InlineData("/workspace/ünï/é.py")]
    public void AnAddress_IsTheSameOnEverySystem_AndLeadsBack(string path)
    {
        string uri = ExecutionPaths.Unix.ToUri(path);

        Assert.StartsWith("file:///workspace/", uri);
        Assert.Equal(path, new Uri(uri).LocalPath);
        Assert.Equal(uri, ExecutionPaths.ToUri(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(new Uri(path).AbsoluteUri, uri);
    }

    [Theory]
    [InlineData("/workspace/app/App.csproj")]
    [InlineData("/App.csproj")]
    public void WhatIsSaidOfAPath_IsWhatTheSystemItselfSays(string path)
    {
        string? folder = ExecutionPaths.Unix.Directory(path);

        Assert.Equal(folder, ExecutionPaths.Directory(path));
        Assert.Equal("/", ExecutionPaths.Unix.Directory("/App.csproj"));
        Assert.Null(ExecutionPaths.Unix.Directory("/"));
        foreach (string other in new[] { "bin/Debug/net10.0/App.dll", "../lib/./x.dll", "/opt/x.dll", "." })
        {
            string full = ExecutionPaths.Unix.Full(other, folder);
            Assert.Equal(full, ExecutionPaths.Full(other, folder));
            Assert.Equal(ExecutionPaths.Unix.Relative(folder!, full), ExecutionPaths.Relative(folder!, full));
            Assert.Equal(ExecutionPaths.Unix.Combine(folder!, other), ExecutionPaths.Combine(folder!, other));
            if (OperatingSystem.IsWindows())
                continue;
            Assert.Equal(Path.GetFullPath(other, folder!).TrimEnd('/') is { Length: > 0 } own ? own : "/", full);
            Assert.Equal(Path.GetRelativePath(folder!, full), ExecutionPaths.Unix.Relative(folder!, full));
            Assert.Equal(Path.Combine(folder!, other), ExecutionPaths.Unix.Combine(folder!, other));
        }
    }

    [Fact]
    public void OnWindows_ItsOwnPathsAreStillItsOwn()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal("file:///C:/my%20project/a.py", ExecutionPaths.ToUri(@"C:\my project\a.py"));
        Assert.Equal(@"C:\app\bin\App.dll", ExecutionPaths.Full(@"bin\App.dll", @"C:\app"));
        Assert.Equal(@"C:\app", ExecutionPaths.Directory(@"C:\app\App.csproj"));
        Assert.True(ExecutionPaths.Same(@"C:\App\x", @"c:\app\X"));
        Assert.False(ExecutionPaths.Same("/workspace/A", "/workspace/a"));
    }
}
