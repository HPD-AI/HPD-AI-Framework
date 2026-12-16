// Copyright (c) 2025 Einstein Essibu. All rights reserved.

using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Image;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Middleware;

public class ImageMiddlewareTests
{
    [Fact]
    public void Constructor_WithNullStrategy_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            new ImageMiddleware(null!, new ImageMiddlewareOptions()));
    }

    [Fact]
    public void Constructor_WithNullOptions_UsesDefaultOptions()
    {
        // Arrange
        var strategy = new PassThroughImageStrategy();

        // Act
        var middleware = new ImageMiddleware(strategy, options: null);

        // Assert - No exception, middleware created successfully
        Assert.NotNull(middleware);
    }

    [Fact]
    public void AgentConfigExtension_WithImageHandling_AddsMiddleware()
    {
        // Arrange
        var builder = new AgentConfig();

        // Act
        var result = builder.WithImageHandling();

        // Assert - Returns a new definition that carries the image handling; the original is unchanged
        Assert.NotSame(builder, result);
        Assert.Null(builder.ImageHandling);
        Assert.NotNull(result.ImageHandling);
    }

    [Fact]
    public void AgentConfigExtension_WithCustomOptions_UsesPassThroughByDefault()
    {
        // Arrange
        var builder = new AgentConfig();
        var options = new ImageMiddlewareOptions
        {
            ProcessingStrategy = ImageProcessingStrategy.PassThrough
        };

        // Act
        var result = builder.WithImageHandling(options);

        // Assert - Returns a new definition that carries the image handling; the original is unchanged
        Assert.NotSame(builder, result);
        Assert.Null(builder.ImageHandling);
        Assert.NotNull(result.ImageHandling);
    }

    [Fact]
    public void AgentConfigExtension_WithNullOptions_ThrowsBeforeMutatingDefinition()
    {
        var builder = new AgentConfig();

        Assert.Throws<ArgumentNullException>(() =>
            builder.WithImageHandling((ImageMiddlewareOptions)null!));
        Assert.Null(builder.ImageHandling);
    }

    [Fact]
    public void AgentConfigExtension_WithNullStrategy_ThrowsBeforeMutatingDefinition()
    {
        var builder = new AgentConfig();

        Assert.Throws<ArgumentNullException>(() =>
            builder.WithImageHandling((IImageStrategy)null!));
        Assert.Null(builder.ImageHandling);
    }

    [Fact]
    public void AgentConfigExtension_WithUnknownStrategy_ThrowsArgumentException()
    {
        // Arrange
        var builder = new AgentConfig();
        var options = new ImageMiddlewareOptions
        {
            ProcessingStrategy = "UnknownStrategy"
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() =>
            builder.WithImageHandling(options));
    }

    [Fact]
    public void AgentConfigExtension_WithCustomStrategy_AddsMiddleware()
    {
        // Arrange
        var builder = new AgentConfig();
        var customStrategy = new PassThroughImageStrategy();

        // Act
        var result = builder.WithImageHandling(customStrategy);

        // Assert - Returns a new definition that carries the image handling; the original is unchanged
        Assert.NotSame(builder, result);
        Assert.Null(builder.ImageHandling);
        Assert.NotNull(result.ImageHandling);
    }

    [Fact]
    public void ImageMiddlewareOptions_DefaultStrategy_IsPassThrough()
    {
        // Arrange & Act
        var options = new ImageMiddlewareOptions();

        // Assert
        Assert.Equal(ImageProcessingStrategy.PassThrough, options.ProcessingStrategy);
    }

    [Fact]
    public void ImageProcessingStrategy_ExportsOnlyImplementedStrategies()
    {
        // Assert
        Assert.Equal("PassThrough", ImageProcessingStrategy.PassThrough);
        Assert.Equal(
            ["PassThrough"],
            typeof(ImageProcessingStrategy)
                .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Select(field => field.Name)
                .Order());
    }

    private sealed class MarkerMiddleware : IAgentMiddleware
    {
    }
}
