using System;
using System.Collections.Generic;
using System.IO;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.OnnxRuntime;

/// <summary>
/// Extension methods for AgentBuilder to configure ONNX Runtime GenAI as the AI provider.
/// </summary>
public static class AgentBuilderExtensions
{
    /// <summary>
    /// Configures the agent to use ONNX Runtime GenAI for local model inference.
    /// </summary>
    public static AgentBuilder WithOnnxRuntime(
        this AgentBuilder builder,
        string modelPath,
        Action<OnnxRuntimeProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOnnxRuntime(modelPath, configure);
        builder.ProviderRegistry.Register(new OnnxRuntimeProvider());
        return builder;
    }

    /// <summary>
    /// Adds ONNX Runtime GenAI-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithOnnxRuntimeChatRequestOptions(
        this AgentBuilder builder,
        OnnxRuntimeChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOnnxRuntimeChatRequestOptions(options);
        return builder;
    }

    /// <summary>
    /// Adds ONNX Runtime GenAI-specific runtime chat request options to the chat defaults.
    /// </summary>
    public static AgentBuilder WithOnnxRuntimeChatRequestOptions(
        this AgentBuilder builder,
        Action<OnnxRuntimeChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOnnxRuntimeChatRequestOptions(configure);
        return builder;
    }
}
