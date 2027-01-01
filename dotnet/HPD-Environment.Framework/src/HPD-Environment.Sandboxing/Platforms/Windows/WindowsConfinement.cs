namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.Versioning;

/// <summary>
/// What keeps processes of a sandbox to themselves: a <see cref="WindowsContainer"/> where Windows has them, an AppContainer everywhere else. The
/// processes of one reach each other, and nobody else does.
/// </summary>
[SupportedOSPlatform("windows")]
internal abstract class WindowsConfinement : IDisposable
{
    /// <summary>By which Windows names the folder that it gives its processes for temporary files, if that is known.</summary>
    public abstract string? Name { get; }

    public abstract void Dispose();
}
