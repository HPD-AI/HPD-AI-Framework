using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Models;

namespace HPD.TUI.Views;

public sealed class CommandPaletteView : Component, IFocusable
{
    private readonly CommandRouter _router;
    private readonly ListCollectionSource<CommandDescriptor> _items = new();
    private readonly SelectionModel<CommandDescriptor> _selection;
    private readonly SelectionController<CommandDescriptor> _controller;
    private readonly SelectionView<CommandDescriptor> _view;

    public CommandPaletteView(CommandModel model, CommandRouter router)
    {
        ArgumentNullException.ThrowIfNull(model);
        Model = model;
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _selection = new SelectionModel<CommandDescriptor>(_items) { EmptyText = "No commands" };
        _controller = new SelectionController<CommandDescriptor>(_selection);
        _controller.Submitted = item => _router.TryExecute(item.Value.SlashName.AsSpan());
        _view = new SelectionView<CommandDescriptor>(_selection, _controller);
        Refresh(model);
        ObserveModel(_selection);
    }

    public CommandModel Model { get; }

    public CommandRouter Router => _router;

    public bool IsFocused
    {
        get => _view.IsFocused;
        set => _view.IsFocused = value;
    }

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints) => _view.Measure(in context, constraints);

    public override void Render(in RenderContext context, ref DisplayListBuilder output) => output.Render(_view, in context, output.MaxWidth);

    public override bool HandleInput(in TuiInputEvent key) => _view.HandleInput(in key);

    public static CommandPaletteView Create(IEnumerable<CommandDescriptor> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);

        var model = new CommandModel();
        foreach (var command in commands)
        {
            model.Register(command);
        }

        return new CommandPaletteView(model, new CommandRouter(model));
    }

    /// <inheritdoc />
    protected override void OnAttached()
    {
        Model.Changed += OnCommandsChanged;
        if (_refreshed < Model.Commands.Count) OnCommandsChanged(ModelChange.Layout);
    }

    /// <inheritdoc />
    protected override void OnDetached() => Model.Changed -= OnCommandsChanged;

    // Commands are only registered, never removed, so a change in count means new ones; the list is rebuilt so
    // they take their place by Order.
    private void OnCommandsChanged(ModelChange change)
    {
        if (_refreshed == Model.Commands.Count) return;
        Refresh(Model);
        InvalidateLayout();
    }

    private int _refreshed;

    private void Refresh(CommandModel model)
    {
        _items.Clear();
        foreach (var command in model.OrderedCommands)
        {
            if (command.Hidden)
            {
                continue;
            }

            _items.Add(new CollectionItem<CommandDescriptor>(
                command.SlashName,
                command,
                "/" + command.SlashName,
                command.Description,
                command.Category));
        }

        _refreshed = model.Commands.Count;
        _selection.NotifyChanged();
    }
}
