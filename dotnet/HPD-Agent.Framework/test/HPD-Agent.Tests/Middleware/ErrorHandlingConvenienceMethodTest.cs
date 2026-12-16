using HPD.Agent;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Middleware.Function;
using HPD.Agent.Tests.Infrastructure;
using Xunit;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// The error-handling builder methods write the definition; the build derives each agent's middleware from it.
/// </summary>
public class ErrorHandlingConvenienceMethodTest
{
    [Fact]
    public void ResilienceConfig_Default_DoesNotEnablePolicies()
    {
        var config = new ResilienceConfig();

        Assert.Null(config.Retry);
        Assert.Null(config.FunctionTimeout);
    }

    [Fact]
    public void WithErrorHandling_WritesEveryPolicyAndAddsNoSharedMiddleware()
    {
        var config = new AgentConfig { Name = "Test Agent" };

        var builder = config.WithErrorHandling();

        Assert.NotSame(config, builder);
        Assert.Null(config.Resilience);
        Assert.Empty(builder.Middlewares);
        Assert.Equal(5, builder.Resilience!.CircuitBreaker!.MaxConsecutiveCalls);
        Assert.Equal(3, builder.Resilience.ConsecutiveErrors!.MaxConsecutiveErrors);
        Assert.Equal(10, builder.Resilience.TotalErrors!.MaxTotalErrors);
        Assert.NotNull(builder.Resilience.Retry);
        Assert.Equal(TimeSpan.FromSeconds(30), builder.Resilience.FunctionTimeout);
        Assert.NotNull(builder.ErrorHandling);
    }

    [Fact]
    public void WithErrorHandling_CustomThresholds_UsesProvidedValues()
    {
        var config = new AgentConfig();

        config = config.WithErrorHandling(
            maxConsecutiveCalls: 3,
            maxConsecutiveErrors: 5,
            maxTotalErrors: 15);

        Assert.Equal(3, config.Resilience!.CircuitBreaker!.MaxConsecutiveCalls);
        Assert.Equal(5, config.Resilience.ConsecutiveErrors!.MaxConsecutiveErrors);
        Assert.Equal(15, config.Resilience.TotalErrors!.MaxTotalErrors);
    }

    [Fact]
    public void WithErrorHandling_AdvancedConfiguration_AllowsFineTuning()
    {
        var config = new AgentConfig();

        config = config.WithErrorHandling(
            configureCircuitBreaker: cb =>
            {
                cb.MaxConsecutiveCalls = 2;
                cb.TerminationMessageTemplate = "Custom loop message";
            },
            configureRetry: retry =>
            {
                return retry with { FunctionRetries = retry.FunctionRetries with { MaxRetries = 10, RetryDelay = TimeSpan.FromSeconds(5) } };
            },
            configureFunctionTimeout: TimeSpan.FromMinutes(3));

        Assert.Equal(2, config.Resilience!.CircuitBreaker!.MaxConsecutiveCalls);
        Assert.Equal("Custom loop message", config.Resilience.CircuitBreaker.TerminationMessageTemplate);
        Assert.Equal(10, config.Resilience.Retry!.FunctionRetries.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(5), config.Resilience.Retry.FunctionRetries.RetryDelay);
        Assert.Equal(TimeSpan.FromMinutes(3), config.Resilience.FunctionTimeout);
    }

    [Fact]
    public async Task WithRetry_Standalone_DerivesRetryMiddlewareFromTheDefinition()
    {
        var config = new AgentConfig
        {
            Resilience = new ResilienceConfig
            {
                Retry = new RetryPolicySection
                {
                    FunctionRetries = new()
                    {
                        MaxRetries = 5,
                        RetryDelay = TimeSpan.FromSeconds(2)
                    }
                }
            }
        };

        var builder = config.WithRetry();
        Assert.Empty(builder.Middlewares);

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(builder.Name, builder.WithChatClient(new FakeChatClient()))
            .BuildAsync();

        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<RetryMiddleware>());
    }

    [Fact]
    public void WithRetry_Configure_UpdatesExistingPortablePolicy()
    {
        var config = new AgentConfig
        {
            Resilience = new ResilienceConfig
            {
                Retry = new RetryPolicySection
                {
                    FunctionRetries = new()
                    {
                        MaxRetries = 5,
                        RetryDelay = TimeSpan.FromSeconds(2)
                    }
                }
            }
        };

        config = config.WithRetry(retry =>
            retry with { FunctionRetries = retry.FunctionRetries with { MaxRetries = 3 } });

        Assert.Equal(3, config.Resilience.Retry.FunctionRetries.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(2), config.Resilience.Retry.FunctionRetries.RetryDelay);
    }

    [Fact]
    public async Task WithRetry_CalledTwice_ConfiguresOneRetryPolicy()
    {
        var builder = new AgentConfig()
            .WithRetry()
            .WithRetry(retry => retry with { ModelRetries = retry.ModelRetries with { MaxRetries = 1 } });

        Assert.Equal(1, builder.Resilience!.Retry!.ModelRetries.MaxRetries);
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(builder.Name, builder.WithChatClient(new FakeChatClient()))
            .BuildAsync();
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<RetryMiddleware>());
    }

    [Fact]
    public void WithFunctionTimeout_Standalone_UsesTheConfiguredTimeout()
    {
        var config = new AgentConfig
        {
            Resilience = new ResilienceConfig
            {
                FunctionTimeout = TimeSpan.FromMinutes(2)
            }
        };

        var builder = config.WithFunctionTimeout();

        Assert.Empty(builder.Middlewares);
        Assert.Equal(TimeSpan.FromMinutes(2), config.Resilience.FunctionTimeout);
    }

    [Fact]
    public void WithFunctionTimeout_CustomTimeout_UsesProvidedValue()
    {
        var config = new AgentConfig();

        var builder = config.WithFunctionTimeout(TimeSpan.FromMinutes(5));

        Assert.Empty(builder.Middlewares);
        Assert.Null(config.Resilience);
        Assert.Equal(TimeSpan.FromMinutes(5), builder.Resilience!.FunctionTimeout);
    }

    [Fact]
    public async Task DerivedMiddlewareOrder_IsCorrect()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", new AgentConfig()
                .WithErrorHandling()
                .WithPIIProtection()
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();

        var middlewares = (await agent.GetAgentAsync()).Middlewares;

        // PII protection first, then the iteration limits, then retry wrapping the timeout.
        Assert.IsType<PIIMiddleware>(middlewares[0]);
        Assert.IsType<CircuitBreakerMiddleware>(middlewares[1]);
        Assert.IsType<ErrorTrackingMiddleware>(middlewares[2]);
        Assert.IsType<TotalErrorThresholdMiddleware>(middlewares[3]);
        Assert.IsType<RetryMiddleware>(middlewares[4]);
        Assert.IsType<FunctionTimeoutMiddleware>(middlewares[5]);

        // Error formatting stays innermost of the function-level policies.
        var formatting = Assert.Single(middlewares.OfType<ErrorFormattingMiddleware>());
        Assert.True(middlewares.ToList().IndexOf(formatting) > 5);
    }
}
