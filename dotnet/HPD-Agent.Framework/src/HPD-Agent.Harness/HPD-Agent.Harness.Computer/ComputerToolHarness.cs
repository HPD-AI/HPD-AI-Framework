using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Serialization;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.Validation;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>Settings of the computer harness.</summary>
[AgentConfig(Section = "computer")]
public sealed partial record ComputerHarnessConfig : IChecksEnvironment
{
    /// <summary>The budget of one Observe call.</summary>
    public partial TimeSpan ObserveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Elements a read walks, whatever the view asks (the projection's walk budget, D13).</summary>
    public partial int TreeWalkMaxNodes { get; init; } = Vocabulary.ProjectionRules.WalkMaxNodes;

    /// <summary>The character budget of a tree's outline, kept by trimming the lowest-priority parts (each trim says what it hid).</summary>
    public partial int OutlineMaxChars { get; init; } = Vocabulary.ProjectionRules.OutlineMaxChars;

    /// <summary>
    /// How many steps one Act call may have. A longer call is refused before anything is sent, and the refusal names this number.
    /// A low one has the agent look at what it did more often; 1 is one step a call. However many there are, a call ends after a minute.
    /// </summary>
    public partial int MaxStepsPerAct { get; init; } = Vocabulary.ActRules.MaxSteps;

    /// <summary>
    /// The names of the desktop's apps the agent may open (Act's open). Left out, it may open all of them; an empty list is none. What an app
    /// is, its command included, is said once, where the desktop is declared (<see cref="DesktopDefinition.Apps"/>).
    /// </summary>
    public partial ImmutableArray<string> Apps { get; init; }

    /// <summary>
    /// The interaction policy input runs under (physical-vocabulary.yaml <c>policies</c>): <c>headed</c> (the default: a
    /// sandbox desktop is the agent's own, so input may take focus, move the pointer and write the clipboard),
    /// <c>focus_fallback</c> or <c>headless</c> (background routes only).
    /// </summary>
    public partial string Interaction { get; init; } = Vocabulary.InputRouteCatalog.DefaultPolicy;

    /// <summary>
    /// Effects allowed on top of the policy, by name. <c>clipboard_read</c> is in no policy: reading the clipboard
    /// (Observe clipboard) can expose what the user or another app copied, so a host adds it only for a desktop that is
    /// the agent's own.
    /// </summary>
    public partial ImmutableArray<string> AllowEffects { get; init; } = [];

    /// <summary>
    /// What the agent is told of its desktop without asking, between its steps, once it has used a computer tool:
    /// <see cref="ToolHarness.Computer.DesktopAwareness.Off"/> (the default), <c>Windows</c> or <c>Full</c>. The text goes to
    /// the model and is not kept in the conversation.
    /// </summary>
    public partial DesktopAwareness DesktopAwareness { get; init; } = DesktopAwareness.Off;

    /// <summary>
    /// How many screenshots stay in what the model is sent: from this many up to twice as many less one, then the oldest are
    /// left out in one step. Each such step changes old messages, and the provider reads all after them anew at the full price;
    /// a low number does that often, a high one makes long tasks longer to read. The default keeps every request, the first look included, at 20
    /// pictures at most, as some providers take no more. <see cref="ToolOutputSettings.MaxModelMedia"/>, set on the agent or the run, overrides it.
    /// </summary>
    public partial int KeepScreenshots { get; init; } = 10;

    /// <summary>
    /// Whether the desktop is shown without being asked for (the default). The agent then needs Act alone: each answer shows where
    /// it is working in full, the rest in short, and a screenshot when text does not say enough. <see cref="OfferObserve"/> and
    /// <see cref="OfferCapture"/> give it the tools for looking as well. Without it the agent has all three, and looks by asking.
    /// </summary>
    public partial bool AutomaticView { get; init; } = true;

    /// <summary>
    /// With <see cref="AutomaticView"/>: also give the agent Observe, to read what an answer leaves out without going there.
    /// Functions named with <c>WithTool&lt;ComputerToolHarness&gt;(...)</c> are given as named, whatever this and <see cref="OfferCapture"/> say.
    /// </summary>
    public partial bool OfferObserve { get; init; } = false;

    /// <summary>With <see cref="AutomaticView"/>: also give the agent Capture, to take a screenshot whenever it wants one.</summary>
    public partial bool OfferCapture { get; init; } = false;

    /// <summary>With <see cref="AutomaticView"/>: what the agent is shown once it has opened the computer tools.</summary>
    public partial OpeningView Opening { get; init; } = OpeningView.Both;

    /// <summary>The effects input may have, or why the settings name none.</summary>
    internal (Vocabulary.Effect Allowed, ComputerError? Error) Effects()
    {
        if (!Vocabulary.InputRouteCatalog.Policies.Contains(Interaction))
            return (Vocabulary.Effect.None, new ComputerError("invalid_settings", $"computer.interaction '{Interaction}' is not a policy.", "Policies: " + string.Join(", ", Vocabulary.InputRouteCatalog.Policies) + "."));
        if (KeepScreenshots <= 0)
            return (Vocabulary.Effect.None, new ComputerError("invalid_settings", $"computer.keepScreenshots is {KeepScreenshots}.", "It must be positive."));
        if (MaxStepsPerAct <= 0)
            return (Vocabulary.Effect.None, new ComputerError("invalid_settings", $"computer.maxStepsPerAct is {MaxStepsPerAct}.", "It must be positive."));
        var allowed = Vocabulary.InputRouteCatalog.Allowed(Interaction);
        foreach (var name in AllowEffects.IsDefault ? [] : AllowEffects)
        {
            if (!Vocabulary.EffectInfo.TryParse(name, out var effect))
                return (Vocabulary.Effect.None, new ComputerError("invalid_settings", $"computer.allowEffects names '{name}', which is not an effect.", "Effects: " + string.Join(", ", Vocabulary.EffectInfo.All.Select(Vocabulary.EffectInfo.Token)) + "."));
            allowed |= effect;
        }
        return (allowed, null);
    }

    /// <summary>The names of the apps of this desktop that the agent may open.</summary>
    internal IReadOnlyList<string> AppsOf(IAgentDesktop desktop) =>
        [.. desktop.Apps.Select(a => a.Name).Where(name => !Settings.IsSet(this, AppsMember) || Apps.Contains(name))];

    private const string AppsMember = "apps";

    IEnumerable<string> IChecksEnvironment.FindConflicts(EnvironmentSettings agent, EnvironmentFeatures environment)
    {
        if (agent.Desktop?.Name is not { } desktop || environment[EnvironmentFeatureIds.Desktop]?.Parts.FirstOrDefault(p => p.Name == desktop) is not { } part) return [];
        var has = (part.Facts.GetValueOrDefault(EnvironmentFeatureFacts.Apps) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Apps.Where(name => !has.Contains(name)).Select(name =>
            $"computer.apps names '{name}', which desktop '{desktop}' does not have. It has {(has.Length == 0 ? "no apps" : string.Join(", ", has))}.");
    }

    /// <param name="observe">Whether the model has Observe: what is left out then says which call shows it.</param>
    internal ObserveOptions ToObserveOptions(bool observe) => new(ObserveTimeout, TreeWalkMaxNodes, OutlineMaxChars) { Automatic = !observe };

    /// <summary>The functions an agent with this definition is offered; all of them when it does not have the harness.</summary>
    internal static OfferedTools Offered(AgentConfig? config)
    {
        if (Reference(config) is not { } reference) return OfferedTools.All;
        if (reference.Functions is { } named)
            return new(named.Contains(nameof(ComputerToolHarness.Act)), named.Contains(nameof(ComputerToolHarness.Observe)), named.Contains(nameof(ComputerToolHarness.Capture)));
        return In(config) is { AutomaticView: true } settings ? new(true, settings.OfferObserve, settings.OfferCapture) : OfferedTools.All;
    }

    /// <summary>
    /// The harness's settings in an agent's definition, for <see cref="ComputerDesktops"/>, which is handed none. They are
    /// all of it: no member can be changed for a run. Null when the definition does not have the harness.
    /// </summary>
    internal static ComputerHarnessConfig? In(AgentConfig? config) =>
        Reference(config) is not { } reference ? null
        : reference.Config is { } json ? Settings.FromJson<ComputerHarnessConfig>(json, "computer") : new ComputerHarnessConfig();

    /// <summary>The harness's entry in an agent's definition.</summary>
    internal static ToolHarnessReference? Reference(AgentConfig? config) => config?.ToolHarnesses.FirstOrDefault(r => r.Name == Identity);

    private static readonly string Identity =
        $"{typeof(ComputerToolHarness).Assembly.GetName().Name}:{typeof(ComputerToolHarness).Namespace}:{nameof(ComputerToolHarness)}";
}

/// <summary>Which of the harness's functions an agent has, so that nothing it is told names one it has not.</summary>
internal readonly record struct OfferedTools(bool Act, bool Observe, bool Capture)
{
    public static OfferedTools All => new(true, true, true);
}

/// <summary>
/// The computer harness: the agent sees and drives the apps on its desktop, which the runtime's environment has
/// (<see cref="AgentRuntimeBuilder.WithEnvironment"/>). The agent's definition names the desktop only when there are several. Agents given the same one share it.
/// </summary>
/// <remarks>
/// The harness brings its own plumbing: the helper starts on the desktop when a tool first needs it and ends with the desktop. Its functions are building blocks for plans as much as for the
/// model: one result shape each, refs that last for the session, and evidence kept on every value.
/// </remarks>
[ToolHarnessAgentResource(typeof(ComputerDesktops))]
[UsesEnvironment(EnvironmentFeatureIds.Desktop)]
[Collapse("Contains tools for seeing and driving the apps on the desktop.", SystemPrompt = ComputerToolHarnessPrompts.SystemPrompt)]
public partial class ComputerToolHarness
{
    private readonly IConfig<ComputerHarnessConfig> _config;


    /// <summary>Creates the harness with its bound settings.</summary>
    public ComputerToolHarness(IConfig<ComputerHarnessConfig> config) =>
        _config = config ?? throw new ArgumentNullException(nameof(config));

    /// <summary>Reads the desktop: windows, a window's tree, matching elements, an element's properties, text or table cells.</summary>
    // Synchronous only, every action: a read is bounded by ObserveTimeout and its result is what the next step needs.
    // Background would make it an operation whose answer arrives as a notification; model choice would wrap every call's
    // arguments in an invocation envelope. Neither buys anything for a read that returns in milliseconds to seconds.
    [AIFunction(ReadOnly = true, Replay = ReplayPolicy.Idempotent, InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly)]
    [Description(
        "Reads the apps on the desktop through accessibility; changes nothing. windows lists window refs (w1). To find a " +
        "control, prefer find (role, name, text, state) or a narrowed tree: query, interactive, root (an element ref or " +
        "\"focused\") and maxDepth keep the answer small; widen only when the target is missing. After the desktop " +
        "changes, tree with changes: true returns only what was added, changed or removed. read, text and table read " +
        "elements live: name every element you need in one read. text also says how the text is formatted, table with " +
        "formatting how cells look (fill colours too). An unnamed " +
        "field shows near: the words beside it, a guess from the layout. Refs (e12) last for the session; an element that is gone, or a ref that has aged out, is reported " +
        "stale. A value that could not be read is listed under unknown, never shown as empty.")]
    public async Task<ObserveResult> Observe(
        [Description("What to read, chosen by its action.")] ObserveRequest request,
        FunctionExecutionContext context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var settings = _config.For(context);
        var (allowed, invalid) = settings.Effects();
        if (invalid is not null) return new ObserveResult { Ok = false, Error = invalid };
        var (used, error) = await DesktopAsync(context, settings, cancellationToken).ConfigureAwait(false);
        if (used is not var (connection, helper, observed, _)) return new ObserveResult { Ok = false, Error = error };
        return await ComputerObserver.RunAsync(helper.Accessibility, observed, request, settings.ToObserveOptions(observe: true), cancellationToken, connection.Act,
            new ObserveDesk(helper.Windows, allowed)).ConfigureAwait(false);
    }

    /// <summary>Operates the apps on the desktop: a short batch of steps, each proven by a read-back, under one input lock.</summary>
    // Synchronous only: its result is what the next step needs, and input must not run in the background of a turn. Not
    // replayed by the runtime: a call that is run again returns its stored result from the desktop's replay store instead.
    [AIFunction(InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly)]
    [Description(
        "Acts on the desktop's apps: steps run in order, each read back to prove what it did. Steps aim at " +
        "elements by ref (target: \"e12\") or by a live query (find: role, name, text, state, nth), which " +
        "waits up to 3 s for the element to appear, also in a dialog a step before it opened: open, fill in and close one " +
        "in a single call. Prefer element steps (press, check, select, setValue, type with a " +
        "target) over keys: they need no focus. keys and type without a target go to the focused element and are " +
        "refused when focus is not shown to be in the batch's window. Put a wait after a step that changes " +
        "something the next step needs and does not find. The batch stops at the first step that failed, was refused, timed out, or did " +
        "nothing where its read-back should have shown a change; ok is false then, steps say how far it got, and next " +
        "is a read to run. It also stops before a step when a new window of its app opened in front (window_opened) or the user " +
        "sent a message (user_message). retry is safe only for a step that sent nothing. effect change_seen means the window " +
        "changed right after the step: read changes to see whether it did what you wanted, and do not repeat it if so. " +
        "changes shows what changed anywhere in the windows touched, formatting how text looks now, and the whole content of a window that opened (a dialog): its refs can be " +
        "used at once. now says how things stand once the batch is done, changed or not: what has the keyboard, what is " +
        "selected or the words around the cursor (|), and what the text there looks like. Read those before looking again. " +
        "click, drag, hover and scrollAt aim at a ref like every step; no picture is needed. A table's row is selected with select on one of its cells.")]
    public async Task<ActResult> Act(
        [Description("The window to start in and the steps.")] ActRequest request,
        FunctionExecutionContext context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var settings = _config.For(context);
        var automatic = settings.AutomaticView;
        var offered = context.GetAgentResource<ComputerDesktops>()?.Offered ?? OfferedTools.All;
        var total = request.Steps?.Count ?? 0;
        var (allowed, invalid) = settings.Effects();
        if (invalid is not null)
            return new ActResult { Ok = false, Completed = 0, Total = total, NotAttempted = total, InputEmitted = false, Steps = [], Error = invalid };
        var (used, error) = await DesktopAsync(context, settings, cancellationToken).ConfigureAwait(false);
        if (used is not var (connection, helper, observed, desktop) || helper.Accessibility is not { } a11y)
            return new ActResult
            {
                Ok = false, Completed = 0, Total = total, NotAttempted = total, InputEmitted = false, Steps = [],
                Error = error ?? new ComputerError("no_accessibility", "The desktop's helper offers no accessibility backend."),
            };
        var host = new ActHost(a11y, helper.Input, helper.Windows, observed, connection.Act,
            new ActSettings(allowed, settings.AppsOf(desktop), connection.StartApp, settings.ToObserveOptions(offered.Observe)) { MaxSteps = settings.MaxStepsPerAct, View = await ViewAsync().ConfigureAwait(false) },
            helper.Capture, helper.Documents, () => context.UserInputWaiting);
        // The invocation and not the call: a retry runs the same invocation again, while a model that numbers its calls anew in each turn
        // gives the same call id to different ones.
        var result = await ActRunner.RunAsync(host, request, context.InvocationIdentity.InvocationId, cancellationToken).ConfigureAwait(false);
        if (automatic)
            context.ResultMetadata.Set(ComputerView.Parts, await ComputerView.ContentAsync(result, image => context.Outputs.OffloadAsync(image, settings.KeepScreenshots, cancellationToken)).ConfigureAwait(false));
        return result;

        async ValueTask<ViewSettings?> ViewAsync()
        {
            if (!automatic) return null;
            var model = await context.GetModelAsync(HPD.Agent.Providers.ProviderClientFamily.Chat, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new ViewSettings(WithoutImages(model?.Key.ModelName, model?.Capabilities?.InputModalities) is null, offered);
        }
    }

    /// <summary>Takes a screenshot: a window, an element, the display, or a zoom into an earlier capture. Changes nothing.</summary>
    // Synchronous only, as Observe: a read bounded by ObserveTimeout plus the stillness wait. The result is the capture's
    // description as JSON, then the image as its own content part; a refusal is the JSON alone.
    [AIFunction(ReadOnly = true, InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly)]
    [Description(
        "Takes a screenshot of a window (w1), an element (e12), the primary display, or a zoom into part of an earlier " +
        "capture; changes nothing. Observe and Act's answers already tell what is there, what changed, what is selected and how " +
        "text looks: Capture is for what only a picture shows, a drawing, a photo, a chart, or a window that gives no accessibility information. " +
        "Every image has a capture id. For what has no ref, Act's pointer steps name it with a point in that image's pixels " +
        "(at: {capture, x, y}); the harness maps it to the screen. A zoom is a capture of its own: click in its pixels " +
        "with its id. A capture whose window moved since is refused as layout_changed when used; capture again.")]
    public async Task<IReadOnlyList<AIContent>> Capture(
        [Description("What to capture: exactly one of window, element, display or zoom.")] CaptureRequest request,
        FunctionExecutionContext context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        // A model that takes no images is refused before anything is captured: providers accept the image without an error,
        // and the model then describes a picture it never saw. A model nothing describes is given the benefit of the doubt.
        var model = await context.GetModelAsync(HPD.Agent.Providers.ProviderClientFamily.Chat, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (WithoutImages(model?.Key.ModelName, model?.Capabilities?.InputModalities) is { } blind)
            return await ContentAsync(Plain(blind), static image => new ValueTask<AIContent>(image)).ConfigureAwait(false);
        var settings = _config.For(context);
        if (settings.Effects().Error is { } invalid)
            return await ContentAsync(new CaptureResult { Ok = false, Error = invalid }, static image => new ValueTask<AIContent>(image)).ConfigureAwait(false);
        var (used, error) = await DesktopAsync(context, settings, cancellationToken).ConfigureAwait(false);
        var result = used is not var (connection, helper, observed, _)
            ? new CaptureResult { Ok = false, Error = error }
            : await ComputerCapturer.RunAsync(helper.Accessibility, helper.Capture, observed, request, settings.ObserveTimeout, cancellationToken, connection.Act.LastInput).ConfigureAwait(false);
        // The image is stored (the thread keeps a reference) and given to the provider at each request; only the newest
        // few screenshots are sent (KeepScreenshots, ToolOutputSettings.MaxModelMedia).
        return await ContentAsync(Plain(result), image => context.Outputs.OffloadAsync(image, settings.KeepScreenshots, cancellationToken)).ConfigureAwait(false);

        CaptureResult Plain(CaptureResult r) => r.Error is { } e
            ? r with { Error = AutomaticView.WithoutAbsent(e, context.GetAgentResource<ComputerDesktops>()?.Offered ?? OfferedTools.All) } : r;
    }

    /// <summary>The refusal for a model known not to take images (images_unsupported); null when it does, or when nothing says.</summary>
    internal static CaptureResult? WithoutImages(string? model, IReadOnlyList<string>? inputs) =>
        inputs is null || inputs.Contains("image", StringComparer.OrdinalIgnoreCase)
            ? null
            : CaptureResult.Fail(Vocabulary.RefusalInfo.Token(Vocabulary.RefusalCode.ImagesUnsupported),
                $"The model '{model}' takes {(inputs.Count == 0 ? "no images" : string.Join(", ", inputs) + " only")}: it would not see the screenshot.",
                "Do not capture again. Observe reads the same windows as text: tree, find, read and table.");

    /// <summary>A capture result as the model gets it: the JSON, then the image (through <paramref name="offload"/>) when there is one.</summary>
    internal static async ValueTask<IReadOnlyList<AIContent>> ContentAsync(CaptureResult result, Func<DataContent, ValueTask<AIContent>> offload)
    {
        var json = new TextContent(JsonSerializer.Serialize(result, ComputerToolHarnessJsonContext.Default.CaptureResult));
        if (!result.Ok || result.Capture is not { } c) return [json];
        return [json, await offload(new DataContent(result.Image, c.MediaType) { Name = c.Id }).ConfigureAwait(false)];
    }

    /// <summary>The agent's desktop, what is kept of it for this conversation, or why there is none.</summary>
    private static async Task<((DesktopConnection Connection, RemoteDesktop Helper, ObserveState Observed, IAgentDesktop Desktop)? Used, ComputerError? Error)> DesktopAsync(
        FunctionExecutionContext context, ComputerHarnessConfig settings, CancellationToken ct)
    {
        if (!context.RuntimeCapabilities.TryGet<IAgentEnvironmentAccess>(out var access) || access.Desktop is not { } granted)
            return (null, new ComputerError("no_desktop", "This agent has no desktop.",
                "The host gives the runtime an environment with a desktop (WithEnvironment). This run or the agent's definition may have taken it away (environment.desktop)."));
        IOpenDesktop desktop;
        try { desktop = await granted.OpenAsync(ct).ConfigureAwait(false); }
        catch (AgentEnvironmentException e) { return (null, new ComputerError(e.Code, e.Message)); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (null, new ComputerError("desktop_unavailable", $"Desktop '{granted.Name}' did not start: {e.Message}", "The next call tries again."));
        }
        try
        {
            var connection = await DesktopConnection.OfAsync(desktop, context.Services, ct).ConfigureAwait(false);
            var helper = await connection.HelperAsync(ct).ConfigureAwait(false);
            var conversation = connection.Conversation(new(context.SessionId, context.ThreadId, context.AgentId));
            conversation.Notes = (settings.DesktopAwareness, settings.ToObserveOptions((context.GetAgentResource<ComputerDesktops>()?.Offered ?? OfferedTools.All).Observe));
            if (conversation.Watch is { } watch) await watch.StopAsync().ConfigureAwait(false);
            return ((connection, helper, conversation, granted), null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (null, new ComputerError("helper_unavailable", $"The desktop's helper did not start: {e.Message}",
                "The next call tries again; if it keeps failing, the desktop is not ready."));
        }
    }
}

/// <summary>
/// Registers the JSON contracts of the harness's results when the assembly loads.
/// </summary>
internal static class ComputerHarnessModule
{
#pragma warning disable CA2255 // a library registering its own source-generated JSON contracts on load is the intended use
    [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => HpdAgentJsonUtilities.RegisterTypeInfoResolver(ComputerToolHarnessJsonContext.Default);
}
