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

    /// <summary>A language server writes the address of a file in its own way, and its answer has to be known as one for that file.</summary>
    [Theory]
    [InlineData("file:///workspace/a%281%29%2Bb.py", "/workspace/a(1)+b.py")]
    [InlineData("file:///workspace/%C3%BCn%C3%AF/./x.py", "/workspace/ünï/x.py")]
    [InlineData("untitled:Untitled-1", null)]
    [InlineData("jdt://contents/rt.jar/String.class", null)]
    [InlineData("no address", null)]
    public void AnotherSpellingOfAnAddress_IsTheSameFile(string uri, string? path)
    {
        Assert.Equal(path, ExecutionPaths.FromUri(uri));
        if (path is not null)
            Assert.Equal(path, ExecutionPaths.FromUri(ExecutionPaths.ToUri(path)));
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

    [Theory]
    [InlineData("/workspace", "/workspace", true)]
    [InlineData("/workspace", "/workspace/", true)]
    [InlineData("/", "/", true)]
    [InlineData("/workspace/app/../lib", "/workspace/", true)]
    [InlineData("/workspace-other", "/workspace", false)]
    [InlineData("/workspace/../etc", "/workspace", false)]
    [InlineData("/Workspace/app", "/workspace", false)]
    [InlineData("/etc", "/", true)]
    public void AFolder_HoldsWhatIsInIt(string path, string folder, bool inside) => Assert.Equal(inside, ExecutionPaths.IsWithin(path, folder));

    [Theory]
    [InlineData("file:///c%3A/my%20project/a.py", "c:/my project/a.py")]
    [InlineData("file:///workspace/a.py", "/workspace/a.py")]
    [InlineData("file:///c/a.py", "/c/a.py")]
    public void ADriveThatIsNotWrittenAsOne_HasNoSlashBeforeIt(string uri, string path) =>
        Assert.Equal(path, ExecutionPaths.WithoutSlash(new Uri(uri).LocalPath.Replace('\\', '/')));

    [Fact]
    public void OnWindows_ItsOwnPathsAreStillItsOwn()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal("file:///C:/my%20project/a.py", ExecutionPaths.ToUri(@"c:\my project\a.py"));
        foreach (string uri in new[] { "file:///c%3A/my%20project/a.py", "file:///c:/my%20project/a.py", "file:///C%3A/my%20project/a.py" })
            Assert.Equal(@"C:\my project\a.py", ExecutionPaths.FromUri(uri));
        Assert.Equal(@"C:\app\bin\App.dll", ExecutionPaths.Full(@"bin\App.dll", @"C:\app"));
        Assert.Equal(@"C:\app", ExecutionPaths.Directory(@"C:\app\App.csproj"));
        Assert.True(ExecutionPaths.Same(@"C:\App\x", @"c:\app\X"));
        Assert.False(ExecutionPaths.Same("/workspace/A", "/workspace/a"));
        Assert.True(ExecutionPaths.Same("//server/share/app.py", @"\\server\share\app.py"));
        Assert.True(ExecutionPaths.IsWithin("c:/users/me/app/sub", @"C:\Users\me\App"));
        Assert.False(ExecutionPaths.IsWithin(@"C:\Users\me\App2", @"C:\Users\me\App"));
        Assert.True(ExecutionPaths.IsWithin(@"C:\work", @"C:\work\"));
        Assert.True(ExecutionPaths.IsWithin(@"C:\work", @"C:\"));
    }
}
