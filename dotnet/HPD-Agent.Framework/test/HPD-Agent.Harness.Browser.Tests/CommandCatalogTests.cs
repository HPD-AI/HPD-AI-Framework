using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Tests;

public class CommandCatalogTests
{
    private static IReadOnlyList<CommandProblem> Check(CommandCatalog catalog, string method, string parameters, params AccessClass[] also) =>
        catalog.Check(method, JsonDocument.Parse(parameters).RootElement, c => c.AllowedByDefault() || also.Contains(c));

    [Fact]
    public void Every_command_of_both_protocols_is_there()
    {
        CommandCatalog.Cdp.Domains.SelectMany(CommandCatalog.Cdp.In).Should().HaveCount(685);
        CommandCatalog.Bidi.Domains.SelectMany(CommandCatalog.Bidi.In).Should().HaveCount(94);
    }

    [Theory]
    [InlineData("Page.navigate", """{"url":"https://example.com/"}""")]
    [InlineData("Emulation.setGeolocationOverride", """{"latitude":1.5,"longitude":2,"accuracy":1}""")]
    [InlineData("CSS.enable", "{}")]
    public void A_right_CDP_command_passes(string method, string parameters) => Check(CommandCatalog.Cdp, method, parameters).Should().BeEmpty();

    [Theory]
    [InlineData("browsingContext.navigate", """{"context":"a","url":"https://example.com/","wait":"complete"}""")]
    [InlineData("emulation.setGeolocationOverride", """{"coordinates":{"latitude":1.5,"longitude":2},"contexts":["a"]}""")]
    [InlineData("script.evaluate", """{"expression":"1","target":{"context":"a"},"awaitPromise":true}""")]
    public void A_right_BiDi_command_passes(string method, string parameters) => Check(CommandCatalog.Bidi, method, parameters).Should().BeEmpty();

    [Theory]
    [InlineData("Page.navigate", """{"ulr":"x","url":"y"}""", "ulr", "url")]
    [InlineData("Page.captureScreenshot", """{"format":"gif"}""", "jpeg, png, webp", null)]
    [InlineData("Page.captureScreenshot", """{"clip":{"x":1,"y":1,"width":1,"height":1}}""", "scale", null)]
    [InlineData("Page.navigate", "{}", "needs url", null)]
    [InlineData("Emulation.setDeviceMetricsOverride", """{"width":1.5,"height":1,"deviceScaleFactor":1,"mobile":false}""", "whole number", null)]
    [InlineData("CSS.enable", """{"a":1}""", "takes nothing", null)]
    public void A_wrong_CDP_parameter_is_told_with_the_right_one(string method, string parameters, string told, string? nearest)
    {
        var problem = Check(CommandCatalog.Cdp, method, parameters).Should().ContainSingle().Subject;
        problem.Refusal.Should().Be(Refusal.UnknownParameter);
        problem.Message.Should().Contain(told);
        if (nearest is not null) problem.Nearest.Should().Contain(nearest);
    }

    [Theory]
    [InlineData("browsingContext.reload", """{"context":"a","wait":"load"}""", "interactive")]
    [InlineData("browsingContext.reload", """{"context":"a","waits":"none"}""", "waits")]
    [InlineData("browsingContext.setViewport", """{"context":"a","viewport":{"width":-1,"height":5}}""", "0")]
    [InlineData("input.performActions", """{"context":"a","actions":[{"type":"pointer","id":"m","actions":[{"type":"pointerMoved","x":1,"y":1}]}]}""", "actions[0].actions[0].type")]
    public void A_wrong_BiDi_parameter_is_told(string method, string parameters, string told) =>
        Check(CommandCatalog.Bidi, method, parameters).Should().Contain(p => p.Refusal == Refusal.UnknownParameter && p.Message.Contains(told));

    [Fact]
    public void An_unknown_command_is_told_with_the_nearest()
    {
        var problem = Check(CommandCatalog.Cdp, "Page.navigat", "{}").Should().ContainSingle().Subject;
        problem.Refusal.Should().Be(Refusal.UnknownCommand);
        problem.Nearest[0].Should().Be("Page.navigate");
        Check(CommandCatalog.Cdp, "Pagee.navigate", "{}")[0].Nearest.Should().Contain("Page");
        foreach (var odd in new[] { "", ".", "a", "a.", ".b", new string('x', 5000) + ".y" }) Check(CommandCatalog.Cdp, odd, "{}")[0].Refusal.Should().Be(Refusal.UnknownCommand);
    }

    [Fact]
    public void A_command_of_the_other_protocol_says_which_the_browser_speaks()
    {
        Check(CommandCatalog.Bidi, "Page.navigate", "{}")[0].Should().Match<CommandProblem>(p => p.Refusal == Refusal.WrongProtocol && p.Message.Contains("WebDriver BiDi"));
        Check(CommandCatalog.Cdp, "browsingContext.navigate", "{}")[0].Refusal.Should().Be(Refusal.WrongProtocol);
    }

    [Theory]
    [InlineData("Network.getCookies")]                 // cookies
    [InlineData("Storage.getCookies")]
    [InlineData("DOM.setFileInputFiles")]              // gives a page a file
    [InlineData("Input.dispatchDragEvent")]            // its data can name files
    [InlineData("Target.createTarget")]                // beyond the conversation's tabs
    [InlineData("Browser.close")]
    [InlineData("Page.setBypassCSP")]
    [InlineData("Page.disable")]                       // the harness would go deaf
    [InlineData("Network.setExtraHTTPHeaders")]        // ask, and nothing can ask yet
    public void A_CDP_command_beyond_the_page_is_refused_by_default(string method) => Check(CommandCatalog.Cdp, method, "{}")[0].Refusal.Should().Be(Refusal.PolicyDenied);

    [Theory]
    [InlineData("storage.getCookies")]
    [InlineData("browsingContext.startScreencast")]    // writes a file to any folder
    [InlineData("goog:cdp.sendCommand")]               // would carry any CDP command
    [InlineData("session.end")]
    [InlineData("network.addIntercept")]
    public void A_BiDi_command_beyond_the_page_is_refused_by_default(string method) => Check(CommandCatalog.Bidi, method, "{}")[0].Refusal.Should().Be(Refusal.PolicyDenied);

    [Fact]
    public void A_class_that_is_allowed_opens_its_commands_and_never_the_harness_s_own()
    {
        Check(CommandCatalog.Cdp, "Network.getCookies", "{}", AccessClass.Credentials).Should().BeEmpty();
        Check(CommandCatalog.Cdp, "Page.disable", "{}", Enum.GetValues<AccessClass>())[0].Refusal.Should().Be(Refusal.PolicyDenied);
    }

    [Fact]
    public void A_parameter_can_need_more_than_its_command()
    {
        Check(CommandCatalog.Cdp, "Page.createIsolatedWorld", """{"frameId":"F"}""").Should().BeEmpty();
        Check(CommandCatalog.Cdp, "Page.createIsolatedWorld", """{"frameId":"F","grantUniveralAccess":false}""").Should().BeEmpty();
        Check(CommandCatalog.Cdp, "Page.createIsolatedWorld", """{"frameId":"F","grantUniveralAccess":true}""")[0].Refusal.Should().Be(Refusal.PolicyDenied);
    }

    [Fact]
    public void A_BiDi_command_that_can_leave_out_the_tab_says_what_scope_it_needs()
    {
        CommandCatalog.Bidi.Find("script.addPreloadScript")!.Scope.Should().Be("contexts");
        CommandCatalog.Bidi.Find("browsingContext.create")!.Scope.Should().Be("user_context");
        foreach (var c in CommandCatalog.Bidi.Domains.SelectMany(CommandCatalog.Bidi.In).Where(c => !c.Owned && c.Access.AllowedByDefault() && c.Scope is null))
            c.Params.GetProperty("fields").TryGetProperty("context", out _).Should().BeTrue($"{c.Method} has no scope, so it must name its tab");
    }

    [Fact]
    public void Every_type_that_is_named_is_there()
    {
        // A refused value walks its whole type; an unknown name or kind of type would throw.
        foreach (var catalog in new[] { CommandCatalog.Cdp, CommandCatalog.Bidi })
            foreach (var c in catalog.Domains.SelectMany(catalog.In))
                foreach (var fields in c.Params.TryGetProperty("any", out var any) ? any.EnumerateArray().Select(a => a.GetProperty("fields")) : [c.Params.GetProperty("fields")])
                    foreach (var f in fields.EnumerateObject())
                        foreach (var value in new[] { "{}", "[]", "[{}]", "1", "\"\"" })
                            catalog.Check(c.Method, JsonDocument.Parse($$"""{"{{f.Name.TrimEnd('?')}}":{{value}}}""").RootElement, _ => true);
    }
}
