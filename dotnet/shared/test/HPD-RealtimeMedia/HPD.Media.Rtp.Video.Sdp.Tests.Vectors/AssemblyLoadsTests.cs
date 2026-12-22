#nullable enable

using System.Reflection;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class AssemblyLoadsTests
{
    [Fact]
    public void Assembly_Loads()
    {
        Assembly assembly = Assembly.Load("HPD.Media.Rtp.Video.Sdp");

        Assert.Equal("HPD.Media.Rtp.Video.Sdp", assembly.GetName().Name);
    }
}
