using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The host's interaction policy and extra effects, and Observe clipboard under them.</summary>
public sealed class ClipboardAccessTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    [Fact]
    public void The_default_policy_is_headed_and_clipboard_read_is_added_only_by_name()
    {
        var (allowed, error) = new ComputerHarnessConfig().Effects();
        error.Should().BeNull();
        allowed.Should().Be(Effect.FocusSteal | Effect.CursorMove | Effect.ClipboardWrite);

        new ComputerHarnessConfig { AllowEffects = ["clipboard_read"] }.Effects().Allowed.Should().HaveFlag(Effect.ClipboardRead);
        new ComputerHarnessConfig { KeepScreenshots = 0 }.Effects().Error!.Code.Should().Be("invalid_settings");
        new ComputerHarnessConfig { MaxStepsPerAct = 0 }.Effects().Error!.Code.Should().Be("invalid_settings");
        new ComputerHarnessConfig().MaxStepsPerAct.Should().Be(64);
        new ComputerHarnessConfig { Interaction = "headless" }.Effects().Allowed.Should().Be(Effect.None);
        new ComputerHarnessConfig { Interaction = "loud" }.Effects().Error!.Code.Should().Be("invalid_settings");
        new ComputerHarnessConfig { AllowEffects = ["clipboard_eat"] }.Effects().Error!.Message.Should().Contain("clipboard_eat");
    }

    [Fact]
    public async Task Observe_clipboard_is_refused_unless_the_host_allows_it_and_then_pages_the_text()
    {
        var a11y = new RemoteTests.FakeA11y();
        var windows = new WindowOperationsTests.FakeWindows(WindowSystem.LinuxX11, "own_window") { Clipboard = new string('x', TextOperations.PageSize + 5) };
        var request = new ObserveClipboard();

        var denied = await ComputerObserver.RunAsync(a11y, new ObserveState(), request, Options, default, null, new ObserveDesk(windows, ActSettings.DefaultAllowed));
        denied.Ok.Should().BeFalse();
        denied.Error!.Code.Should().Be("policy_denied");
        denied.Error.Hint.Should().Contain("clipboard_read");
        windows.Ran.Should().BeEmpty("nothing is read when the effect is not allowed");

        var allowed = ActSettings.DefaultAllowed | Effect.ClipboardRead;
        var page = await ComputerObserver.RunAsync(a11y, new ObserveState(), request, Options, default, null, new ObserveDesk(windows, allowed));
        page.Ok.Should().BeTrue();
        page.Text!.Total.Should().Be(TextOperations.PageSize + 5);
        page.Text.Next.Should().Be(TextOperations.PageSize);
        var rest = await ComputerObserver.RunAsync(a11y, new ObserveState(), new ObserveClipboard(TextOperations.PageSize), Options, default, null, new ObserveDesk(windows, allowed));
        rest.Text!.Text.Should().HaveLength(5);
        rest.Text.Next.Should().BeNull();

        var shared = new WindowOperationsTests.FakeWindows(WindowSystem.Windows, "own_window");
        (await ComputerObserver.RunAsync(a11y, new ObserveState(), request, Options, default, null, new ObserveDesk(shared, allowed)))
            .Error!.Code.Should().Be("clipboard_shared", "a Windows desktop unit shares the user's clipboard");
    }
}
