using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The harness's Observe and Act over a desktop's backends, without an agent: what the tools run, for plans, hosts and
/// tests that hold the backends themselves. One instance keeps one set of refs, one picture of the desktop, the input lock and the
/// replay store, as one sandbox session does.
/// </summary>
internal sealed class ComputerDesk
{
    private readonly IAccessibilityBackend _a11y;
    private readonly IInputBackend? _input;
    private readonly IWindowSystem? _windows;
    private readonly ObserveOptions _options;
    private readonly ObserveState _observed = new();
    private readonly ActState _act = new();
    private readonly IReadOnlyList<DesktopApp> _apps;
    private readonly Effect _allowed;
    private readonly ICaptureBackend? _capture;
    private readonly IDocumentFiles? _documents;
    private readonly ViewSettings? _view;

    /// <param name="observeTimeout">The budget of one Observe read (default 10 s).</param>
    /// <param name="apps">The apps Act's open may start; none here, since no sandbox starts them.</param>
    /// <param name="allowed">The effects input may have: default the spec's default policy (headed).</param>
    /// <param name="capture">The desktop's capture backend, for Capture and Act's pointer steps (share its ledger with <paramref name="input"/>).</param>
    /// <param name="documents">The files the desktop's apps save, so Act can say that a save wrote one.</param>
    /// <param name="automaticView">Act's answers show the desktop by themselves (<see cref="ActResult.View"/>), as <see cref="ComputerHarnessConfig.AutomaticView"/> does.</param>
    public ComputerDesk(IAccessibilityBackend accessibility, IInputBackend? input = null, IWindowSystem? windows = null, TimeSpan? observeTimeout = null, Effect? allowed = null,
        ICaptureBackend? capture = null, IDocumentFiles? documents = null, bool automaticView = false)
    {
        _view = automaticView ? new ViewSettings(Pictures: capture is not null, new OfferedTools(true, false, false)) : null;
        _documents = documents;
        _capture = capture;
        _allowed = allowed ?? InputRouteCatalog.Allowed(InputRouteCatalog.DefaultPolicy);
        _a11y = accessibility ?? throw new ArgumentNullException(nameof(accessibility));
        _input = input;
        _windows = windows;
        _options = new ObserveOptions(observeTimeout ?? TimeSpan.FromSeconds(10)) { Automatic = automaticView };
        _apps = [];
        _observed.Picture.ListenTo(accessibility);
    }

    /// <summary>Runs one Observe action, as the tool does.</summary>
    public Task<ObserveResult> ObserveAsync(ObserveRequest request, CancellationToken cancellationToken = default) =>
        ComputerObserver.RunAsync(_a11y, _observed, request, _options, cancellationToken, _act, new ObserveDesk(_windows, _allowed));

    /// <summary>The first look at the desktop that automatic views begin with: its text, and a picture where one was asked for and taken.</summary>
    public Task<(string Text, CaptureResult? Picture)> OpenAsync(OpeningView opening = OpeningView.Both, CancellationToken cancellationToken = default) =>
        AutomaticView.OpenAsync(_a11y, _capture, _observed, opening, _options, cancellationToken);

    /// <summary>Runs one Act batch, as the tool does. A <paramref name="callId"/> seen before returns its stored result.</summary>
    public Task<ActResult> ActAsync(ActRequest request, string? callId = null, CancellationToken cancellationToken = default) =>
        ActRunner.RunAsync(new ActHost(_a11y, _input, _windows, _observed, _act, new ActSettings(_allowed, _apps, null, _options) { View = _view }, _capture, _documents),
            request, callId, cancellationToken);

    /// <summary>Takes one capture, as the tool does; the image is in <see cref="CaptureResult.Image"/>.</summary>
    public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken = default) =>
        ComputerCapturer.RunAsync(_a11y, _capture, _observed, request, _options.Timeout, cancellationToken, _act.LastInput);

    /// <summary>
    /// What changed on the desktop since this desk last showed it, as an agent is told unasked; null when nothing did, and the
    /// first time, which is what later ones compare with.
    /// </summary>
    public Task<string?> NoteAsync(DesktopAwareness awareness, CancellationToken cancellationToken = default) =>
        DesktopNotes.ComposeAsync(_a11y, _observed, awareness, _options, null, cancellationToken);

    /// <summary>The ref a window has in this desk's results (issued if new).</summary>
    public string WindowRef(WindowId window) => _observed.Refs.Window(window);
}
