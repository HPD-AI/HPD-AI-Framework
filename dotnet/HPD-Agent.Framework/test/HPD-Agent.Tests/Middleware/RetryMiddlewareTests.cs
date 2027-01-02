using HPD.Agent;
using HPD.Agent.Tests.Middleware.V2;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Function;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using System.Text.Json;
using Xunit;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Comprehensive tests for RetryMiddleware.
/// Tests provider-aware retry logic, exponential backoff, and error categorization.
/// </summary>
public class RetryMiddlewareTests
{
    #region The environment's errors

    [Theory]
    [InlineData("alone")]
    [InlineData("wrapped")]
    [InlineData("beside another")]
    public async Task WhatTheEnvironmentRefuses_IsNotTriedAgain(string how)
    {
        var middleware = new RetryMiddleware(new RetryPolicySection
        {
            FunctionRetries = new() { MaxRetries = 3, RetryDelay = TimeSpan.FromMilliseconds(1) }
        });
        var lost = new HPD.Environment.Contracts.AgentEnvironmentException(HPD.Environment.Contracts.EnvironmentErrorCodes.Lost, "The sandbox ended.");
        Exception error = how switch
        {
            "wrapped" => new InvalidOperationException("The tool failed.", lost),
            "beside another" => new AggregateException(new IOException("Another."), new InvalidOperationException("The hook failed.", lost)),
            _ => lost,
        };
        int attempts = 0;

        await Assert.ThrowsAnyAsync<Exception>(() => middleware.WrapFunctionCallAsync(
            CreateFunctionRequest(), _ => { attempts++; throw error; }, CancellationToken.None));

        Assert.Equal(1, attempts);
        var details = new GenericErrorHandler().ParseError(error)!;
        Assert.Equal((ErrorCategory.Environment, "environment_lost"), (details.Category, details.ErrorCode));
    }

    #endregion

    #region Basic Retry Behavior

    [Fact]
    public async Task WrapFunctionCallAsync_SuccessOnFirstAttempt_NoRetry()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new() { MaxRetries = 3 }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest();

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = async (req) =>
        {
            attempts++;
            return await Task.FromResult<object?>("Success");
        };

        // Act
        var result = await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None);

        // Assert
        Assert.Equal("Success", result);
        Assert.Equal(1, attempts); // Only 1 attempt (no retry)
    }

    [Fact]
    public async Task WrapFunctionCallAsync_FailsThreeTimes_RetriesThreeTimes()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 3,
                RetryDelay = TimeSpan.FromMilliseconds(10)
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest();

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = (req) =>
        {
            attempts++;
            throw new InvalidOperationException("Transient error");
        };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(4, attempts); // Initial + 3 retries
    }

    [Fact]
    public async Task WrapFunctionCallAsync_SucceedsOnSecondAttempt_OnlyRetriesOnce()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 3,
                RetryDelay = TimeSpan.FromMilliseconds(10)
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest();

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = async (req) =>
        {
            attempts++;
            if (attempts == 1)
                throw new InvalidOperationException("Transient error");
            return await Task.FromResult<object?>("Success");
        };

        // Act
        var result = await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None);

        // Assert
        Assert.Equal("Success", result);
        Assert.Equal(2, attempts); // Initial + 1 retry
    }

    #endregion

    #region Custom Retry Strategy (Priority 1)

    [Fact]
    public async Task WrapFunctionCallAsync_CustomStrategyReturnsDelay_UsesCustomDelay()
    {
        // Arrange
        var customDelayCalled = false;
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 3
            }
        };
        var middleware = new RetryMiddleware(config);
        middleware.FunctionCustomRetryStrategy = async (ex, attempt, ct) =>
        {
            customDelayCalled = true;
            return TimeSpan.FromMilliseconds(100);
        };
        var request = CreateFunctionRequest();

        int attempts = 0;
        var startTime = DateTime.UtcNow;
        Func<FunctionRequest, Task<object?>> handler = async (req) =>
        {
            attempts++;
            if (attempts == 1)
                throw new InvalidOperationException("Error");
            return await Task.FromResult<object?>("Success");
        };

        // Act
        var result = await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None);
        var elapsed = DateTime.UtcNow - startTime;

        // Assert
        Assert.Equal("Success", result);
        Assert.True(customDelayCalled);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(90)); // Allow some variance
    }

    [Fact]
    public async Task WrapFunctionCallAsync_CustomStrategyReturnsNull_DoesNotRetry()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 3
            }
        };
        var middleware = new RetryMiddleware(config);
        middleware.FunctionCustomRetryStrategy = (_, _, _) => Task.FromResult<TimeSpan?>(null);
        var request = CreateFunctionRequest();

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = (req) =>
        {
            attempts++;
            throw new InvalidOperationException("Non-retryable error");
        };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(1, attempts); // No retry
    }

    #endregion

    #region Provider-Aware Error Handling (Priority 2)

    [Fact]
    public async Task WrapFunctionCallAsync_RateLimitError_RespectsRetryAfter()
    {
        // Arrange
        var providerHandler = new TestProviderErrorHandler
        {
            ErrorDetails = new ProviderErrorDetails
            {
                Category = ErrorCategory.RateLimitRetryable,
                RetryAfter = TimeSpan.FromMilliseconds(200)
            }
        };

        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 3,
                UseProviderRetryDelays = true
            }
        };
        var middleware = new RetryMiddleware(config, providerHandler);
        var request = CreateFunctionRequest();

        int attempts = 0;
        var startTime = DateTime.UtcNow;
        Func<FunctionRequest, Task<object?>> handler = async (req) =>
        {
            attempts++;
            if (attempts == 1)
                throw new InvalidOperationException("Rate limit");
            return await Task.FromResult<object?>("Success");
        };

        // Act
        var result = await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None);
        var elapsed = DateTime.UtcNow - startTime;

        // Assert
        Assert.Equal("Success", result);
        Assert.Equal(2, attempts);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(180)); // Respects Retry-After
    }

    [Fact]
    public async Task WrapFunctionCallAsync_ClientError_DoesNotRetry()
    {
        // Arrange
        var providerHandler = new TestProviderErrorHandler
        {
            ErrorDetails = new ProviderErrorDetails
            {
                Category = ErrorCategory.ClientError // 400 - don't retry
            },
            ShouldRetry = false
        };

        var config = new RetryPolicySection
        {
            FunctionRetries = new() { MaxRetries = 3 }
        };
        var middleware = new RetryMiddleware(config, providerHandler);
        var request = CreateFunctionRequest();

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = (req) =>
        {
            attempts++;
            throw new InvalidOperationException("Client error");
        };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(1, attempts); // No retry for client errors
    }

    [Fact]
    public async Task WrapFunctionCallAsync_PerCategoryRetryLimit_RespectsLimit()
    {
        // Arrange
        var providerHandler = new TestProviderErrorHandler
        {
            ErrorDetails = new ProviderErrorDetails
            {
                Category = ErrorCategory.RateLimitRetryable
            }
        };

        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 5, // Global max
                MaxRetriesByCategory = new Dictionary<ErrorCategory, int>
                {
                    [ErrorCategory.RateLimitRetryable] = 2 // Category-specific limit
                },
                RetryDelay = TimeSpan.FromMilliseconds(10)
            }
        };
        var middleware = new RetryMiddleware(config, providerHandler);
        var request = CreateFunctionRequest();

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = (req) =>
        {
            attempts++;
            throw new InvalidOperationException("Rate limit");
        };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(3, attempts); // Initial + 2 retries (category limit, not global 5)
    }

    #endregion

    #region Exponential Backoff (Priority 3)

    [Fact]
    public async Task WrapFunctionCallAsync_NoProvider_UsesExponentialBackoff()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 2,
                RetryDelay = TimeSpan.FromMilliseconds(100),
                BackoffMultiplier = 2.0
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest();

        int attempts = 0;
        var delayTimes = new List<DateTime>();
        Func<FunctionRequest, Task<object?>> handler = async (req) =>
        {
            delayTimes.Add(DateTime.UtcNow);
            attempts++;
            if (attempts <= 2)
                throw new InvalidOperationException("Transient");
            return await Task.FromResult<object?>("Success");
        };

        // Act
        var result = await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None);

        // Assert
        Assert.Equal("Success", result);
        Assert.Equal(3, attempts);

        // Check delays meet minimum expectations with jitter tolerance
        // First retry: ~100ms * 2^0 = ~100ms (with 0.9x jitter = 90ms minimum)
        // Second retry: ~100ms * 2^1 = ~200ms (with 0.9x jitter = 180ms minimum)
        var delay1 = delayTimes[1] - delayTimes[0];
        var delay2 = delayTimes[2] - delayTimes[1];

        // Allow some tolerance for timing precision and system scheduling
        Assert.True(delay1.TotalMilliseconds >= 50, $"First delay ({delay1.TotalMilliseconds}ms) should be at least 50ms");
        Assert.True(delay2.TotalMilliseconds >= 100, $"Second delay ({delay2.TotalMilliseconds}ms) should be at least 100ms (exponential backoff)");
    }

    [Fact]
    public async Task WrapFunctionCallAsync_MaxRetryDelay_CapsDelay()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 3,
                RetryDelay = TimeSpan.FromMilliseconds(100),
                BackoffMultiplier = 10.0, // Huge multiplier
                MaxRetryDelay = TimeSpan.FromMilliseconds(200) // Cap at 200ms
            }
        };
        var middleware = new RetryMiddleware(config);
        var retryEvents = new List<FunctionRetryEvent>();
        var eventCoordinator = new HPD.Events.Core.EventCoordinator();
        using var retrySubscription = eventCoordinator.Subscribe<FunctionRetryEvent>(evt =>
        {
            retryEvents.Add(evt);
            return ValueTask.CompletedTask;
        });
        var request = CreateFunctionRequest() with
        {
            EventCoordinator = eventCoordinator,
            EventPublisher = async (evt, ct) =>
            {
                await eventCoordinator.EmitAsync(evt, ct);
                return evt;
            }
        };

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = async (req) =>
        {
            attempts++;
            if (attempts <= 2)
                throw new InvalidOperationException("Transient");
            return await Task.FromResult<object?>("Success");
        };

        // Act
        await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (retryEvents.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        // Assert - delays should be capped at MaxRetryDelay
        Assert.Equal(3, attempts);
        Assert.Equal(2, retryEvents.Count);
        foreach (var retryEvent in retryEvents)
        {
            Assert.True(
                retryEvent.Delay.TotalMilliseconds <= 220,
                $"Retry delay ({retryEvent.Delay.TotalMilliseconds}ms) should be capped at 200ms plus jitter.");
        }
    }

    #endregion

    #region Edge Cases

    [Fact]
    public async Task WrapFunctionCallAsync_MaxRetriesZero_NoRetry()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new() { MaxRetries = 0 } // No retries allowed
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest();

        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = (req) =>
        {
            attempts++;
            throw new InvalidOperationException("Error");
        };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task WrapFunctionCallAsync_CancellationToken_StopsRetry()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 10,
                RetryDelay = TimeSpan.FromMilliseconds(100)
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest();

        var cts = new CancellationTokenSource();
        int attempts = 0;
        Func<FunctionRequest, Task<object?>> handler = (req) =>
        {
            attempts++;
            if (attempts == 2)
                cts.Cancel(); // Cancel after first retry
            throw new InvalidOperationException("Error");
        };

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await middleware.WrapFunctionCallAsync(request, handler, cts.Token));

        Assert.True(attempts <= 3); // Should stop quickly after cancellation
    }

    #endregion

    #region Model Call Retry Tests

    [Fact]
    public async Task WrapModelTurnStreamingAsync_SuccessOnFirstAttempt_NoRetry()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            ModelRetries = new() { MaxRetries = 3 }
        };
        var middleware = new RetryMiddleware(config);
        var mockClient = new FakeChatClient();
        var request = CreateAgentModelTurnRequest(mockClient);

        int attempts = 0;
        async IAsyncEnumerable<AgentModelUpdate> Handler(AgentModelTurnRequest req)
        {
            attempts++;
            yield return ChatUpdate("Success");
        }

        static AgentModelUpdate ChatUpdate(string text)
        {
            return new AgentChatModelUpdate(new ChatResponseUpdate
            {
                Contents = new List<AIContent> { new TextContent(text) }
            });
        }

        // Act
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in middleware.WrapModelTurnStreamingAsync(request, Handler, CancellationToken.None)!)
        {
            updates.Add(update.ChatUpdate!);
        }

        // Assert
        Assert.Single(updates);
        Assert.Equal("Success", ((TextContent)updates[0].Contents[0]).Text);
        Assert.Equal(1, attempts); // No retry
    }

    [Fact]
    public async Task WrapModelTurnStreamingAsync_FailsOnce_RetriesSuccessfully()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            ModelRetries = new()
            {
                MaxRetries = 3,
                RetryDelay = TimeSpan.FromMilliseconds(10)
            }
        };
        var middleware = new RetryMiddleware(config);
        var mockClient = new FakeChatClient();
        var request = CreateAgentModelTurnRequest(mockClient);

        int attempts = 0;
        async IAsyncEnumerable<AgentModelUpdate> Handler(AgentModelTurnRequest req)
        {
            attempts++;
            if (attempts == 1)
                throw new InvalidOperationException("Transient error");

            yield return ChatUpdate("Success");
        }

        static AgentModelUpdate ChatUpdate(string text)
        {
            return new AgentChatModelUpdate(new ChatResponseUpdate
            {
                Contents = new List<AIContent> { new TextContent(text) }
            });
        }

        // Act
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in middleware.WrapModelTurnStreamingAsync(request, Handler, CancellationToken.None)!)
        {
            updates.Add(update.ChatUpdate!);
        }

        // Assert
        Assert.Single(updates);
        Assert.Equal("Success", ((TextContent)updates[0].Contents[0]).Text);
        Assert.Equal(2, attempts); // Initial + 1 retry
    }

    [Fact]
    public async Task WrapModelTurnStreamingAsync_ClientError_DoesNotRetry()
    {
        // Arrange
        var providerHandler = new TestProviderErrorHandler
        {
            ErrorDetails = new ProviderErrorDetails
            {
                Category = ErrorCategory.ClientError // Don't retry
            },
            ShouldRetry = false
        };

        var config = new RetryPolicySection
        {
            ModelRetries = new() { MaxRetries = 3 }
        };
        var middleware = new RetryMiddleware(config, providerHandler);
        var mockClient = new FakeChatClient();
        var request = CreateAgentModelTurnRequest(mockClient);

        int attempts = 0;
        async IAsyncEnumerable<AgentModelUpdate> Handler(AgentModelTurnRequest req)
        {
            attempts++;
            throw new InvalidOperationException("Client error");
            yield break; // Never reached
        }

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var update in middleware.WrapModelTurnStreamingAsync(request, Handler, CancellationToken.None)!)
            {
                // Should never reach here
            }
        });

        Assert.Equal(1, attempts); // No retry for client errors
    }

    [Fact]
    public async Task WrapModelTurnStreamingAsync_RateLimitError_RespectsRetryAfter()
    {
        // Arrange
        var providerHandler = new TestProviderErrorHandler
        {
            ErrorDetails = new ProviderErrorDetails
            {
                Category = ErrorCategory.RateLimitRetryable,
                RetryAfter = TimeSpan.FromMilliseconds(200)
            }
        };

        var config = new RetryPolicySection
        {
            ModelRetries = new()
            {
                MaxRetries = 3,
                UseProviderRetryDelays = true
            }
        };
        var middleware = new RetryMiddleware(config, providerHandler);
        var mockClient = new FakeChatClient();
        var request = CreateAgentModelTurnRequest(mockClient);

        int attempts = 0;
        var startTime = DateTime.UtcNow;
        async IAsyncEnumerable<AgentModelUpdate> Handler(AgentModelTurnRequest req)
        {
            attempts++;
            if (attempts == 1)
                throw new InvalidOperationException("Rate limit");

            yield return ChatUpdate("Success");
        }

        static AgentModelUpdate ChatUpdate(string text)
        {
            return new AgentChatModelUpdate(new ChatResponseUpdate
            {
                Contents = new List<AIContent> { new TextContent(text) }
            });
        }

        // Act
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in middleware.WrapModelTurnStreamingAsync(request, Handler, CancellationToken.None)!)
        {
            updates.Add(update.ChatUpdate!);
        }
        var elapsed = DateTime.UtcNow - startTime;

        // Assert
        Assert.Single(updates);
        Assert.Equal(2, attempts);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(180)); // Respects Retry-After
    }

    [Fact]
    public async Task WrapModelTurnStreamingAsync_FailsDuringStreaming_Retries()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            ModelRetries = new()
            {
                MaxRetries = 3,
                RetryDelay = TimeSpan.FromMilliseconds(10)
            }
        };
        var middleware = new RetryMiddleware(config);
        var mockClient = new FakeChatClient();
        var request = CreateAgentModelTurnRequest(mockClient);

        int attempts = 0;
        async IAsyncEnumerable<AgentModelUpdate> Handler(AgentModelTurnRequest req)
        {
            attempts++;
            if (attempts == 1)
            {
                // Fail during streaming
                yield return ChatUpdate("Partial");
                throw new InvalidOperationException("Streaming error");
            }

            yield return ChatUpdate("Success");
        }

        static AgentModelUpdate ChatUpdate(string text)
        {
            return new AgentChatModelUpdate(new ChatResponseUpdate
            {
                Contents = new List<AIContent> { new TextContent(text) }
            });
        }

        // Act
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in middleware.WrapModelTurnStreamingAsync(request, Handler, CancellationToken.None)!)
        {
            updates.Add(update.ChatUpdate!);
        }

        // Assert
        // Progressive streaming behavior: Both tokens are yielded immediately (no buffering).
        // The "Partial" token streams first, then error occurs, then retry streams "Success".
        // Consumers should listen for ModelCallRetryEvent to clear partial content from UI.
        // This follows the Gemini CLI pattern: show partial response, then clear on retry.
        Assert.Equal(2, updates.Count); // "Partial" from failed attempt + "Success" from retry
        Assert.Equal("Success", ((TextContent)updates[1].Contents[0]).Text);
        Assert.Equal(2, attempts); // Initial + 1 retry
    }

    [Fact]
    public async Task WrapModelTurnStreamingAsync_ExhaustsRetries_ThrowsException()
    {
        // Arrange
        var config = new RetryPolicySection
        {
            ModelRetries = new()
            {
                MaxRetries = 2,
                RetryDelay = TimeSpan.FromMilliseconds(10)
            }
        };
        var middleware = new RetryMiddleware(config);
        var mockClient = new FakeChatClient();
        var request = CreateAgentModelTurnRequest(mockClient);

        int attempts = 0;
        async IAsyncEnumerable<AgentModelUpdate> Handler(AgentModelTurnRequest req)
        {
            attempts++;
            throw new InvalidOperationException($"Persistent error (attempt {attempts})");
            yield break; // Never reached
        }

        // Act & Assert
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var update in middleware.WrapModelTurnStreamingAsync(request, Handler, CancellationToken.None)!)
            {
                // Should never reach here
            }
        });

        Assert.Equal(3, attempts); // Initial + 2 retries
        Assert.Contains("attempt 3", exception.Message); // Last attempt's error
    }

    #endregion

    #region Replay Eligibility And Exclusions

    [Fact]
    public async Task WrapFunctionCallAsync_ExternalFunction_DoesNotRetryByDefault()
    {
        var config = new RetryPolicySection
        {
            FunctionRetries = new() { MaxRetries = 3, RetryDelay = TimeSpan.Zero }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest(
            AIFunctionFactory.Create(() => "external", "ExternalFunction"));
        var attempts = 0;

        Func<FunctionRequest, Task<object?>> handler = _ =>
        {
            attempts++;
            throw new InvalidOperationException("Transient");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task WrapFunctionCallAsync_IdempotentFunction_Retries()
    {
        var config = new RetryPolicySection
        {
            FunctionRetries = new() { MaxRetries = 1, RetryDelay = TimeSpan.Zero }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest(CreateHpdFunction(ReplayPolicy.Idempotent));
        var attempts = 0;

        Func<FunctionRequest, Task<object?>> handler = _ =>
        {
            attempts++;
            if (attempts == 1)
                throw new InvalidOperationException("Transient");
            return Task.FromResult<object?>("Success");
        };

        var result = await middleware.WrapFunctionCallAsync(
            request,
            handler,
            CancellationToken.None);

        Assert.Equal("Success", result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task WrapFunctionCallAsync_ActionReplayOverride_ControlsEligibility()
    {
        var config = new RetryPolicySection
        {
            FunctionRetries = new() { MaxRetries = 1, RetryDelay = TimeSpan.Zero }
        };
        var middleware = new RetryMiddleware(config);
        var function = CreateActionFunction();

        foreach (var (action, expectedAttempts) in new[]
                 {
                     ("read", 2),
                     ("write", 1)
                 })
        {
            var request = CreateFunctionRequest(function) with
            {
                InvocationMode = new ResolvedFunctionInvocation
                {
                    Action = action,
                    Mode = AgentInvocationMode.Synchronous,
                    Policy = AgentInvocationModePolicy.SynchronousOnly,
                    Handling = AgentInvocationModeHandling.Runtime
                }
            };
            var attempts = 0;

            Func<FunctionRequest, Task<object?>> handler = _ =>
            {
                attempts++;
                if (attempts == 1)
                    throw new InvalidOperationException("Transient");
                return Task.FromResult<object?>("Success");
            };

            if (expectedAttempts == 1)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));
            }
            else
            {
                await middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None);
            }

            Assert.Equal(expectedAttempts, attempts);
        }
    }

    [Fact]
    public async Task WrapFunctionCallAsync_ExactFunctionExclusion_DoesNotRetry()
    {
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 2,
                RetryDelay = TimeSpan.Zero,
                Exclude = new() { Functions = ["ExcludedFunction"] }
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest(
            CreateHpdFunction(ReplayPolicy.Idempotent, "ExcludedFunction"));
        var attempts = 0;

        Func<FunctionRequest, Task<object?>> handler = _ =>
        {
            attempts++;
            throw new InvalidOperationException("Transient");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task WrapFunctionCallAsync_ExactHarnessExclusion_DoesNotRetry()
    {
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 2,
                RetryDelay = TimeSpan.Zero,
                Exclude = new() { Harnesses = ["ComputerHarness"] }
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest(CreateHpdFunction(ReplayPolicy.Idempotent)) with
        {
            ToolHarnessName = "ComputerHarness"
        };
        var attempts = 0;

        Func<FunctionRequest, Task<object?>> handler = _ =>
        {
            attempts++;
            throw new InvalidOperationException("Transient");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task WrapFunctionCallAsync_ExactActionExclusion_DoesNotRetry()
    {
        var config = new RetryPolicySection
        {
            FunctionRetries = new()
            {
                MaxRetries = 2,
                RetryDelay = TimeSpan.Zero,
                Exclude = new()
                {
                    Actions =
                    [
                        new ActionRetryExclusion
                        {
                            Function = "ActionFunction",
                            Action = "read"
                        }
                    ]
                }
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateFunctionRequest(CreateActionFunction()) with
        {
            InvocationMode = new ResolvedFunctionInvocation
            {
                Action = "read",
                Mode = AgentInvocationMode.Synchronous,
                Policy = AgentInvocationModePolicy.SynchronousOnly,
                Handling = AgentInvocationModeHandling.Runtime
            }
        };
        var attempts = 0;

        Func<FunctionRequest, Task<object?>> handler = _ =>
        {
            attempts++;
            throw new InvalidOperationException("Transient");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            middleware.WrapFunctionCallAsync(request, handler, CancellationToken.None));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task WrapModelTurnStreamingAsync_FunctionExclusion_DoesNotDisableModelRetry()
    {
        var config = new RetryPolicySection
        {
            ModelRetries = new() { MaxRetries = 1, RetryDelay = TimeSpan.Zero },
            FunctionRetries = new()
            {
                MaxRetries = 0,
                Exclude = new() { Functions = ["ExcludedFunction"] }
            }
        };
        var middleware = new RetryMiddleware(config);
        var request = CreateAgentModelTurnRequest(new FakeChatClient());
        var attempts = 0;

        async IAsyncEnumerable<AgentModelUpdate> Handler(AgentModelTurnRequest _)
        {
            attempts++;
            if (attempts == 1)
                throw new InvalidOperationException("Transient");
            yield return new AgentChatModelUpdate(new ChatResponseUpdate
            {
                Contents = [new TextContent("Success")]
            });
        }

        await foreach (var _ in middleware.WrapModelTurnStreamingAsync(
                           request,
                           Handler,
                           CancellationToken.None)!)
        {
        }

        Assert.Equal(2, attempts);
    }

    #endregion

    #region Test Doubles

    private static AIFunction CreateHpdFunction(
        ReplayPolicy replay,
        string name = "IdempotentFunction") =>
        HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("test"),
            new HPDAIFunctionFactoryOptions
            {
                Name = name,
                Replay = replay
            });

    private static AIFunction CreateActionFunction()
    {
        var actions = CreateActionPolicies();
        var contract = new AIFunctionOperationContract
        {
            ActionArgumentName = "command",
            Discriminator = "action",
            Actions = actions
        };
        using var document = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "command": {
                  "oneOf": [
                    {
                      "type": "object",
                      "properties": { "action": { "type": "string", "const": "read" } },
                      "additionalProperties": false,
                      "required": ["action"]
                    },
                    {
                      "type": "object",
                      "properties": { "action": { "type": "string", "const": "write" } },
                      "additionalProperties": false,
                      "required": ["action"]
                    }
                  ]
                }
              },
              "additionalProperties": false,
              "required": ["command"]
            }
            """);
        return HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("test"),
            new HPDAIFunctionFactoryOptions
            {
                Name = "ActionFunction",
                VerifiedActionComposition = new VerifiedAIFunctionActionComposition(
                    document.RootElement.Clone(),
                    contract)
            });
    }

    private static Dictionary<string, AIFunctionActionPolicy> CreateActionPolicies()
    {
        static AIFunctionActionPolicy Policy(ReplayPolicy replay) => new()
        {
            InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly,
            InvocationModeHandling = AgentInvocationModeHandling.Runtime,
            Replay = replay,
            Permission = new AIFunctionPermissionDeclaration
            {
                RequiresPermission = false,
                Authority = "function/ActionFunction/action/test",
                Source = PermissionDeclarationSource.FrameworkDefault
            }
        };

        return new Dictionary<string, AIFunctionActionPolicy>(StringComparer.Ordinal)
        {
            ["read"] = Policy(ReplayPolicy.Idempotent),
            ["write"] = Policy(ReplayPolicy.Never)
        };
    }

    private class TestProviderErrorHandler : IProviderErrorHandler
    {
        public ProviderErrorDetails? ErrorDetails { get; set; }
        public bool ShouldRetry { get; set; } = true;

        public ProviderErrorDetails? ParseError(Exception exception)
        {
            return ErrorDetails;
        }

        public TimeSpan? GetRetryDelay(
            ProviderErrorDetails details,
            int attempt,
            TimeSpan initialDelay,
            double multiplier,
            TimeSpan maxDelay)
        {
            if (!ShouldRetry)
                return null;

            if (details.RetryAfter.HasValue)
                return details.RetryAfter;

            // Default exponential backoff
            var delay = TimeSpan.FromMilliseconds(
                initialDelay.TotalMilliseconds * Math.Pow(multiplier, attempt));

            return delay > maxDelay ? maxDelay : delay;
        }

        public bool RequiresSpecialHandling(ProviderErrorDetails details)
        {
            return false;
        }
    }

    #endregion

    private static AgentContext CreateAgentContext(AgentLoopState? state = null)
    {
        var agentState = state ?? AgentLoopState.InitialSafe(
            messages: Array.Empty<ChatMessage>(),
            messageTurnId: "test-run",
            agentName: "TestAgent");

        return new AgentContext(
            "TestAgent",
            agentState,
            new HPD.Events.Core.EventCoordinator(),
            new global::HPD.Agent.Session("test-session"),
            new global::HPD.Agent.Thread("test-session", "test-agent"),
            CancellationToken.None);
    }

    private static BeforeToolExecutionContext CreateBeforeToolExecutionContext(
        ChatMessage? response = null,
        List<FunctionCallContent>? toolCalls = null,
        AgentLoopState? state = null)
    {
        var agentContext = CreateAgentContext(state);
        response ??= new ChatMessage(ChatRole.Assistant, []);
        toolCalls ??= new List<FunctionCallContent>();
        return agentContext.AsBeforeToolExecution(response, toolCalls, new AgentRunConfig());
    }

    private static AfterMessageTurnContext CreateAfterMessageTurnContext(
        AgentLoopState? state = null,
        List<ChatMessage>? turnHistory = null)
    {
        var agentContext = CreateAgentContext(state);
        var finalResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Test response"));
        turnHistory ??= new List<ChatMessage>();
        return agentContext.AsAfterMessageTurn(finalResponse, turnHistory, new AgentRunConfig());
    }

    private static AgentModelTurnRequest CreateAgentModelTurnRequest(IChatClient? client = null)
    {
        client ??= new FakeChatClient();
        var messages = new List<ChatMessage> { new ChatMessage(ChatRole.User, "Test") };
        var options = new ChatOptions();
        var state = AgentLoopState.InitialSafe(
            messages: messages,
            messageTurnId: "test-run",
            agentName: "TestAgent");

        return new AgentModelTurnRequest
        {
            Transport = AgentModelTransport.Chat,
            ChatModel = client,
            Messages = messages,
            Options = options,
            State = state,
            Iteration = 0
        };
    }

}
