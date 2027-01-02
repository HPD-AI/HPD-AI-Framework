using System.Text.Json;
using HPD.Agent.Secrets;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>A password goes into its field on its site, and is told to nobody.</summary>
[Collection(nameof(Alone))]
public sealed class SecretsTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("shop.example", "https://shop.example/login?x=1", true)]
    [InlineData("shop.example", "https://SHOP.example/", true)]
    [InlineData("shop.example", "http://shop.example/", false)]
    [InlineData("shop.example", "https://shop.example:8443/", false)]
    [InlineData("shop.example", "https://shop.example.evil.example/", false)]
    [InlineData("shop.example", "https://evilshop.example/", false)]
    [InlineData("shop.example", "https://login.shop.example/", false)]
    [InlineData("shop.example", "https://shop.example@evil.example/", false)]
    [InlineData("shop.example", "about:srcdoc", false)]
    [InlineData("shop.example", "data:text/html,https://shop.example", false)]
    [InlineData("*.shop.example", "https://login.shop.example/", true)]
    [InlineData("*.shop.example", "https://shop.example/", false)]
    [InlineData("*.shop.example", "https://evilshop.example/", false)]
    [InlineData("http://localhost:5000", "http://localhost:5000/a", true)]
    [InlineData("http://localhost:5000", "http://localhost:5001/a", false)]
    [InlineData("http://localhost:5000", "https://localhost:5000/a", false)]
    public void It_fits_on_its_sites_alone(string site, string address, bool fits) => new BrowserSecret("shop", "k", [site]).FitsAt(address).Should().Be(fits);

    [Theory]
    [InlineData("*")]
    [InlineData("*.example")]
    [InlineData("shop.example/login")]
    [InlineData("ftp://shop.example")]
    [InlineData("a*.shop.example")]
    [InlineData("")]
    public void What_is_no_site_is_said(string site)
    {
        new BrowserSecret("shop", "k", [site]).Wrong().Should().NotBeNull();
        new BrowserHarnessConfig { Secrets = [new("shop", "k", [site])] }.Opened().Error!.Code.Should().Be("invalid_settings");
    }

    /// <summary>The examples of RFC 6238.</summary>
    [Theory]
    [InlineData("SHA1", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", 59, "94287082")]
    [InlineData("SHA1", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", 1111111109, "07081804")]
    [InlineData("SHA1", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", 20000000000, "65353130")]
    [InlineData("SHA256", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZA", 59, "46119246")]
    [InlineData("SHA512", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNA", 59, "90693936")]
    public void A_code_is_the_one_of_the_app(string hash, string key, long at, string code) => new OneTimeCode($"otpauth://totp/Shop:ada?secret={key}&algorithm={hash}&digits=8&issuer=Shop").At(DateTimeOffset.FromUnixTimeSeconds(at)).Should().Be(code);

    [Fact]
    public void The_letters_alone_are_a_key_too() => new OneTimeCode("gezd gnbv gy3t qojq gezd gnbv gy3t qojq").At(DateTimeOffset.FromUnixTimeSeconds(59)).Should().Be("287082");

    [Theory]
    [InlineData("not a key!")]
    [InlineData("")]
    [InlineData("otpauth://hotp/x?secret=GEZDGNBV")]
    public void What_is_no_key_is_said(string key) => FluentActions.Invoking(() => new OneTimeCode(key)).Should().Throw<FormatException>();

    [Fact]
    public void It_is_taken_out_in_all_its_forms()
    {
        var blanks = new Blanks();
        blanks.Add("shop", "pa ss&\"w0rd<é");
        foreach (var text in new[] { "pa ss&\"w0rd<é", "PA SS&\"W0RD<É", "x=pa%20ss%26%22w0rd%3C%C3%A9&", "x=pa+ss%26%22w0rd%3C%C3%A9", "%70a%20ss%26%22%770rd%3c%c3%a9", "pa  ss&\"w0rd<é", "pa&#x20;ss&#38;&#034;w0rd&#x3c;é", "pa ss&\\\"w0rd\\x3cé", "<b>pa ss&amp;&quot;w0rd&lt;&#233;</b>", "pa ss\\u0026\\u0022w0rd\\u003C\\u00E9", "pa ss&'w0rd<é",
            Convert.ToBase64String("pa ss&\"w0rd<é"u8), Convert.ToHexString("pa ss&\"w0rd<é"u8).ToLowerInvariant(), "It is pa ss&\"w…" })
            blanks.Of(text).Should().Contain("(secret shop)").And.NotContainAny("w0rd", "W0RD", "ss&", "cGEg");
        blanks.Of("nothing of it").Should().Be("nothing of it");
        var pin = new Blanks();
        pin.Add("pin", "1234");
        pin.Of("Pin 1234, price 12345, 01234").Should().Be("Pin (secret pin), price 12345, 01234");
        var code = new Blanks();
        code.Add("code", "123456");
        code.Of(new BrowserLookResult { Ok = true, Got = JsonDocument.Parse("""{"a":[123456,"is 123456"],"123456":1,"b":12}""").RootElement }, BrowserJson.Default.BrowserLookResult).Got!.Value.GetRawText().Should().NotContain("123456").And.Contain("\"b\":12");
    }

    private sealed class Known(params (string Key, string Value)[] all) : ISecretResolver
    {
        public ValueTask<ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ResolvedSecret?>(all.FirstOrDefault(a => a.Key == key) is { Value: { } value } ? new() { Value = value, Source = "test" } : null);
    }

    private const string Password = "correct horse 42!";

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task It_goes_where_it_belongs(string name)
    {
        var arrived = new System.Collections.Concurrent.ConcurrentQueue<string>();
        const string Form = "<title>Shop</title><form method=post action=/in><label>User <input name=user></label><label>Password <input name=password type=password></label><label>Code <input name=code></label><button>Sign in</button></form>"
            + "<button onclick=\"document.querySelector('[type=password]').type='text'\">Show</button><div id=echo></div><script>document.querySelector('[name=password]').addEventListener('input',e=>{echo.textContent='You typed '+e.target.value})</script>";
        await using var site = new TestSite(asked =>
        {
            if (asked.Method == "POST") arrived.Enqueue($"{asked.At.Host} {asked.Body}");
            return asked.At.Host == "evil.example" ? ("", Form.Replace("Shop", "Shop (really)")) : asked.At.AbsolutePath switch
            {
                "/framed" => ("", "<title>Framed</title><iframe title=Login src=http://evil.example/></iframe>"),
                "/in" => ("", $"<title>In</title><p>Welcome, {System.Net.WebUtility.HtmlEncode(asked.Body)}"),
                _ => ("", Form),
            };
        });
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Only("shop.example", "evil.example"));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        List<BrowserSending> asked = [];
        var options = new ActOptions
        {
            Secrets = new([new("shop", "shop:Password", ["http://shop.example"]), new("code", "shop:Totp", ["http://shop.example"], Code: true), new("lost", "shop:Nothing", ["http://shop.example"])],
                new Known(("shop:Password", Password), ("shop:Totp", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"))),
            Ask = (sending, _) => { asked.Add(sending); return Task.FromResult(new SendingAnswer(true)); },
        };
        async Task<(BrowserActResult Result, string Said)> ActAsync(string steps)
        {
            var result = await new BrowserActor(conversation, options).RunAsync(ContractTests.Steps(steps), default);
            var said = JsonSerializer.Serialize(result, new JsonSerializerOptions(BrowserJson.Default.Options) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            output.WriteLine($"{steps}\n  {said}");
            said.Should().NotContain("horse").And.NotContain("correct ");
            return (result, said);
        }
        static string Fill(string secret, string field) => $$"""{"step":"fill","fields":[{"on":{"name":"{{field}}"},"secret":"{{secret}}"}]}""";

        // A false page is refused, and so is one in a frame of the right site. Nothing is typed there.
        (await ActAsync("""{"step":"navigate","to":"http://evil.example/"},""" + Fill("shop", "Password"))).Result.Steps[1].Error!.Code.Should().Be("secret_not_found");
        (await ActTests.ValueAsync(hub, conversation, conversation.Current!, "document.querySelector('[type=password]').value + echo.textContent")).Should().Be("");
        (await ActAsync("""{"step":"navigate","to":"http://shop.example/framed"},""" + Fill("shop", "Password"))).Result.Steps[1].Error!.Code.Should().Be("secret_not_found");

        // The right one says that there is a secret for it.
        var (opened, _) = await ActAsync("""{"step":"navigate","to":"http://shop.example/"}""");
        opened.Notes!.Should().Contain(static n => n.Kind == "secret" && n.Text.Contains("\"shop\""));
        (await ActAsync(Fill("none", "Password"))).Result.Steps[0].Error!.Hint.Should().Contain("\"shop\"");
        (await ActAsync(Fill("lost", "Password"))).Result.Steps[0].Error!.Message.Should().Contain("no value");

        var (filled, said) = await ActAsync("""{"step":"fill","fields":[{"on":{"name":"User"},"value":"ada"},{"on":{"name":"Password"},"secret":"shop"},{"on":{"name":"Code"},"secret":"code"}]}""");
        filled.Steps[0].Effect.Should().Be("confirmed");
        said.Should().Contain("You typed (secret shop)", "the page shows it, and we do not");
        // Shown by the page, looked for, and sent.
        await ActAsync("""{"step":"click","on":{"name":"Show"}}""");
        foreach (var look in new BrowserLook[] { new TreeLook(), new TextLook(), new FindLook { Pattern = "typed" } })
            JsonSerializer.Serialize(await BrowserObserver.RunAsync(conversation, look, default), BrowserJson.Default.BrowserLookResult).Should().NotContain("horse");
        var (sent, view) = await ActAsync("""{"step":"click","on":{"name":"Sign in"}}""");
        sent.Steps[0].Effect.Should().Be("confirmed");
        view.Should().Contain("Welcome, user=ada&password=(secret shop)&code=(secret code)");
        arrived.Should().ContainSingle().Which.Should().StartWith("shop.example user=ada&password=correct+horse+42%21&code=").And.MatchRegex("code=[0-9]{6}$");
        // What a person is asked, and what is kept of it.
        JsonSerializer.Serialize(asked.Should().ContainSingle().Which, BrowserJson.Default.BrowserSending).Should().NotContain("horse").And.NotContain(arrived.Single()[^6..]);
    }
}
