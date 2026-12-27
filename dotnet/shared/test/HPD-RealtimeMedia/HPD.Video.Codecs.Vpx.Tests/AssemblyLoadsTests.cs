#nullable enable

using System.Reflection;

namespace HPD.Video.Codecs.Vpx.Tests;

public sealed class AssemblyLoadsTests
{
    [Fact]
    public void Assembly_Loads()
    {
        Assembly assembly = Assembly.Load("HPD.Video.Codecs.Vpx");

        Assert.Equal("HPD.Video.Codecs.Vpx", assembly.GetName().Name);
    }
}
