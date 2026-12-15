namespace HPD.Agent;

/// <summary>Resolves the compaction engine every compaction path of an agent shares.</summary>
internal static class ThreadCompactionEngineResolution
{
    /// <summary>Returns the engine registered in runtime services, or the framework engine when none is registered.</summary>
    internal static IThreadCompactionEngine Resolve(IServiceProvider? services) =>
        services?.GetService(typeof(IThreadCompactionEngine)) as IThreadCompactionEngine
        ?? new ThreadCompactionEngine();
}
