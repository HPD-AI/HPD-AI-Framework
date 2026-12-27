#nullable enable

using System.Reflection;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class AssemblyLoadsTests
{
    [Fact]
    public void Assembly_Loads()
    {
        Assembly assembly = Assembly.Load("HPD.Media.Rtp.Video");

        Assert.Equal("HPD.Media.Rtp.Video", assembly.GetName().Name);
    }
}
