using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Tests;

public class WordTests
{
    [Fact]
    public void Native_events_are_told_apart()
    {
        BrowserEvents.Kinds(BrowserProtocol.Cdp, "Page.lifecycleEvent").Should().Equal(BrowserEvent.Readable, BrowserEvent.Loaded);
        BrowserEvents.Sources(BrowserEvent.Loaded, BrowserProtocol.Cdp).Should().Equal(new NativeEvent("Page.lifecycleEvent", false, "name", "load"));
        BrowserEvents.Sources(BrowserEvent.TabCrashed, BrowserProtocol.Bidi).Should().BeEmpty();
        BrowserEvents.Kinds(BrowserProtocol.Bidi, "nothing.known").Should().BeEmpty();
        BrowserEvents.Access(BrowserEvent.Request).Should().Be(AccessClass.Network);
        BrowserEvents.Access(BrowserEvent.DialogOpened).Should().Be(AccessClass.Page);
    }

    [Fact]
    public void Every_wait_has_an_end_and_something_to_wait_for()
    {
        foreach (var w in Enum.GetValues<WaitKind>())
        {
            var rule = BrowserEvents.For(w);
            rule.Timeout.Should().BePositive();
            (rule.Events.Length > 0 || rule.Function is not null).Should().BeTrue($"{w} waits for something");
        }
    }

    [Fact]
    public void Keys_are_those_of_both_protocols()
    {
        BrowserKeys.Named("enter").Should().Be(new NativeKey("Enter", "Enter", 13, '\uE006', "\r"));
        BrowserKeys.Named("f12").Should().Be(new NativeKey("F12", "F12", 123, '\uE03C', null));
        BrowserKeys.Named("nothing").Should().BeNull();
        BrowserKeys.Printing('a').Should().Be((new NativeKey("a", "KeyA", 65, 'a', "a"), false));
        BrowserKeys.Printing('>').Should().Be((new NativeKey(">", "Period", 190, '>', ">"), true));
        BrowserKeys.Printing('é').Should().BeNull();
        Enumerable.Range(33, 94).Should().OnlyContain(c => BrowserKeys.Printing((char)c) != null, "a US keyboard prints all of ASCII");
        ((int)(KeyModifiers.Ctrl | KeyModifiers.Shift)).Should().Be(10);
    }

    [Fact]
    public void Errors_of_the_browser_become_refusals()
    {
        BrowserWords.FromBidiError("no such node").Should().Be(Refusal.StaleElement);
        BrowserWords.FromBidiError("something new").Should().Be(Refusal.BrowserError);
        BrowserWords.FromCdpError(-32601).Should().Be(Refusal.UnknownCommand);
        foreach (var r in Enum.GetValues<Refusal>()) r.Explanation().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Only_the_page_is_allowed_without_a_setting() =>
        Enum.GetValues<AccessClass>().Where(c => c.AllowedByDefault()).Should().Equal(AccessClass.Page, AccessClass.Capture);

    [Fact]
    public void The_page_script_s_tables_are_JSON_with_roles_that_exist()
    {
        var tables = JsonDocument.Parse(PageTables.Json).RootElement;
        var roles = Enum.GetValues<Role>().Select(r => r.Token()).ToHashSet();
        foreach (var row in tables.GetProperty("html").EnumerateArray())
            if (row.GetProperty("role") is { ValueKind: JsonValueKind.String } role) roles.Should().Contain(role.GetString()!);
        tables.GetProperty("states").GetProperty("checked").GetString().Should().Contain("input:checked");
    }
}
