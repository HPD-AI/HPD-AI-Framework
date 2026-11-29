using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using HPD.Agent;

namespace HPD.Agent.ToolHarness.WebSearch;

/// <summary>
/// Extension methods for AgentBuilder to configure web search providers with type-safe fluent builders.
/// </summary>
/// <remarks>Each method writes the builder's definition through the <see cref="AgentConfigWebSearchExtensions"/> method of the same name.</remarks>
public static class AgentBuilderWebSearchExtensions
{
    /// <summary>
    /// Configures Tavily web search provider with fluent builder pattern
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configure">Configuration action for Tavily settings</param>
    /// <returns>The agent builder for chaining</returns>
    public static AgentBuilder WithTavilyWebSearch(this AgentBuilder builder,
        Func<ITavilyWebSearchBuilder, ITavilyWebSearchBuilder> configure)
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        builder.Config.WithTavilyWebSearch(configure);
        return builder;
    }

    /// <summary>
    /// Configures Tavily web search provider with default settings. The API key must be supplied through
    /// <c>WithApiKey</c>, so this overload fails without one.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <returns>The agent builder for chaining</returns>
    public static AgentBuilder WithTavilyWebSearch(this AgentBuilder builder)
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        builder.Config.WithTavilyWebSearch();
        return builder;
    }

    /// <summary>
    /// Sets the default web search provider to use when no provider is specified.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="providerName">Name of a provider already configured on this builder.</param>
    /// <returns>The agent builder for chaining</returns>
    /// <exception cref="InvalidOperationException">No web search provider is configured yet.</exception>
    /// <exception cref="ArgumentException">The provider is not configured.</exception>
    public static AgentBuilder WithDefaultWebSearchProvider(this AgentBuilder builder, string providerName)
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        builder.Config.WithDefaultWebSearchProvider(providerName);
        return builder;
    }
}

/// <summary>Adds web search providers to an agent definition with type-safe fluent builders.</summary>
/// <remarks>
/// The configured connectors live on the definition: the web search harness reference holds a
/// <see cref="WebSearchTools"/> instance and its <see cref="WebSearchContext"/> as process-local parts
/// (<see cref="ToolHarnessReference.Instance"/> and <see cref="ToolHarnessReference.Context"/>), so every agent
/// built from the definition searches with the same connectors.
/// </remarks>
public static class AgentConfigWebSearchExtensions
{
    /// <summary>Adds the Tavily web search provider, configured with a fluent builder.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Sets the Tavily options, including the API key.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="InvalidOperationException">The API key is missing, or Tavily is already configured.</exception>
    public static AgentConfig WithTavilyWebSearch(this AgentConfig config,
        Func<ITavilyWebSearchBuilder, ITavilyWebSearchBuilder> configure)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));
        if (configure == null) throw new ArgumentNullException(nameof(configure));

        var configuredBuilder = configure(new TavilyWebSearchBuilder());
        var connector = ((IWebSearchProviderBuilder<ITavilyWebSearchBuilder>)configuredBuilder).Build();
        return AddWebSearchConnector(config, connector);
    }

    /// <summary>
    /// Adds the Tavily web search provider with default settings. The API key must be supplied through
    /// <c>WithApiKey</c>, so this overload fails without one.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="InvalidOperationException">The API key is missing, or Tavily is already configured.</exception>
    public static AgentConfig WithTavilyWebSearch(this AgentConfig config)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));

        var connector = ((IWebSearchProviderBuilder<ITavilyWebSearchBuilder>)new TavilyWebSearchBuilder()).Build();
        return AddWebSearchConnector(config, connector);
    }

    /// <summary>Sets the default web search provider to use when no provider is specified.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="providerName">Name of a provider already configured on this definition.</param>
    /// <returns>The same definition.</returns>
    /// <exception cref="InvalidOperationException">No web search provider is configured yet.</exception>
    /// <exception cref="ArgumentException">The provider is not configured.</exception>
    public static AgentConfig WithDefaultWebSearchProvider(this AgentConfig config, string providerName)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));
        if (string.IsNullOrWhiteSpace(providerName)) throw new ArgumentException("Provider name cannot be empty", nameof(providerName));

        var reference = FindWebSearchReference(config)
            ?? throw new InvalidOperationException(
                "Configure a web search provider (for example WithTavilyWebSearch) before choosing the default provider.");
        var current = (WebSearchContext)reference.Context!;
        if (!current.HasProvider(providerName))
            throw new ArgumentException(
                $"Web search provider '{providerName}' is not configured. Configured providers: {current.ConfiguredProviders}.",
                nameof(providerName));
        SetContext(reference, new WebSearchContext(current.Connectors, providerName));
        return config;
    }

    private static AgentConfig AddWebSearchConnector(AgentConfig config, IWebSearchConnector connector)
    {
        if (FindWebSearchReference(config) is { } reference)
        {
            var current = (WebSearchContext)reference.Context!;
            if (current.HasProvider(connector.ProviderName))
                throw new InvalidOperationException(
                    $"Web search provider '{connector.ProviderName}' is already configured.");
            SetContext(reference, new WebSearchContext(
                current.Connectors.Append(connector),
                current.RequestedDefaultProvider));
            return config;
        }

        var context = new WebSearchContext([connector]);
        config.WithToolHarness(new WebSearchTools(context), context);
        // The context's provider flags drive conditional functions; it stays live on the reference.
        var registered = FindWebSearchReference(config)
            ?? throw new InvalidOperationException("The web search harness was not registered.");
        registered.Context = context;
        return config;
    }

    private static ToolHarnessReference? FindWebSearchReference(AgentConfig config) =>
        config.ToolHarnesses.FirstOrDefault(static reference => reference.Instance is WebSearchTools);

    private static void SetContext(ToolHarnessReference reference, WebSearchContext context)
    {
        reference.Instance = new WebSearchTools(context);
        reference.Context = context;
        reference.Metadata = null;
    }
}

internal class BraveWebSearchBuilder : IBraveWebSearchBuilder
{
    private readonly BraveConfig _config = new();
    private readonly IConfiguration? _configuration;

    public BraveWebSearchBuilder(IConfiguration? configuration = null)
    {
        _configuration = configuration;
    }
    
    public IBraveWebSearchBuilder WithApiKey(string apiKey)
    {
        _config.ApiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
        return this;
    }
    
    public IBraveWebSearchBuilder WithTimeout(TimeSpan timeout)
    {
        _config.Timeout = timeout;
        return this;
    }
    
    public IBraveWebSearchBuilder WithRetryPolicy(int retries, TimeSpan delay)
    {
        _config.RetryCount = retries;
        _config.RetryDelay = delay;
        return this;
    }
    
    public IBraveWebSearchBuilder OnError(Action<Exception> errorHandler)
    {
        _config.ErrorHandler = errorHandler;
        return this;
    }
    
    public IBraveWebSearchBuilder WithSafeSearch(BraveSafeSearch safeSearch)
    {
        _config.SafeSearch = safeSearch;
        return this;
    }
    
    public IBraveWebSearchBuilder WithCountry(string countryCode)
    {
        _config.Country = countryCode;
        return this;
    }
    
    public IBraveWebSearchBuilder WithSearchLanguage(string language)
    {
        _config.SearchLanguage = language;
        return this;
    }
    
    public IBraveWebSearchBuilder WithUILanguage(string uiLanguage)
    {
        _config.UILanguage = uiLanguage;
        return this;
    }
    
    public IBraveWebSearchBuilder WithResultFilter(string filter)
    {
        _config.ResultFilter = filter;
        return this;
    }
    
    public IBraveWebSearchBuilder WithUnits(BraveUnits units)
    {
        _config.Units = units;
        return this;
    }
    
    public IBraveWebSearchBuilder EnableSpellCheck(bool enable = true)
    {
        _config.SpellCheck = enable;
        return this;
    }
    
    public IBraveWebSearchBuilder EnableExtraSnippets(bool enable = true)
    {
        _config.ExtraSnippets = enable;
        return this;
    }
    
    
    
    IWebSearchConnector IWebSearchProviderBuilder<IBraveWebSearchBuilder>.Build()
    {
        // If no API key was provided manually, try to resolve it from configuration
        if (string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            _config.ApiKey = _configuration?["Brave:ApiKey"] ?? string.Empty;
        }
        // Apply fixed defaults for Brave
        if (!_config.Timeout.HasValue) _config.Timeout = TimeSpan.FromSeconds(30);
        if (string.IsNullOrWhiteSpace(_config.Country)) _config.Country = "US";
        
        _config.Validate();
        // TODO: Implement BraveConnector
        throw new NotImplementedException("BraveConnector implementation coming in next iteration");
    }
}

internal class BingWebSearchBuilder : IBingWebSearchBuilder
{
    private readonly BingConfig _config = new();
    private readonly IConfiguration? _configuration;

    public BingWebSearchBuilder(IConfiguration? configuration = null)
    {
        _configuration = configuration;
    }
    
    public IBingWebSearchBuilder WithApiKey(string apiKey)
    {
        _config.ApiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
        return this;
    }
    
    public IBingWebSearchBuilder WithTimeout(TimeSpan timeout)
    {
        _config.Timeout = timeout;
        return this;
    }
    
    public IBingWebSearchBuilder WithRetryPolicy(int retries, TimeSpan delay)
    {
        _config.RetryCount = retries;
        _config.RetryDelay = delay;
        return this;
    }
    
    public IBingWebSearchBuilder OnError(Action<Exception> errorHandler)
    {
        _config.ErrorHandler = errorHandler;
        return this;
    }
    
    public IBingWebSearchBuilder WithEndpoint(string endpoint)
    {
        _config.Endpoint = endpoint;
        return this;
    }
    
    public IBingWebSearchBuilder WithMarket(string market)
    {
        _config.Market = market;
        return this;
    }
    
    public IBingWebSearchBuilder WithSafeSearch(BingSafeSearch safeSearch)
    {
        _config.SafeSearch = safeSearch;
        return this;
    }
    
    public IBingWebSearchBuilder WithFreshness(BingFreshness freshness)
    {
        _config.Freshness = freshness;
        return this;
    }
    
    public IBingWebSearchBuilder WithResponseFilter(string filter)
    {
        _config.ResponseFilter = filter;
        return this;
    }
    
    public IBingWebSearchBuilder EnableShoppingSearch(bool enable = true)
    {
        _config.ShoppingSearch = enable;
        return this;
    }
    
    public IBingWebSearchBuilder WithTextDecorations(bool enable = true)
    {
        _config.TextDecorations = enable;
        return this;
    }
    
    public IBingWebSearchBuilder WithTextFormat(BingTextFormat format)
    {
        _config.TextFormat = format;
        return this;
    }
    
    
    IWebSearchConnector IWebSearchProviderBuilder<IBingWebSearchBuilder>.Build()
    {
        // If no API key was provided manually, try to resolve it from configuration
        if (string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            _config.ApiKey = _configuration?["Bing:ApiKey"] ?? string.Empty;
        }
        // Apply fixed defaults for Bing
        if (!_config.Timeout.HasValue) _config.Timeout = TimeSpan.FromSeconds(30);
        if (string.IsNullOrWhiteSpace(_config.Market)) _config.Market = "en-US";

        _config.Validate();
        // TODO: Implement BingConnector
        throw new NotImplementedException("BingConnector implementation coming in next iteration");
    }
}
