using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Steps on pages that are easily done wrong: what comes of them, and what they say came of them, which has to be the same in every browser.</summary>
public sealed class ActTests(ITestOutputHelper output)
{
    /// <param name="Steps">As a model writes them.</param>
    /// <param name="Effects">What each says, with the code of its error.</param>
    /// <param name="Log">What the page has seen, in <c>log</c>.</param>
    /// <param name="Says">Words that are in the answer.</param>
    private sealed record Case(string Name, string Html, string Steps, string Effects, string? Log = null, string? Says = null);

    private const string Log = "<script>var log=[];const L=x=>log.push(x)</script>";
    private static string Click(string on) => $$"""{"step":"click","on":{{on}}}""";
    private static string Fill(string fields) => $$"""{"step":"fill","fields":[{{fields}}]}""";

    private static readonly Case[] Cases =
    [
        // ------------------------------------------------ pressing
        new("a button", "<button onclick=\"L('go');this.after('Done')\">Go</button>", Click("""{"name":"Go"}"""), "confirmed", "go"),
        new("a dead button", "<button>Go</button><p>Words</p>", Click("""{"name":"Go"}"""), "suspected_noop"),
        new("a dead button beside a clock", "<button>Go</button><p id=c>0</p><script>setInterval(()=>c.textContent=+c.textContent+1,400)</script>", """{"step":"click","on":{"name":"Go"}},{"step":"click","on":{"name":"Go"}}""", "suspected_noop|suspected_noop"),
        new("a dead button beside a slow clock", "<button>Go</button><p id=c>0</p><script>setInterval(()=>c.textContent=+c.textContent+1,1000)</script>", Click("""{"name":"Go"}"""), "suspected_noop"),
        new("a button that only looks pressed", "<style>.on{background:red}</style><button onclick=\"this.classList.toggle('on')\">Like</button>", Click("""{"name":"Like"}"""), "unverifiable"),
        new("something late", "<button onclick=\"setTimeout(()=>{L('late');document.body.append('Here')},250)\">Go</button>", Click("""{"name":"Go"}"""), "confirmed", "late"),
        new("a disabled one", "<button disabled>Pay</button>", Click("""{"name":"Pay"}"""), "refused element_disabled"),
        new("one in a disabled group", "<fieldset disabled><button>Pay</button></fieldset>", Click("""{"name":"Pay"}"""), "refused element_disabled"),
        new("a covered one", "<button onclick=\"L('no')\">Pay</button><div style='position:fixed;inset:0;background:#fff8'>Cookies <button>Accept</button></div>", Click("""{"name":"Pay"}"""), "refused element_covered", "", "Accept"),
        new("one that is half covered", "<button style='width:300px;height:40px' onclick=\"L('yes')\">Pay</button><div style='position:fixed;left:0;top:0;width:200px;height:100px;background:#eee'>Chat</div>", Click("""{"name":"Pay"}"""), "suspected_noop", "yes"),
        new("one that lets its cover through", "<button onclick=\"L('yes');this.after('ok')\">Pay</button><div style='position:fixed;inset:0;pointer-events:none'></div>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("under its own after", "<style>button{position:relative}button::after{content:'';position:absolute;inset:0}</style><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("far below", "<div style='height:3000px'></div><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("in a box that scrolls, under a bar that stays", "<div style='height:200px;overflow:auto'><div style='position:sticky;top:0;height:60px;background:#eee'>Bar</div><div style='height:900px'></div><button onclick=\"L('yes');this.after('ok')\">Pay</button><div style='height:900px'></div></div>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("one that moves and comes to rest", "<style>@keyframes m{from{transform:translateX(0)}to{transform:translateX(300px)}}button{animation:m .4s linear forwards}</style><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("one that never stands still", "<style>@keyframes m{from{transform:translateX(0)}to{transform:translateX(300px)}}button{animation:m .5s linear infinite alternate}</style><button onclick=\"L('yes')\">Pay</button>", Click("""{"name":"Pay"}"""), "*"),                  // a tab that draws few pictures catches it at times
        new("one that beats", "<style>@keyframes m{from{transform:scale(1)}to{transform:scale(1.06)}}button{animation:m .5s linear infinite alternate}</style><button onclick=\"L('yes');this.after('ok')\">Pay</button>", Click("""{"name":"Pay"}"""), "confirmed", "yes"),
        new("a link over two lines", "<div style='width:130px;font:16px monospace'>aaaaaaa <a href='#x' onclick=\"L('yes')\">bbbb cccccccccc</a> dddd</div>", Click("""{"role":"link"}"""), "*", "yes"),
        new("a card with a button in it", "<div onclick=\"if(event.target.tagName!='BUTTON'){L('card');this.append('ok')}\" style='cursor:pointer;width:300px;height:80px' role=button aria-label=Card><button style='width:180px;height:50px;margin:15px 60px' onclick=\"L('inner')\">Buy</button></div>", Click("""{"name":"Card"}"""), "confirmed", "card"),
        new("two clicks", "<button ondblclick=\"L('two');this.after('ok')\" onclick=\"L('one')\">Go</button>", """{"step":"click","on":{"name":"Go"},"count":2}""", "confirmed", "one,one,two"),
        new("with shift held", "<button onclick=\"L(event.shiftKey+'');this.after('ok')\">Go</button>", """{"step":"click","on":{"name":"Go"},"modifiers":["shift"]},{"step":"click","on":{"name":"Go"}}""", "confirmed|confirmed", "true,false"),
        new("the right button", "<button oncontextmenu=\"L('menu');this.after('ok');return false\">Go</button>", """{"step":"click","on":{"name":"Go"},"button":"right"}""", "confirmed", "menu"),
        new("in a frame", "<iframe style='border:7px solid;padding:5px;margin:20px' srcdoc=\"<button onclick='this.after(1)'>Go</button>\"></iframe>", Click("""{"name":"Go"}"""), "confirmed"),
        new("in a frame at half its size", "<iframe width=600 height=400 style='transform:scale(.5);transform-origin:0 0;border:9px solid' srcdoc=\"<div style='height:200px'></div><button style='margin-left:300px' onclick='this.after(1)'>Go</button>\"></iframe>", Click("""{"name":"Go"}"""), "confirmed"),
        new("in a covered frame", "<iframe srcdoc=\"<button onclick='this.after(1)'>Go</button>\"></iframe><div style='position:fixed;inset:0;background:#fff8'>Banner</div>", Click("""{"name":"Go"}"""), "refused element_covered"),
        new("one that takes its own frame away", "<iframe id=f srcdoc=\"<button onclick='parent.f.remove()'>Close</button>\"></iframe><p>Rest</p>", Click("""{"name":"Close"}"""), "confirmed"),
        new("in a shadow", "<div id=h></div><script>h.attachShadow({mode:'open'}).innerHTML='<button>Go</button>';h.shadowRoot.querySelector('button').onclick=()=>{L('yes');h.shadowRoot.append('ok')}</script>", Click("""{"name":"Go"}"""), "confirmed", "yes"),
        new("one that asks", "<button onclick=\"L(confirm('Sure?')+'');this.after('ok')\">Del</button>", """{"step":"click","on":{"name":"Del"}},{"step":"answerDialog","accept":true}""", "confirmed|confirmed", "true", "Sure?"),
        new("one that asks, and the next step does not answer", "<button onclick=\"confirm('Sure?')\">Del</button>", """{"step":"click","on":{"name":"Del"},"modifiers":["shift"]},{"step":"click","on":{"name":"Del"}}""", "confirmed|refused dialog_open", null, "Sure?"),
        new("one that says something", "<button onclick=\"alert('Saved');this.after('ok')\">Save</button>", Click("""{"name":"Save"}"""), "confirmed", null, "Saved"),
        new("one that opens a tab", "<a target=_blank href='data:text/html,<title>Other</title><p>There</p>'>x</a><button onclick=\"window.open('about:blank').document.write('<title>Other</title><button>In</button>')\">Open</button>", """{"step":"click","on":{"name":"Open"}},{"step":"click","on":{"name":"In"}}""", "confirmed|suspected_noop", null, "tab_opened"),
        new("a menu", "<button aria-expanded=false onclick=\"this.ariaExpanded='true'\">Menu</button>", Click("""{"name":"Menu"}"""), "confirmed", null, "\"expanded\":true"),
        new("one that is late", "<script>setTimeout(()=>document.body.insertAdjacentHTML('beforeend','<button onclick=\"this.after(1)\">Late</button>'),700)</script>", Click("""{"name":"Late"}"""), "confirmed"),
        new("one that is not there", "<p>x</p>", Click("""{"name":"Nope"}"""), "refused not_found"),
        new("the list ends", "<button onclick=\"L('A')\">A</button>", """{"step":"click","on":{"name":"Nope"}},{"step":"click","on":{"name":"A"}},{"step":"click","on":{"name":"A"}}""", "refused not_found|not_run|not_run", ""),
        new("a button called as its form", "<form aria-label=Login onsubmit='return false'><h2>Login</h2><button onclick=\"L('yes');this.after('ok')\">Login</button></form>", Click("""{"name":"Login"}"""), "confirmed", "yes"),
        new("one that is nearly there", "<button>Add to basket</button>", Click("""{"role":"link","name":"Add to basket"}"""), "refused not_found", null, "\"role\":\"button\",\"name\":\"Add to basket\""),

        // ------------------------------------------------ boxes
        new("a box", "<label><input type=checkbox onchange=\"L(this.checked)\"> Terms</label>", Fill("""{"on":{"name":"Terms"},"checked":true}"""), "confirmed", "true"),
        new("one that is ticked already, and off", "<label><input type=checkbox checked disabled> Terms</label>", Fill("""{"on":{"name":"Terms"},"checked":true}"""), "confirmed"),
        new("a box the page draws itself", "<label><input type=checkbox style='position:absolute;opacity:0;width:1px;height:1px' onchange=\"L(this.checked)\"><span>I read the <a href='/terms'>terms and conditions that are long</a> and agree</span></label>", Fill("""{"on":{"role":"checkbox"},"checked":true}"""), "confirmed", "true"),
        new("a hidden box behind its label", "<input type=checkbox id=q style='display:none' onchange=\"L(this.checked)\"><label for=q>Gift</label>", Fill("""{"on":{"name":"Gift"},"checked":true}"""), "confirmed", "true"),
        new("a box that says no", "<label><input type=checkbox onclick=\"event.preventDefault()\"> Terms</label>", Fill("""{"on":{"name":"Terms"},"checked":true}"""), "suspected_noop no_change"),
        new("a switch", "<div role=switch aria-checked=false tabindex=0 onclick=\"this.ariaChecked=this.ariaChecked!='true'\" style='width:40px;height:20px'>Wifi</div>", Fill("""{"on":{"name":"Wifi"},"checked":true}"""), "confirmed"),
        new("a radio button", "<label><input type=radio name=r value=a checked>A</label><label><input type=radio name=r value=b onchange=\"L('b')\">B</label>", Fill("""{"on":{"name":"B"},"checked":true}"""), "confirmed", "b"),
        new("a radio button cannot be cleared", "<label><input type=radio checked>A</label>", Fill("""{"on":{"name":"A"},"checked":false}"""), "refused action_unsupported"),

        // ------------------------------------------------ fields
        new("a field with something in it", "<label>Mail <input value=old@x.org oninput=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Mail"},"value":"ada@example.com"}"""), "confirmed", "*ada@example.com"),
        new("cleared", "<label>Mail <input value=old onchange=\"\"></label><button onclick=\"L('['+document.querySelector('input').value+']')\">x</button>", Fill("""{"on":{"name":"Mail"},"value":""}""") + "," + Click("""{"name":"x"}"""), "confirmed|suspected_noop", "[]"),
        new("the last letter is a key", "<label>Q <input onkeydown=\"L(event.key)\"></label>", Fill("""{"on":{"name":"Q"},"value":"abc"}"""), "confirmed", "a,b,c"),
        new("letters that no keyboard has", "<label>Q <input onchange=\"\" oninput=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Q"},"value":"naïve 東京 🎉"}"""), "confirmed", "*naïve 東京 🎉"),
        new("a field that takes few letters", "<label>Code <input maxlength=4></label>", Fill("""{"on":{"name":"Code"},"value":"123456"}"""), "confirmed", null, "\"got\":\"1234\""),
        new("a field that writes its own way", "<label>Phone <input oninput=\"this.value=this.value.replace(/[^0-9]/g,'').replace(/(...)(?=.)/g,'$1 ')\"></label>", Fill("""{"on":{"name":"Phone"},"value":"0201234567"}"""), "confirmed", null, "020 123 456 7"),
        new("a field that takes nothing", "<label>N <input onkeydown=\"return false\" onbeforeinput=\"event.preventDefault()\"></label>", Fill("""{"on":{"name":"N"},"value":"5"}"""), "suspected_noop no_change"),
        new("a field to be read only", "<label>N <input readonly value=7></label>", Fill("""{"on":{"name":"N"},"value":"5"}"""), "unverifiable not_editable"),
        new("a field that opens another", "<label>To <input readonly onclick=\"d.hidden=false;s.focus()\"></label><div id=d hidden><input id=s aria-label='Where to?' oninput=\"L(this.value)\"></div>", Fill("""{"on":{"name":"To"},"value":"Accra"}"""), "confirmed", "*Accra", "Where to?"),
        new("several lines", "<label>Text <textarea></textarea></label><button onclick=\"L(JSON.stringify(document.querySelector('textarea').value))\">x</button>", Fill("""{"on":{"name":"Text"},"value":"One\nTwo"}""") + "," + Click("""{"name":"x"}"""), "confirmed|suspected_noop", "\"One\\nTwo\""),
        new("several lines in a field of one", "<form onsubmit=\"L('sent')\"><label>Text <input></label></form>", Fill("""{"on":{"name":"Text"},"value":"One\nTwo"}"""), "refused text_dropped", ""),
        new("an editor", "<div contenteditable role=textbox aria-label=Note><p>Old <b>words</b></p></div>", Fill("""{"on":{"name":"Note"},"value":"New"}"""), "confirmed"),
        new("a secret field", "<label>Pw <input type=password></label>", Fill("""{"on":{"name":"Pw"},"value":"hunter2"}"""), "confirmed"),
        new("a date", "<label>Day <input type=date onchange=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Day"},"value":"2027-03-14"}"""), "confirmed", "2027-03-14"),
        new("a wrong date", "<label>Day <input type=date value=2026-01-01 onchange=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Day"},"value":"14 March"}"""), "refused text_dropped", "", "2027-03-14"),
        new("a date that is too early", "<label>Day <input type=date min=2027-01-01 onchange=\"L(this.value)\"></label>", Fill("""{"on":{"name":"Day"},"value":"2020-03-14"}"""), "refused text_dropped", "", "2027-01-01"),
        new("a list", "<label>Land <select onchange=\"L(this.value)\"><option value=fr>France<option value=gh>Ghana</select></label>", Fill("""{"on":{"name":"Land"},"value":"Ghana"}"""), "confirmed", "gh"),
        new("a list without it", "<label>Land <select><option>France<option>Ghana</select></label>", Fill("""{"on":{"name":"Land"},"value":"Togo"}"""), "refused option_not_found", null, "\\\"Ghana\\\""),
        new("a list with two that fit", "<label>Land <select><option>Guinea<option>Guinea-Bissau<option>Gambia</select></label>", Fill("""{"on":{"name":"Land"},"value":"G"}"""), "refused ambiguous_target"),
        new("several of a list", "<label>C <select multiple onchange=\"L([...this.selectedOptions].map(o=>o.value).join('+'))\"><option>Red<option>Green<option>Blue</select></label>", Fill("""{"on":{"name":"C"},"values":["Red","Blue"]}"""), "confirmed", "Red+Blue"),
        new("a list of the page's own", "<button aria-haspopup=listbox aria-expanded=false aria-controls=l aria-label=Size onclick=\"l.hidden=false;this.ariaExpanded='true'\">M</button><ul id=l role=listbox hidden><li role=option onclick=\"L('S')\">Small<li role=option onclick=\"L('L');l.hidden=true\">Large</ul>", Fill("""{"on":{"name":"Size"},"value":"Large"}"""), "confirmed", "L"),
        new("suggestions", "<label>From <input role=combobox aria-expanded=false aria-controls=s oninput=\"s.hidden=false;this.ariaExpanded='true'\"></label><ul id=s role=listbox hidden><li role=option>Accra, all airports<li role=option>Accra Kotoka</ul><button>Search</button>",
            Fill("""{"on":{"name":"From"},"value":"Accra"}""") + "," + Click("""{"name":"Search"}"""), "partial suggestions_open|not_run", null, "Accra Kotoka"),
        new("a form that stops halfway", "<label>A <input></label><label>B <select><option>x</select></label><label>C <input></label>", Fill("""{"on":{"name":"A"},"value":"1"},{"on":{"name":"B"},"value":"y"},{"on":{"name":"C"},"value":"1"}"""), "partial option_not_found", null, "not_run"),
        new("one field changes another", "<label>A <input></label><label>B <input onblur=\"\" oninput=\"document.querySelector('input').value='changed'\"></label>", Fill("""{"on":{"name":"A"},"value":"1"},{"on":{"name":"B"},"value":"2"}"""), "confirmed", null, "changed"),
        new("one of two forms", "<section aria-label=Home><label>City <input></label></section><section aria-label=Work><label>City <input oninput=\"L('work')\"></label></section>", """{"step":"fill","in":{"name":"Work"},"fields":[{"on":{"name":"City"},"value":"X"}]}""", "confirmed", "*work"),

        // ------------------------------------------------ typing
        new("typed after what is there", "<label>Q <input value=red oninput=\"\"></label>", """{"step":"type","on":{"name":"Q"},"text":" mug"}""", "confirmed"),
        new("typed in its place, and sent", "<form onsubmit=\"L(this.q.value);this.after('Results');return false\"><input name=q aria-label=Q value=red></form>", """{"step":"type","on":{"name":"Q"},"text":"blue","keys":"enter","replace":true}""", "confirmed", "blue"),
        new("all chosen and written over", "<label>Q <input value=red oninput=\"L(this.value)\"></label>", """{"step":"type","on":{"name":"Q"},"keys":"primary+a"},{"step":"type","text":"x"}""", "*|confirmed", "*x"),
        new("nobody has the keyboard", "<input>", """{"step":"type","text":"x"}""", "refused focus_unproven"),
        new("escape", "<div id=d role=dialog>Hi</div><script>onkeydown=e=>{if(e.key=='Escape'){L('esc');d.remove()}}</script>", """{"step":"type","keys":"escape"}""", "confirmed", "esc"),
        new("a key with a modifier", "<script>onkeydown=e=>{if(e.key=='K'&&e.shiftKey&&e.ctrlKey){L('yes');document.body.append('ok')}}</script><p>x</p>", """{"step":"type","keys":"ctrl+shift+k"}""", "confirmed", "yes"),
        new("in a frame's field", "<iframe srcdoc=\"<input aria-label=Card>\"></iframe>", """{"step":"type","on":{"name":"Card"},"text":"4242"}""", "confirmed"),
        new("a long text", "<label>T <textarea></textarea></label><button onclick=\"L(document.querySelector('textarea').value.length)\">n</button>", """{"step":"type","on":{"name":"T"},"text":"LONG"},{"step":"click","on":{"name":"n"}}""", "confirmed|suspected_noop", "3000"),
    ];

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task Steps(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var (wrong, slow) = (new ConcurrentQueue<string>(), new ConcurrentQueue<(long Ms, string Name)>());
        var only = System.Environment.GetEnvironmentVariable("HPD_TEST_ONLY");
        await Parallel.ForEachAsync(Cases.Where(c => only is null || c.Name.Contains(only)), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (c, stop) =>
        {
            await using var conversation = await hub.OpenConversationAsync(stop);
            var tab = conversation.Current = await conversation.OpenTabAsync(PageTests.Address("<!doctype html><meta charset=utf-8><title>.</title>" + Log + c.Html), stop);
            await PageTests.UntilAsync(new PageReader(hub, conversation, tab), static v => !v.Loading && v.Title == ".");
            if (c.Name.Contains("clock")) await Task.Delay(1300, stop);
            var steps = ContractTests.Steps(c.Steps.Replace("LONG", string.Concat(Enumerable.Repeat("word. ", 500))));
            var clock = Stopwatch.StartNew();
            string said, effects;
            try
            {
                var result = await new BrowserActor(conversation, new()).RunAsync(steps, stop);
                said = JsonSerializer.Serialize(result, new JsonSerializerOptions(BrowserJson.Default.Options) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                effects = string.Join('|', result.Steps.Select(static s => s.Effect + (s.Error is { } e ? " " + e.Code : "")));
            }
            catch (Exception e) when (e is not OperationCanceledException) { (said, effects) = (e.ToString(), "threw"); }
            slow.Enqueue((clock.ElapsedMilliseconds, c.Name));

            var log = "?";
            try
            {
                foreach (var asking in conversation.Tabs.Where(static t => t.Dialog.IsCompletedSuccessfully)) await new PageActor(hub, conversation, asking).AnswerAsync(false, null, stop);
                log = await ValueAsync(hub, conversation, tab, "log.join()");
            }
            catch (BrowserException e) { log = e.Message; }
            var fits = c.Effects.Split('|').Zip(effects.Split('|')).All(static p => p.First == p.Second || p.First == "*" || p.First.StartsWith("* ") && p.Second.EndsWith(p.First[1..])) && c.Effects.Count(static x => x == '|') == effects.Count(static x => x == '|');
            if (!fits || c.Says is { } words && !said.Contains(words) || c.Log is { } seen && !(seen.StartsWith('*') ? log.EndsWith(seen[1..]) : log == seen))
                wrong.Enqueue($"\n== {c.Name}: {effects}, log [{log}]\n   wanted {c.Effects}, log [{c.Log}] {c.Says}\n   {said}");
        });
        output.WriteLine("the slowest: " + string.Join(", ", slow.OrderByDescending(static s => s.Ms).Take(8).Select(static s => $"{s.Name} {s.Ms}")) + $"; all but the slowest ten take {slow.OrderBy(static s => s.Ms).Take(slow.Count - 10).Average(static s => s.Ms):0} ms");
        string.Concat(wrong).Should().BeEmpty();
    }

    /// <summary>A page uses its rows again, goes elsewhere, and is told raw commands.</summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task What_was_shown_and_where_it_goes(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        async Task<BrowserActResult> ActAsync(string steps)
        {
            var result = await new BrowserActor(conversation, new()).RunAsync(ContractTests.Steps(steps), default);
            output.WriteLine($"{steps}\n  {JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult)}");
            return result;
        }
        string To(string html) => $$"""{"step":"navigate","to":"{{PageTests.Address(html)}}"}""";

        // The first page makes the tab.
        (await ActAsync(To("<title>People</title><script>var log=[]</script><ul>" + string.Concat(new[] { "Ada Lovelace, London", "Bob Smith, Accra", "Eve Jones, Lome" }.Select(static p => $"<li><span>{p}</span> <button onclick=\"log.push(this.previousElementSibling.textContent)\">Delete</button>")) + "</ul>")))
            .Should().Match<BrowserActResult>(static r => r.Ok && r.Page!.Title == "People" && r.Page.Tab == "t1");
        var reader = new PageReader(hub, conversation, conversation.Current!);
        var shown = (await reader.ReadAsync()).Text;
        await reader.ToldAsync(shown, default);
        var ada = System.Text.RegularExpressions.Regex.Match(shown, @"Ada.*?\b(b\d+)\b").Groups[1].Value;

        // Ada is gone, and the page shows Bob in her row, with the same button.
        await ValueAsync(hub, conversation, conversation.Current!, "(()=>{const s=[...document.querySelectorAll('li span')];for(let i=0;i<2;i++)s[i].textContent=s[i+1].textContent;s[2].parentElement.remove()})()");
        var refused = await ActAsync(Click($$"""{"ref":"{{ada}}","role":"button","name":"Delete"}"""));
        refused.Steps[0].Error!.Code.Should().Be("stale_element");
        refused.Steps[0].Error!.Message.Should().Contain("Bob Smith");
        (await ValueAsync(hub, conversation, conversation.Current!, "log.join()")).Should().BeEmpty("nobody asked for Bob to be deleted");
        // It has been told now, so the same again is meant.
        (await ActAsync(Click($$"""{"ref":"{{ada}}"}"""))).Steps[0].Effect.Should().NotBe(Effects.Refused);
        (await ValueAsync(hub, conversation, conversation.Current!, "log.join()")).Should().Be("Bob Smith, Accra");
        refused.View.Should().Contain("Bob Smith", "what is there now is shown with the refusal");

        // Elsewhere the ref is nobody's.
        (await ActAsync(To("<title>Second</title><button>Delete</button>") + "," + Click($$"""{"ref":"{{ada}}"}"""))).Steps.Select(static s => s.Error?.Code).Should().Equal(null, "stale_element");
        (await ActAsync("""{"step":"navigate","to":"back"}""")).Page!.Title.Should().Be("People");
        (await ActAsync("""{"step":"navigate","to":"back"},{"step":"navigate","to":"back"}""")).Steps[1].Should().Match<StepAnswer>(static s => s.Effect == Effects.Refused || s.Effect == Effects.NotRun);
        (await ActAsync("""{"step":"navigate","to":"forward"},{"step":"navigate","to":"reload"}""")).Ok.Should().BeTrue();
        var nowhere = await ActAsync("""{"step":"navigate","to":"https://shop.example/a?key=1"},{"step":"click","on":{"name":"x"}}""");
        nowhere.Steps.Select(static s => s.Effect).Should().Equal(Effects.SuspectedNoop, Effects.NotRun);
        nowhere.Steps[0].Error!.Code.Should().Be("navigation_failed");
        nowhere.Steps[0].Error!.Message.Should().StartWith("https://shop.example/a did not open: ").And.NotContain("key");

        // Another tab, named, and closed.
        (await ActAsync($$$"""{"step":"navigate","tab":"new","to":"{{{PageTests.Address("<title>Two</title><p>x</p>")}}}","size":{"width":500,"height":400}}""")).Should().Match<BrowserActResult>(static r => r.Page!.Tab == "t2" && r.Tabs!.Single().Tab == "t1");
        (await ValueAsync(hub, conversation, conversation.Current!, "innerWidth")).Should().Be("500");
        (await ActAsync("""{"step":"closeTab"}""")).Page!.Tab.Should().Be("t1");

        // Raw commands: checked, kept to the tab, and told as they are.
        var cdp = hub.Client.Protocol == BrowserProtocol.Cdp;
        var right = await ActAsync(cdp ? """{"step":"send","method":"Emulation.setTimezoneOverride","params":{"timezoneId":"Africa/Accra"}}""" : """{"step":"send","method":"emulation.setTimezoneOverride","params":{"timezone":"Africa/Accra"}}""");
        right.Steps[0].Effect.Should().Be(Effects.Unverifiable);
        right.Ok.Should().BeTrue();
        (await ActAsync(cdp ? """{"step":"send","method":"Emulation.setTimezoneOverride","params":{"timezone":"x"}}""" : """{"step":"send","method":"emulation.setTimezoneOverride","params":{"timezoneId":"x"}}""")).Steps[0].Error!.Code.Should().Be("unknown_parameter");
        (await ActAsync(cdp ? """{"step":"send","method":"emulation.setTimezoneOverride"}""" : """{"step":"send","method":"Emulation.setTimezoneOverride"}""")).Steps[0].Error!.Code.Should().Be("wrong_protocol");
        (await ActAsync(cdp ? """{"step":"send","method":"Runtime.evaluate","params":{"expression":"1"}}""" : """{"step":"send","method":"script.evaluate","params":{"expression":"1","target":{"context":"t1"},"awaitPromise":false}}""")).Steps[0].Effect.Should().Be(Effects.Refused);
    }

    /// <summary>
    /// Steps on real sites, for a person to look at: HPD_TEST_ACTS is a file with lines of "allow" and a host, of "#" and a name, and under it lists of steps, one call each.
    /// </summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task Real_sites(string name)
    {
        var acts = System.Environment.GetEnvironmentVariable("HPD_TEST_ACTS");
        Skip.If(acts is null, "HPD_TEST_ACTS is not set");
        var lines = await File.ReadAllLinesAsync(acts);
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Only([.. lines.Where(static l => l.StartsWith("allow ", StringComparison.Ordinal)).Select(static l => l[6..])]));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var tasks = string.Join('\n', lines.Where(static l => !l.StartsWith("allow ", StringComparison.Ordinal))).Split("\n# ", StringSplitOptions.RemoveEmptyEntries);
        await Parallel.ForEachAsync(tasks, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (task, stop) =>
        {
            await using var conversation = await hub.OpenConversationAsync(stop);
            var said = new System.Text.StringBuilder();
            foreach (var call in task.Split('\n')[1..].Where(static l => l.Length > 0))
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    var result = await new BrowserActor(conversation, new()).RunAsync(ContractTests.Steps(call), stop);
                    said.Append($"\n> {call}\n  {clock.ElapsedMilliseconds} ms {string.Join(" | ", result.Steps.Select(static s => $"{s.Step} {s.Effect} {s.Got?.GetRawText()} {(s.Error is { } e ? $"{e.Code}: {e.Message} {string.Join(", ", e.Things?.Select(static t => $"{t.Role} {t.Name ?? t.Text}") ?? [])}" : "")}"))}\n  {result.Page?.Title} {result.Page?.Address} {string.Join("; ", result.Notes?.Select(static n => $"{n.Kind} {n.Text}") ?? [])}\n{result.View?.Replace("\n", "\n      ").Insert(0, "      ")}");
                }
                catch (Exception e) when (e is not OperationCanceledException) { said.Append($"\n> {call}\n  {clock.ElapsedMilliseconds} ms THREW {e}"); }
            }
            output.WriteLine($"\n== {task.Split('\n')[0].TrimStart('#', ' ')}{said}");
        });
    }

    private sealed class Clock : TimeProvider
    {
        public long Minutes { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Minutes * 60;
    }

    [Fact]
    public async Task A_call_that_is_run_again_does_nothing_again()
    {
        var (time, done) = (new Clock(), 0);
        var store = new ReplyStore(time);
        Task<BrowserActResult> Act() { done++; return Task.FromResult(new BrowserActResult { Ok = true, Steps = [new() { Step = "click", Effect = Effects.Confirmed }] }); }
        (await store.OnceAsync("a", 1, Act)).Notes.Should().BeNull();
        var again = await store.OnceAsync("a", 1, Act);
        (done, again.Ok, again.Notes!.Single().Kind).Should().Be((1, true, NoteKinds.Repeated));
        time.Minutes = 11;
        (await store.OnceAsync("a", 1, Act)).Error!.Code.Should().Be("replay_unknown");
        await FluentActions.Awaiting(() => store.OnceAsync("b", 1, static () => throw new IOException())).Should().ThrowAsync<IOException>();
        (await store.OnceAsync("b", 1, Act)).Error!.Code.Should().Be("replay_unknown", "it broke off, and nobody knows what it had done");
        done.Should().Be(1);
    }

    /// <summary>What an expression gives in the page's own world.</summary>
    internal static async Task<string> ValueAsync(BrowserHub hub, BrowserConversation conversation, BrowserTab tab, string expression)
    {
        var cdp = hub.Client.Protocol == BrowserProtocol.Cdp;
        var answer = await hub.Client.SendAsync(cdp ? "Runtime.evaluate" : "script.evaluate", System.Text.Encoding.UTF8.GetBytes(cdp
            ? JsonSerializer.Serialize(new { expression, returnByValue = true }) : JsonSerializer.Serialize(new { expression, target = new { context = tab.Id }, awaitPromise = false })), cdp ? tab.Session : null);
        return answer.GetProperty("result").TryGetProperty("value", out var value) ? value.ToString() : answer.GetRawText();
    }
}
