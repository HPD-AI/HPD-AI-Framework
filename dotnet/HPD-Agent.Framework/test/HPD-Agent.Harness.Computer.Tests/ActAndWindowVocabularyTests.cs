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
    internal void The_stop_rule_follows_the_spec(Delivery delivery, ActionEffect effect, ReadbackProof proof, bool stops) =>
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
        NativeSearches.All.Single(s => s.Platform == AccessibilityPlatform.Atspi).Methods.Should().BeEmpty("its search visits every cell of a spreadsheet");
    }

    [Fact]
    public void Show_menu_on_uia_is_an_element_method()
    {
        NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.ShowMenu && r.Platform == AccessibilityPlatform.Uia)
            .Steps.Single(s => s.OnlyRole is null).Mechanism.Should().Be("method");
        NativeReferences.UiaMethods.Should().Contain(["IUIAutomationElement3.ShowContextMenu", "IUIAutomationElement.FindAllBuildCache", "IUIAutomation.GetFocusedElement"]);
    }
}

public class ElementSearchRunnerTests
{
    private static ObservedNode N(string? name, Role role, params State[] states) => new(0, 0, 1, new RoleResolution(role, null, true, false, false),
        new StateResolution(states.ToHashSet(), new HashSet<State>(), new HashSet<State>()), name is null ? Evidence<string>.Unknown() : Evidence<string>.Known(name),
        Evidence<string>.Absent(), Evidence<Rect>.Absent(), new ElementIdentity(new WindowId("w"), name ?? "?", new Dictionary<string, string>()), null, null,
        new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<Property, Evidence<string>>());

    [Fact]
    public void Exact_names_rank_first_and_the_total_counts_every_match()
    {
        var nodes = new[] { N("Save as…", Role.Button), N("Save", Role.Button), N("Saved", Role.Text), N(null, Role.Button) };
        var r = ElementSearchRunner.Select(new WindowId("w"), nodes, new ElementSearch(Roles: new HashSet<Role> { Role.Button }, Name: "save", Limit: 1), true, null, "walk");
        r.Total.Should().Be(2);
        r.Matches.Should().ContainSingle().Which.Name.Value.Should().Be("Save");
        r.Matches[0].Parent.Should().BeNull("a match is not placed in a tree");
    }

    [Fact]
    public void An_element_without_a_name_is_found_by_its_description_after_every_named_one()
    {
        var said = Evidence<string>.Known("Brightness");
        var nodes = new[]
        {
            N("", Role.SpinButton) with { Description = said }, N("Contrast", Role.SpinButton) with { Description = said },
            N(null, Role.SpinButton) with { Description = said }, N("Brightness and more", Role.Text),
        };
        ElementSearchRunner.Select(new WindowId("w"), nodes, new ElementSearch(Name: "brightness"), true, null, "walk")
            .Matches.Select(m => m.Role.Role).Should().Equal(Role.Text, Role.SpinButton);
    }

    [Fact]
    public void Exact_search_and_states_must_all_hold()
    {
        var nodes = new[] { N("Save", Role.Button, State.Disabled), N("save", Role.Button), N("Save all", Role.Button) };
        var r = ElementSearchRunner.Select(new WindowId("w"), nodes, new ElementSearch(Name: "Save", NameExact: true, States: new HashSet<State> { State.Disabled }), false, "max_nodes", "walk");
        r.Matches.Should().ContainSingle().Which.States.Present.Should().Contain(State.Disabled);
        r.Complete.Should().BeFalse();
    }
}
