#nullable enable

using System.Reflection;

namespace HPD.Video.Codecs.OpenH264.Tests;

public sealed class AssemblyLoadsTests
{
    [Fact]
    public void Assembly_Loads()
    {
        Assembly assembly = Assembly.Load("HPD.Video.Codecs.OpenH264");

        Assert.Equal("HPD.Video.Codecs.OpenH264", assembly.GetName().Name);
    }
}
