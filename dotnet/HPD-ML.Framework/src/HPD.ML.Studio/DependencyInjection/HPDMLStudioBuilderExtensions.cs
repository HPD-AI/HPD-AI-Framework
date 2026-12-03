namespace HPD.AI.Platform;

public static class HPDMLStudioBuilderExtensions
{
    public static HPDAIPlatformBuilder AddMLStudio(this HPDAIPlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        throw new NotImplementedException("HPD ML Studio registration has not been migrated to the current platform API.");
    }
}
