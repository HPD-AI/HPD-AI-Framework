using HPD.Agent;
using HPDOS.ToolHarnesses.Middleware;
using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.ToolHarness.Coding.Tests;

// Unit tests supply an explicit fake settings handle. Integration tests exercise
// the generated binding through the agent runtime instead of this test-only factory.
internal static class CodingHarnessTestFactory
{
    public static TestCodingHarness Create(
        GlobSearchOptions? globSearchOptions = null,
        ExecuteCommandOptions? executeCommandOptions = null,
        EditFileConfig? editFileConfig = null,
        FileMutationConfig? fileMutationConfig = null,
        EnvironmentContextConfig? environmentConfig = null)
        => new(new TestConfig(new CodingHarnessConfig
        {
            Glob = globSearchOptions ?? new(),
            Commands = executeCommandOptions ?? new(),
            EditFile = editFileConfig ?? new(),
            Files = fileMutationConfig ?? new()
        }, environmentConfig ?? new()));

    private sealed class TestConfig(CodingHarnessConfig value, EnvironmentContextConfig environment) : IConfig<CodingHarnessConfig>
    {
        public CodingHarnessConfig AgentDefaults => value;
        public CodingHarnessConfig For(IConfigContext context) => value;
        public TSettings Middleware<TSettings>(IConfigContext context, string identity) where TSettings : class =>
            identity == EnvironmentContextMiddleware.Identity && environment is TSettings settings
                ? settings
                : throw new InvalidOperationException($"No test settings for middleware '{identity}'.");
    }
}
