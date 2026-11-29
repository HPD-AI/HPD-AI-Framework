using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Validation;
using HPD.Serialization;
using FunctionResultContentAlias = Microsoft.Extensions.AI.FunctionResultContent;

namespace HPD.Agent.Tests.Middleware;

public sealed class DurableResiliencePolicyTests
{
    [Fact]
    public async Task DefinitionPolicies_MaterializeAndRebuildFromPortableConfig()
    {
        var config = new AgentConfig
        {
            Name = "Durable policies"
        };
        var builder = config
            .WithRetry(retry => retry.FunctionRetries.MaxRetries = 7)
            .WithCircuitBreaker(4)
            .WithErrorTracking(5)
            .WithTotalErrorThreshold(6)
            .WithFunctionTimeout(TimeSpan.FromSeconds(8))
            .WithErrorFormatting(includeDetailedErrors: false)
            .WithPIIProtection(pii =>
            {
                pii.ApplyToOutput = true;
                pii.AddCustomDetector(
                    "EmployeeId",
                    @"EMP-\d{6}",
                    PIIStrategy.Redact,
                    "[employee-id]");
            });
        config.Observability = new ObservabilityConfig
        {
            Logging = new LoggingMiddlewareOptions
            {
                LogMessageTurn = false,
                LogIteration = false,
                LogFunction = true,
                IncludeArguments = false,
                IncludeResults = false
            }
        };

        Assert.Equal(7, config.Resilience!.Retry!.FunctionRetries.MaxRetries);
        Assert.Equal(4, config.Resilience.CircuitBreaker!.MaxConsecutiveCalls);
        Assert.Equal(5, config.Resilience.ConsecutiveErrors!.MaxConsecutiveErrors);
        Assert.Equal(6, config.Resilience.TotalErrors!.MaxTotalErrors);
        Assert.Equal(TimeSpan.FromSeconds(8), config.Resilience.FunctionTimeout);
        Assert.False(config.ErrorHandling!.IncludeDetailedErrorsInChat);
        Assert.True(config.Privacy!.PII!.ApplyToOutput);
        Assert.Equal("EMP-\\d{6}", Assert.Single(config.Privacy.PII.CustomDetectors).Pattern);
        Assert.Equal("[employee-id]", Assert.Single(config.Privacy.PII.CustomDetectors).Replacement);
        Assert.NotNull(config.Observability!.Logging);
        // The methods write the definition only; the build derives the middleware from it.
        Assert.Same(config, builder);
        Assert.Empty(config.Middlewares);

        var document = HpdAgentConfigSerializer.Serialize(config, HpdConfigFormat.Json);
        var restored = HpdAgentConfigSerializer.Deserialize(document) ??
            throw new InvalidOperationException("Agent configuration did not round-trip.");
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(restored.Name, restored
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();

        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<HPD.Agent.Middleware.Function.RetryMiddleware>());
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<CircuitBreakerMiddleware>());
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<ErrorTrackingMiddleware>());
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<TotalErrorThresholdMiddleware>());
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<HPD.Agent.Middleware.Function.FunctionTimeoutMiddleware>());
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<HPD.Agent.Middleware.Function.ErrorFormattingMiddleware>());
        var pii = Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<PIIMiddleware>());
        Assert.Equal("[employee-id]", Assert.Single(pii.CustomDetectors).Replacement);
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<LoggingMiddleware>());
    }

    [Fact]
    public void InvalidDeclarativePiiPattern_FailsValidationAtItsPortablePath()
    {
        var config = new AgentConfig
        {
            Name = "Invalid PII",
            Privacy = new PrivacyConfig
            {
                PII = new PIIProtectionPolicy
                {
                    CustomDetectors =
                    [
                        new DeclarativePIIDetector
                        {
                            Name = "Broken",
                            Pattern = "[",
                            Strategy = PIIStrategy.Redact
                        }
                    ]
                }
            }
        };

        var errors = AgentConfigValidator.Validate(config);

        Assert.Contains(errors, error =>
            error.Contains("privacy.pii.customDetectors[0].pattern", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessLocalPolicies_ReachTheMiddlewareDerivedFromTheDefinition()
    {
        var config = new AgentConfig
        {
            Name = "Process-local policies",
            Resilience = new ResilienceConfig
            {
                Retry = new RetryPolicySection(),
                TotalErrors = new TotalErrorPolicy()
            },
            Privacy = new PrivacyConfig
            {
                PII = new PIIProtectionPolicy()
            }
        };
        var restored = HpdAgentConfigSerializer.Deserialize(
            HpdAgentConfigSerializer.Serialize(config))!;
        var functionRetryCalls = 0;
        var modelRetryCalls = 0;
        var piiCalls = 0;

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(restored.Name, restored
                .WithChatClient(new FakeChatClient())
                .WithFunctionRetryStrategy((_, _, _) =>
            {
                functionRetryCalls++;
                return Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(2));
            })
                .WithModelRetryStrategy((_, _, _) =>
            {
                modelRetryCalls++;
                return Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(3));
            })
                .WithErrorDetector(static result => result.Exception is not null)
                .WithExternalPIIDetector((_, _) =>
            {
                piiCalls++;
                return Task.FromResult<IEnumerable<PIIMatch>>([]);
            }))
            .BuildAsync();

        var retry = Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<HPD.Agent.Middleware.Function.RetryMiddleware>());
        Assert.Equal(
            TimeSpan.FromSeconds(2),
            await retry.FunctionCustomRetryStrategy!(
                new InvalidOperationException(),
                1,
                CancellationToken.None));
        Assert.Equal(
            TimeSpan.FromSeconds(3),
            await retry.ModelCustomRetryStrategy!(
                new InvalidOperationException(),
                1,
                CancellationToken.None));
        Assert.Equal(1, functionRetryCalls);
        Assert.Equal(1, modelRetryCalls);

        var totalErrors = Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<TotalErrorThresholdMiddleware>());
        Assert.Same((await agent.GetAgentAsync()).Config!.Resilience!.ErrorDetector, totalErrors.CustomErrorDetector);

        var pii = Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<PIIMiddleware>());
        Assert.Same((await agent.GetAgentAsync()).Middlewares[0], pii);
        Assert.Empty(await pii.ExternalDetector!("no matches", CancellationToken.None));
        Assert.Equal(1, piiCalls);
    }

    [Fact]
    public void ProcessLocalPolicies_AreNotSerialized()
    {
        var config = new AgentConfig { Name = "Unserializable policy" }
            .WithErrorDetector(static result => result.Exception is not null);

        var exception = Assert.Throws<AgentRunConfigurationException>(() =>
            HpdAgentConfigSerializer.Serialize(config));

        Assert.Equal("RuntimeOnlyProviderConfiguration", exception.Code);
        Assert.Equal("resilience.errorDetector", exception.Path);
    }

    [Fact]
    public void ConfigureCallbackDelegates_BecomeProcessLocalPolicies()
    {
        Func<FunctionResultContentAlias, bool> detector = static result => result.Exception is not null;
        Func<string, CancellationToken, Task<IEnumerable<PIIMatch>>> piiDetector =
            static (_, _) => Task.FromResult<IEnumerable<PIIMatch>>([]);

        var config = new AgentConfig { Name = "Configure callbacks" }
            .WithTotalErrorThreshold(threshold => threshold.CustomErrorDetector = detector)
            .WithPIIProtection(pii => pii.ExternalDetector = piiDetector);

        Assert.Same(detector, config.Resilience!.ErrorDetector);
        Assert.Same(piiDetector, config.Privacy!.ExternalPIIDetector);
    }
}
