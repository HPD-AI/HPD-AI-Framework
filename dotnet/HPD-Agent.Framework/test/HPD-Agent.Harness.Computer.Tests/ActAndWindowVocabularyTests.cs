using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

public class ActAndWindowVocabularyTests
{
    [Theory]
    [InlineData(Delivery.DeliveredVerified, ActionEffect.Confirmed, ReadbackProof.StateFlips, false)]
    [InlineData(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, ReadbackProof.None, false)]
    [InlineData(Delivery.DeliveryUncertain, ActionEffect.Unverifiable, ReadbackProof.None, true)]
    [InlineData(Delivery.DeliveredUnverified, ActionEffect.Partial, ReadbackProof.None, true)]
    [InlineData(Delivery.NotDelivered, ActionEffect.Refused, ReadbackProof.None, true)]
    [InlineData(Delivery.DeliveredVerified, ActionEffect.SuspectedNoop, ReadbackProof.StateFlips, true)]
    [InlineData(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, ReadbackProof.None, false)]
    [InlineData(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, ReadbackProof.ScrollPositionChanges, false)]
    public void The_stop_rule_follows_the_spec(Delivery delivery, ActionEffect effect, ReadbackProof proof, bool stops) =>
        ActRules.Stops(delivery, effect, proof).Should().Be(stops);

    [Fact]
    public void Refusals_that_end_a_batch_stop_it_and_others_do_not()
    {
        ActRules.Stops(RefusalCode.WaitTimeout).Should().BeTrue();
        ActRules.Stops(RefusalCode.StaleElement).Should().BeTrue();
        ActRules.Stops(RefusalCode.BlockedCombo).Should().BeFalse();
        ActRules.ReplayAfterEviction.Should().Be(RefusalCode.ReplayUnknown);
    }

    [Fact]
    public void Only_nothing_delivered_is_safe_to_retry()
    {
        foreach (var d in Enum.GetValues<Delivery>())
            ResultInfo.Retry(d).Should().Be(d == Delivery.NotDelivered ? RetrySafety.Safe : RetrySafety.Unsafe);
        ResultInfo.Token(Delivery.DeliveryUncertain).Should().Be("delivery_uncertain");
    }

    [Fact]
    public void Window_refusals_and_effects_join_the_shared_enums()
    {
        RefusalInfo.Token(RefusalCode.ForegroundDenied).Should().Be("foreground_denied");
        RefusalInfo.Token(RefusalCode.ClipboardBusy).Should().Be("clipboard_busy");
        WindowCatalog.Effects(WindowSubject.ClipboardReadText).Should().Be(Effect.ClipboardRead);
        WindowCatalog.Effects(WindowSubject.Activate).Should().Be(Effect.FocusSteal);
        Enum.GetValues<Effect>().Where(e => e != Effect.None).Select(e => (int)e).Should().OnlyContain(v => (v & (v - 1)) == 0);
    }

    [Fact]
    public void Every_window_subject_has_a_route_on_every_window_system()
    {
        foreach (var subject in Enum.GetValues<WindowSubject>())
            foreach (var system in Enum.GetValues<WindowSystem>())
                WindowCatalog.Ladder(subject, system).Should().NotBeEmpty($"{subject} on {system}");
        WindowCatalog.Ladder(WindowSubject.MoveResize, WindowSystem.LinuxWayland).Should().OnlyContain(r => r.Unsupported == UnsupportedCause.Os);
        WindowCatalog.Proof(WindowSubject.Close).Should().Be(WindowProof.WindowGone);
    }

    [Fact]
    public void Menus_and_search_cover_each_accessibility_platform()
    {
        NativeMenus.Bars.Select(b => b.Platform).Should().BeEquivalentTo(Enum.GetValues<AccessibilityPlatform>());
        NativeMenus.Steps.Single(s => s.Platform == AccessibilityPlatform.Atspi).Close.Should().BeNull();
        NativeMenus.Steps.Single(s => s.Platform == AccessibilityPlatform.Uia).Leaf!.Target.Should().Be("Invoke");
        NativeSearches.All.Single(s => s.Platform == AccessibilityPlatform.Ax).Methods.Should().BeEmpty();
        NativeSearches.All.Single(s => s.Platform == AccessibilityPlatform.Atspi).GateInterface.Should().Be("Collection");
    }

    [Fact]
    public void Show_menu_on_uia_is_an_element_method()
    {
        NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.ShowMenu && r.Platform == AccessibilityPlatform.Uia)
            .Steps.Single().Mechanism.Should().Be("method");
        NativeReferences.UiaMethods.Should().Contain(["IUIAutomationElement3.ShowContextMenu", "IUIAutomationElement.FindAllBuildCache", "IUIAutomation.GetFocusedElement"]);
    }
}
