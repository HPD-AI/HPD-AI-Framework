using HPD.Agent;

namespace HPD.Agent.ToolHarness.Coding.Tests;

/// <summary>Test double that returns one configuration value for every run.</summary>
internal sealed class FixedConfig<T>(T value) : IConfig<T> where T : class
{
    public T AgentDefaults => value;
    public T For(IConfigContext context) => value;
    public TConfig Middleware<TConfig>(IConfigContext context, string identity) where TConfig : class =>
        throw new InvalidOperationException($"No test configuration for middleware '{identity}'.");
}

internal static class FixedConfig
{
    public static IConfig<T> Of<T>(T value) where T : class => new FixedConfig<T>(value);
}
