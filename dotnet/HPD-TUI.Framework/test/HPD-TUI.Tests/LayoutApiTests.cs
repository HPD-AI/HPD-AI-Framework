using HPD.TUI.Components;
using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Layout;
using HPD.TUI.Models;
using HPD.TUI.Rendering;
using HPD.TUI.Transcript;

namespace HPD.TUI.Tests;

// API added for the agent TUI sample app: available-width breakpoints, a fill child for vertical stacks, and
// autocomplete that refreshes in the background.
public sealed class LayoutApiTests
{
    [Fact]
    public void Breakpoint_AvailableWidth_ComparesTheWidthItsParentGives()
    {
        Grid Build() => new Grid()
            .AddColumn(SizePolicy.Fixed(10))
            .AddColumn(SizePolicy.Fill())
            .AddRow(
                new Breakpoint(new Text("narrow"), 20) { Basis = BreakpointWidth.Available },
                new Breakpoint(new Text("wide"), 20) { Basis = BreakpointWidth.Available });

        var rendered = TuiCapture.RenderToString(Build(), 80, 2);

        Assert.DoesNotContain("narrow", rendered, StringComparison.Ordinal);
        Assert.Contains("wide", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Breakpoint_AvailableWidth_HiddenTakesNoRowInVerticalStack()
    {
        var stack = new Stack()
            .Add(new Text("above"))
            .Add(new Breakpoint(new Text("hidden"), 50) { Basis = BreakpointWidth.Available })
            .Add(new Text("below"));

        Assert.Equal(["above", "below"],
            TuiCapture.RenderToLines(stack, 20, 4, trimTrailingBlankLines: true).Select(static l => l.TrimEnd()));
    }

    [Fact]
    public void Stack_FillChild_TranscriptViewTakesTheRemainingRows()
    {
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("a", new TextCell("hello"), Spacing: 0));
        var transcript = new TranscriptView(model, options: new TranscriptViewOptions { Height = 2 });
        var stack = new Stack()
            .Add(new Text("header"))
            .Add(transcript, fill: true)
            .Add(new Text("prompt\nstatus"));

        var lines = TuiCapture.RenderToLines(stack, 20, 10);

        Assert.Equal(7, transcript.Height);
        Assert.Equal("header", lines[0].TrimEnd());
        Assert.Equal("hello", lines[1].TrimEnd());
        Assert.Equal("prompt", lines[8].TrimEnd());
        Assert.Equal("status", lines[9].TrimEnd());
        Assert.Equal(10, stack.Measure(new RenderContext(20, 10, Theme.Default), LayoutConstraints.Loose(20, 10)).Height);
    }

    [Fact]
    public void Stack_FillChild_FollowsResize()
    {
        var transcript = new TranscriptView(new TranscriptModel());
        var stack = new Stack().Add(new Text("top")).Add(transcript, fill: true).Add(new Text("bottom"));

        _ = TuiCapture.RenderToString(stack, 20, 12);
        Assert.Equal(10, transcript.Height);
        _ = TuiCapture.RenderToString(stack, 20, 6);
        Assert.Equal(4, transcript.Height);
    }

    [Fact]
    public void Stack_FillChild_IsValidatedWhenAdded()
    {
        var stack = new Stack().Add(new Text("a"), fill: true);

        Assert.Throws<InvalidOperationException>(() => stack.Add(new Text("b"), fill: true));
        Assert.Throws<InvalidOperationException>(() => new Stack(Orientation.Horizontal).Add(new Text("c"), fill: true));
    }

    [Fact]
    public async Task Autocomplete_WithDispatcher_RefreshesWithoutBlockingAndDropsStaleResults()
    {
        var dispatcher = new QueueDispatcher();
        var provider = new PendingProvider();
        var autocomplete = new AutocompleteController { Dispatcher = dispatcher }.Register(provider);
        var prompt = new PromptModel();
        var changes = 0;
        prompt.Changed += _ => changes++;

        prompt.SetText("/a");
        prompt.Cursor = 2;
        Assert.False(autocomplete.Refresh(prompt));
        Assert.True(autocomplete.IsRefreshing);
        var stale = provider.Pending!;

        prompt.SetText("/ab");
        prompt.Cursor = 3;
        Assert.False(autocomplete.Refresh(prompt));
        var current = provider.Pending!;
        Assert.True(stale.CancellationToken.IsCancellationRequested);

        current.Source.SetResult("/abc");
        stale.Source.SetResult("/stale");
        await dispatcher.WaitForWorkAsync();
        var before = changes;
        dispatcher.RunAll();

        Assert.False(autocomplete.IsRefreshing);
        Assert.Equal(1, autocomplete.SuggestionCount);
        Assert.Equal("/abc", autocomplete.GetSuggestion(0).Title);
        Assert.True(changes > before);
    }

    private sealed record PendingRequest(TaskCompletionSource<string> Source, CancellationToken CancellationToken);

    private sealed class PendingProvider : IAutocompleteProvider
    {
        public PendingRequest? Pending { get; private set; }

        public async ValueTask GetSuggestionsAsync(AutocompleteRequest request, IAutocompleteSuggestionSink suggestions,
            CancellationToken cancellationToken = default)
        {
            var pending = new PendingRequest(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously),
                cancellationToken);
            Pending = pending;
            var title = await pending.Source.Task.ConfigureAwait(false);
            suggestions.Add(new AutocompleteSuggestion(title, title));
        }
    }

    private sealed class QueueDispatcher : ITuiDispatcher
    {
        private readonly Queue<Action> _queue = new();
        private readonly SemaphoreSlim _posted = new(0);

        public bool CheckAccess() => true;

        public void Post(Action callback)
        {
            lock (_queue) _queue.Enqueue(callback);
            _posted.Release();
        }

        public ValueTask InvokeAsync(Action callback, CancellationToken cancellationToken = default)
        {
            Post(callback);
            return ValueTask.CompletedTask;
        }

        public ValueTask InvokeAsync(Func<ValueTask> callback, CancellationToken cancellationToken = default)
        {
            Post(() => callback());
            return ValueTask.CompletedTask;
        }

        public Task WaitForWorkAsync() => _posted.WaitAsync(TimeSpan.FromSeconds(5));

        public void RunAll()
        {
            while (true)
            {
                Action? action;
                lock (_queue)
                    if (!_queue.TryDequeue(out action)) return;
                action();
            }
        }
    }
}
