namespace HPD.Agent.ToolHarness.Computer;

/// <summary>Adds the computer harness to an agent definition in its other shape: one tool, and views that come by themselves.</summary>
public static class AgentConfigComputerExtensions
{
    /// <summary>
    /// Adds the computer harness with automatic views: the agent is given Act alone, and each answer shows it the desktop
    /// (<see cref="ComputerViewConfig.Automatic"/>). For Observe, Act and Capture as tools, use
    /// <c>WithToolHarness&lt;ComputerToolHarness&gt;()</c>.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="settings">The harness's settings; null keeps those the definition has, or the defaults.</param>
    /// <param name="opening">
    /// What the agent is shown once it has opened the computer tools. Null: text and a picture, or nothing when
    /// <paramref name="settings"/> name a <see cref="ComputerHarnessConfig.HelperPath"/>, which the first look cannot use
    /// (<see cref="ComputerViewConfig.Opening"/>); the first Act answer then shows all of the window.
    /// </param>
    /// <returns>The same definition.</returns>
    /// <remarks>
    /// It writes what <c>WithToolHarness</c> with these settings and <c>WithTool&lt;ComputerToolHarness&gt;("Act")</c> write,
    /// so the definition is saved and loaded as any other. A function named with <c>WithTool</c> besides is given too.
    /// </remarks>
    /// <example>
    /// <code>
    /// config.WithAutomaticComputer();
    /// config.WithAutomaticComputer(new ComputerHarnessConfig { KeepScreenshots = 20 }, OpeningView.Text);
    /// </code>
    /// </example>
    public static AgentConfig WithAutomaticComputer(this AgentConfig config, ComputerHarnessConfig? settings = null, OpeningView? opening = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.WithToolHarness<ComputerToolHarness>(options =>
        {
            if (settings is not null) options.Configure(settings);
            options.ConfigureMiddleware<ComputerViewMiddleware>(new ComputerViewConfig
            {
                Automatic = true,
                Opening = opening ?? (settings?.HelperPath is null ? OpeningView.Both : OpeningView.None),
            });
        }).WithTool<ComputerToolHarness>(nameof(ComputerToolHarness.Act));
    }
}
