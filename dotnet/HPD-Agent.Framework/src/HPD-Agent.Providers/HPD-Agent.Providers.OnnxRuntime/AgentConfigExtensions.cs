using System;
using System.Collections.Generic;
using System.IO;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.OnnxRuntime;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures the agent to use ONNX Runtime GenAI for local model inference.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOnnxRuntime(
        this AgentConfig config,
        string modelPath,
        Action<OnnxRuntimeProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ArgumentException("Model path is required for ONNX Runtime provider.", nameof(modelPath));

        if (!Directory.Exists(modelPath))
            throw new DirectoryNotFoundException($"Model path does not exist: {modelPath}");

        var providerConfig = new OnnxRuntimeProviderConfig
        {
            ModelPath = modelPath
        };

        configure?.Invoke(providerConfig);
        ValidateProviderConfig(providerConfig, configure);

        var chatConfig = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "onnx-runtime",
                Authentication = new AnonymousProviderAuthentication()
            },
            ModelName = Path.GetFileName(modelPath)
        };

        config.SetChatClientConfig(chatConfig);
        chatConfig.ProviderConfig = providerConfig;

        return config;
    }

    /// <summary>
    /// Adds ONNX Runtime GenAI-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOnnxRuntimeChatRequestOptions(
        this AgentConfig config,
        OnnxRuntimeChatRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        var chatConfig = config.EnsureChatClientConfig();
        options.ApplyTo(chatConfig);

        return config;
    }

    /// <summary>
    /// Adds ONNX Runtime GenAI-specific runtime chat request options to the chat defaults.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOnnxRuntimeChatRequestOptions(
        this AgentConfig config,
        Action<OnnxRuntimeChatRequestOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new OnnxRuntimeChatRequestOptions();
        configure(options);
        return config.WithOnnxRuntimeChatRequestOptions(options);
    }

    private static void ValidateProviderConfig(
        OnnxRuntimeProviderConfig config,
        Action<OnnxRuntimeProviderConfig>? configure)
    {
        if (string.IsNullOrWhiteSpace(config.ModelPath))
        {
            throw new ArgumentException(
                "ModelPath is required for ONNX Runtime provider.",
                nameof(configure));
        }

        var errors = new List<ProviderValidationIssue>();
        OnnxRuntimeProvider.ValidateProviderOptions(config, errors);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join("; ", errors.Select(static issue => issue.Message)), nameof(configure));
    }


}
