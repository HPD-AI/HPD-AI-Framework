using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Lists that are hard to get whole, each on a page of its own, and what <c>collect</c> says of them, which has to be the same in every browser.</summary>
[Collection(nameof(Alone))]
public sealed class CollectTests(ITestOutputHelper output)
{
    /// <param name="Steps">As a model writes them. ¦ ends a call, and NEXT is the next of the last one.</param>
    /// <param name="Rows">What each collect says: the effect with the code of its error, why it ended, how many it has of how many the page claims, and its rows, with numbers that follow each other as 1-9.</param>
    /// <param name="Says">Words that are in the answer, or with ! that are not.</param>
    /// <param name="Most">How long it may take, in ms: nobody waits for more where the page says that there is none.</param>
    private sealed record Case(string Name, string Html, string Steps, string Rows, string? Says = null, string? Log = null, int Most = 20_000);

    private const string Script = "<script>var log=[];const L=x=>log.push(x),by=x=>document.getElementById(x),li=(a,b)=>{let h='';for(let i=a;i<=b;i++)h+='<li><b>Row '+i+'</b> <span>costs '+i*3+' francs</span></li>';return h}</script>";
    private static string Collect(string rest, string on = """{"ref":"LIST"}""") => $$"""{"step":"collect","on":{{on}}{{(rest.Length > 0 ? "," + rest : "")}}}""";
    /// <summary>CI's Macs take three times as long for everything.</summary>
    private static readonly int Slow = OperatingSystem.IsMacOS() ? 3 : 1;
    private const string Next = "\"more\":{\"name\":\"Next\"}";

    /// <summary>Draws only the rows that are in sight, in a fixed number of elements that are used again.</summary>
    private static string Virtual(string box, int rows) =>
        """<div id=box style="BOX"><ul id=l style="position:relative;margin:0;padding:0;height:HIGHpx"></ul></div><script>for(let k=0;k<30;k++)by('l').insertAdjacentHTML('beforeend','<li style="position:absolute;height:30px;width:400px"><b></b> <span></span></li>');const draw=()=>{const f=Math.max(0,Math.min(ROWS-30,Math.floor(TOP/30)-3));for(let i=f;i<f+30;i++){const e=by('l').children[i%30];e.style.top=i*30+'px';e.firstChild.textContent='Row '+(i+1);e.lastChild.textContent='costs '+(i+1)*3+' francs'}};draw();WHO.addEventListener('scroll',()=>requestAnimationFrame(draw))</script>"""
            .Replace("BOX", box).Replace("HIGH", $"{rows * 30}").Replace("ROWS", $"{rows}").Replace("TOP", box.Length > 0 ? "by('box').scrollTop" : "scrollY").Replace("WHO", box.Length > 0 ? "by('box')" : "window");

    private static readonly Case[] Cases =
    [
        // ------------------------------------------------ scrolling
        new("a list that uses its rows again", Virtual("height:400px;overflow:auto;width:500px", 300), Collect("\"limit\":500"), "confirmed nothing_more 300: Row 1-300, 159 shown"),
        new("the same as the page scrolls", "<h1>Shop</h1>" + Virtual("", 400), Collect("\"limit\":500"), "confirmed nothing_more 400: Row 1-400, 159 shown"),
        new("one that says how many it has", Virtual("height:400px;overflow:auto;width:500px", 200).Replace("<ul", "<ul role=listbox").Replace("<li", "<li role=option aria-setsize=200"), Collect(""), "confirmed nothing_more 200/200: Row 1-200, 159 shown", Most: 12_000),
        new("a box that scrolls inside the page", "<p style='height:900px'>Words</p><div id=box style='height:300px;overflow:auto'><ul id=l></ul></div><p style='height:900px'>More words</p><script>let n=0;const more=()=>{if(n<60){by('l').insertAdjacentHTML('beforeend',li(n+1,n+20));n+=20}};more();by('box').onscroll=()=>{const b=by('box');if(b.scrollTop+b.clientHeight>b.scrollHeight-50)setTimeout(more,200)}</script>", Collect(""), "confirmed nothing_more 60: Row 1-60"),
        new("more comes at the end of the page, under a footer", "<ul id=l></ul><footer style='height:1500px'>About us</footer><script>let n=0,on=0;const more=()=>{if(n<60){by('l').insertAdjacentHTML('beforeend',li(n+1,n+30));n+=30}on=0};more();onscroll=()=>{if(!on&&scrollY+innerHeight>document.body.scrollHeight-20){on=1;setTimeout(more,400)}}</script>", Collect(""), "confirmed nothing_more 60: Row 1-60"),
        new("nothing until the wheel is used", "<ul id=l></ul><script>let n=5;by('l').innerHTML=li(1,5);addEventListener('wheel',e=>{if(e.isTrusted&&e.deltaY>0&&n<15){by('l').insertAdjacentHTML('beforeend',li(n+1,n+5));n+=5}})</script>", Collect(""), "confirmed nothing_more 15: Row 1-15"),
        new("all rows are there, far down the page", "<ul id=l></ul><script>by('l').innerHTML=li(1,500)</script>", Collect("\"limit\":1000"), "confirmed nothing_more 500: Row 1-500, 159 shown"),
        new("the page says that these are all", "<p>40 results</p><ul id=l></ul><script>by('l').innerHTML=li(1,40)</script>", Collect(""), "confirmed nothing_more 40/40: Row 1-40", Most: 2500),
        new("what was collected is no news after that", "<h1>Shop</h1><ul id=l></ul><p>The end</p><script>by('l').innerHTML=li(1,40)</script>", Collect("") + """¦{"step":"wait","on":{"text":"The end"}}""", "confirmed nothing_more 40: Row 1-40", "Nothing on the page is different."),
        new("named by what all of its items are", "<ul id=l></ul><script>by('l').innerHTML=li(1,40)</script>", Collect("", """{"role":"listitem"}"""), "confirmed nothing_more 40: Row 1-40"),
        new("items of two lists", "<ol><li>Home<li>Help</ol><p>Words</p><ul id=l></ul><script>by('l').innerHTML=li(1,40)</script>", Collect("", """{"role":"listitem"}"""), "refused ambiguous_target"),
        new("it says more than it shows", "<p>302 results</p><ul id=l></ul><script>by('l').innerHTML=li(1,40)</script>", Collect(""), "confirmed nothing_more 40/302: Row 1-40"),
        new("an advert between rows", "<style>li{height:60px}</style><ul id=l></ul><script>let n=0;const more=()=>{if(n<60){by('l').insertAdjacentHTML('beforeend',li(n+1,n+20)+'<li class=ad><iframe srcdoc=Buy></iframe></li>');n+=20}};more();onscroll=()=>{if(scrollY+innerHeight>document.body.scrollHeight-20)more()}</script>", Collect(""), "confirmed nothing_more 60: Row 1-60"),
        new("minutes that go on while it is scrolled", "<style>li{height:60px}</style><ul id=l></ul><script>let n=0,t=1;const more=()=>{if(n<60){let h='';for(let i=n+1;i<=n+20;i++)h+='<li><a href=\"/p'+i+'\">Row '+i+'</a> <i>'+t+' minutes ago</i></li>';by('l').insertAdjacentHTML('beforeend',h);n+=20;t++;for(const e of document.querySelectorAll('i'))e.textContent=t+' minutes ago'}};more();onscroll=()=>{if(scrollY+innerHeight>document.body.scrollHeight-20)more()}</script>", Collect(""), "confirmed nothing_more 60: Row 1-60"),
        new("the wheel goes three times as far as it should", Virtual("height:400px;overflow:auto;width:500px", 150) + "<script>by('box').addEventListener('wheel',e=>{e.preventDefault();by('box').scrollTop+=e.deltaY*3},{passive:false})</script>", Collect(""), "confirmed nothing_more 150: Row 1-150", "!may be missing"),
        new("the wheel works late, and twice as far then", Virtual("height:400px;overflow:auto;width:500px", 180) + "<script>by('box').addEventListener('wheel',e=>{e.preventDefault();setTimeout(()=>{by('box').scrollTop+=e.deltaY},650)},{passive:false})</script>", Collect(""), "confirmed nothing_more 180: Row 1-180, 159 shown", "!may be missing", Most: 60_000),
        new("the wheel works very late", Virtual("height:400px;overflow:auto;width:500px", 180) + "<script>by('box').addEventListener('wheel',e=>{e.preventDefault();setTimeout(()=>{by('box').scrollTop+=e.deltaY},1300)},{passive:false})</script>", Collect(""), "confirmed nothing_more 180: Row 1-180, 159 shown", "!may be missing", Most: 60_000),
        new("it jumps further each time than can be made good", Virtual("height:400px;overflow:auto;width:500px", 180) + "<script>by('box').addEventListener('wheel',e=>{e.preventDefault();by('box').scrollTop+=e.deltaY>0?1200:-1200},{passive:false})</script>", Collect(""), "confirmed nothing_more *", "may be missing", Most: 60_000),
        new("an alert on the way", "<ul id=l></ul><script>let n=20;by('l').innerHTML=li(1,20);onscroll=()=>{if(n<40&&scrollY+innerHeight>document.body.scrollHeight-20){n=40;alert('Still there?');by('l').insertAdjacentHTML('beforeend',li(21,40))}}</script><p style='height:900px'></p>", Collect(""), "confirmed nothing_more 40: Row 1-40", "Still there?"),
        new("an alert while the wheel turns", "<ul id=l></ul><script>let n=20;by('l').innerHTML=li(1,20);addEventListener('wheel',()=>{if(n<40){n+=10;by('l').insertAdjacentHTML('beforeend',li(n-9,n));alert('Still there?')}})</script>", Collect(""), "confirmed nothing_more 40: Row 1-40", "Still there?"),
        new("it closes its tab", "<script>if(!window.opener)0</script><ul id=l></ul><script>by('l').innerHTML=li(1,80);</script>", "CLOSES" + Collect(""), "partial tab_not_yours refused *"),
        new("in a frame", "<p>Ours</p><iframe id=f style='width:600px;height:300px'></iframe><script>by('f').srcdoc='<ul id=l></ul><script>const li=(a,b)=>{let h=\"\";for(let i=a;i<=b;i++)h+=\"<li><b>Row \"+i+\"</b> <span>costs \"+i*3+\" francs</span></li>\";return h};let n=20;l.innerHTML=li(1,20);onscroll=()=>{if(n<60&&scrollY+innerHeight>document.documentElement.scrollHeight-20){l.insertAdjacentHTML(\"beforeend\",li(n+1,n+20));n+=20}}<\\/script>'</script>", Collect(""), "confirmed nothing_more 60: Row 1-60"),

        // ------------------------------------------------ paging
        new("show more that adds", "<ul id=l></ul><button onclick='setTimeout(more,300)'>Show more</button><script>let n=0;const more=()=>{by('l').insertAdjacentHTML('beforeend',li(n+1,n+10));n+=10;if(n==40)document.querySelector('button').remove()};more()</script>", Collect("\"more\":{\"name\":\"Show more\"}"), "confirmed nothing_more 40: Row 1-40", Most: 6000),
        new("show more that counts down and is switched off while it loads", "<ul id=l></ul><button id=b onclick='b.disabled=true;setTimeout(more,1700)'></button><script>let n=0;const more=()=>{by('l').insertAdjacentHTML('beforeend',li(n+1,n+10));n+=10;by('b').textContent='Show '+(30-n)+' more';by('b').disabled=n==30};more()</script>", Collect("\"more\":{\"ref\":\"REF(Show)\"}"), "confirmed nothing_more 30: Row 1-30", Most: 9000),
        new("next that replaces", "<ul id=l></ul><button id=b onclick='p++;draw()'>Next</button><script>let p=0;const draw=()=>{by('l').innerHTML=li(p*10+1,p*10+10);by('b').disabled=p==3};draw()</script>", Collect(Next), "confirmed nothing_more 40: Row 1-40", "!given as more", Most: 6000),
        new("the next page comes in two pieces", "<ul id=l></ul><button id=b onclick='p++;by(\"l\").innerHTML=li(p*10+1,p*10+5);by(\"b\").disabled=p==2;setTimeout(()=>by(\"l\").insertAdjacentHTML(\"beforeend\",li(p*10+6,p*10+10)),120)'>Next</button><script>let p=0;by('l').innerHTML=li(1,10)</script>", Collect(Next), "confirmed nothing_more 30: Row 1-30"),
        new("a last page that comes again and again", "<ul id=l></ul><button onclick='p=Math.min(2,p+1);draw()'>Next</button><script>let p=0;const draw=()=>{by('l').innerHTML=li(p*10+1,p*10+10)};draw()</script>", Collect(Next), "confirmed nothing_more 30: Row 1-30", "taken for the end"),
        new("two rows that are the same", "<table id=l><tr><th>Name<th>Price</table><button id=b onclick='p++;draw()'>Next</button><script>let p=0;const draw=()=>{for(const r of [...by('l').rows].slice(1))r.remove();by('l').insertAdjacentHTML('beforeend','<tr><td>Mug '+p+'<td>$4<tr><td>Mug '+p+'<td>$4<tr><td>Cup '+p+'<td>$2');by('b').disabled=p==1};draw()</script>", Collect(Next), "confirmed nothing_more 6: Mug 0, Mug 0, Cup 0, Mug 1, Mug 1, Cup 1", "\"columns\":[\"Name\",\"Price\"]"),
        new("the same words with another address", "<ul id=l></ul><button id=b onclick='p++;draw()'>Next</button><script>let p=0;const draw=()=>{by('l').innerHTML=[1,2,3].map(i=>'<li><a href=\"/o'+(p*3+i)+'\">Order</a> <b>$4</b></li>').join('');by('b').disabled=p==1};draw()</script>", Collect(Next + ",\"links\":true"), "confirmed nothing_more 6: Order $4, Order $4, Order $4, Order $4, Order $4, Order $4", "/o6"),
        new("a dead next", "<ul id=l></ul><button>Next</button><script>by('l').innerHTML=li(1,10)</script>", Collect(Next), "confirmed nothing_more 10: Row 1-10", "did nothing when it was pressed"),
        new("a next that asks", "<ul id=l></ul><button onclick='if(confirm(\"Leave?\"))L(1);by(\"l\").innerHTML=li(11,20)'>Next</button><script>by('l').innerHTML=li(1,10)</script>", Collect(Next), "partial dialog_open refused 10: Row 1-10", "Leave?"),
        new("a next that is covered", "<ul id=l></ul><button>Next</button><div style='position:fixed;inset:0;background:#fff'><button>Accept</button></div><script>by('l').innerHTML=li(1,10)</script>", Collect(Next), "partial element_covered refused 10: Row 1-10"),
        new("a next that is not there", "<ul id=l></ul><script>by('l').innerHTML=li(1,10)</script>", Collect("\"more\":{\"name\":\"Weiter\"}"), "partial not_found refused 10: Row 1-10"),
        new("a next that is off in its own way", "<ul id=l></ul><ul class=pages><li class=disabled id=i><a href='#n' onclick='L(1);return false'>Next</a></li></ul><script>by('l').innerHTML=li(1,10)</script>", Collect(Next), "confirmed nothing_more 10: Row 1-10", null, "", 3000),
        new("above the list and under it", "<button onclick='p++;draw()'>Next</button><ul id=l></ul><button onclick='p++;draw()'>Next</button><script>let p=0;const draw=()=>{by('l').innerHTML=li(p*10+1,p*10+10);for(const b of document.querySelectorAll('button'))b.disabled=p==2};draw()</script>", Collect(Next), "confirmed nothing_more 30: Row 1-30"),
        new("only numbers", "<ul id=l></ul><nav id=n></nav><script>let p=1;const draw=()=>{by('l').innerHTML=li(p*10-9,p*10);by('n').innerHTML=[1,2,3,4].map(i=>i==p?'<b aria-current=page>'+i+'</b> ':'<a href=\"#p'+i+'\" onclick=\"p='+i+';draw()\">'+i+'</a> ').join('')};draw()</script>", Collect("\"more\":{\"role\":\"link\",\"name\":\"2\"}"), "confirmed nothing_more 40: Row 1-40"),
        new("the list is drawn anew with each page", "<div id=w></div><button id=b onclick='p++;draw()'>Next</button><script>let p=0;const draw=()=>{by('w').innerHTML='<ul class=rows>'+li(p*10+1,p*10+10)+'</ul>';by('b').disabled=p==2};draw()</script>", Collect(Next), "confirmed nothing_more 30: Row 1-30"),
        new("cards that only repeat, and one on the last page", "<div id=l></div><button id=b onclick='p++;draw()'>Next</button><script>let p=0;const draw=()=>{let h='';for(let i=p*6+1;i<=Math.min(13,p*6+6);i++)h+='<div class=card><h3>Row '+i+'</h3><p>costs '+i+' francs</p><button>Buy</button></div>';by('l').innerHTML=h;by('b').disabled=p==2};draw()</script>", Collect(Next, """{"text":"Row 2"}"""), "confirmed nothing_more 13: Row 1-13"),

        // ------------------------------------------------ limits, and going on
        new("a limit in the middle of a page", "<ul id=l></ul><button id=b onclick='p++;L(p);draw()'>Next</button><script>let p=0;const draw=()=>{by('l').innerHTML=li(p*10+1,p*10+10);by('b').disabled=p==3};draw()</script>", Collect(Next + ",\"limit\":15") + "¦" + Collect("\"from\":NEXT,\"limit\":15") + "¦" + Collect("\"from\":NEXT,\"limit\":15"),
            "confirmed limit 15: Row 1-15 ¦ confirmed limit 30: Row 16-30 ¦ confirmed nothing_more 40: Row 31-40", null, "1,2,3"),
        new("more than can be shown", "<ul id=l></ul><script>let h='';for(let i=1;i<=100;i++)h+='<li><b>Row '+i+'</b> <span>'+'word '.repeat(30)+'</span></li>';by('l').innerHTML=h;onscroll=()=>L(1)</script>", Collect("") + "¦" + Collect("\"from\":NEXT") + "¦" + Collect("\"from\":NEXT"),
            "confirmed nothing_more 100: Row 1-100, 43 shown ¦ confirmed nothing_more 100: Row 44-100, 43 shown ¦ confirmed nothing_more 100: Row 87-100"),
        new("going on when the page is another one", "<ul id=l></ul><script>by('l').innerHTML=li(1,30)</script>", Collect("\"limit\":10") + """¦{"step":"navigate","to":"reload"}¦""" + Collect("\"from\":10"), "confirmed limit 10: Row 1-10 ¦ refused stale_element"),
        new("going on with another list", "<ul id=l></ul><p>Others</p><ol><li>Ada Lovelace<li>Bob Smith<li>Eve Jones</ol><script>by('l').innerHTML=li(1,30)</script>", Collect("\"limit\":10") + "¦" + Collect("\"from\":10", """{"text":"Bob Smith"}""") + "¦" + Collect("\"from\":10", """{"text":"costs 12 francs"}"""), "confirmed limit 10: Row 1-10 ¦ refused invalid_step ¦ confirmed nothing_more 30: Row 11-30"),
        new("nothing to go on with", "<ul id=l></ul><script>by('l').innerHTML=li(1,30)</script>", Collect("\"from\":10"), "refused stale_element"),
        new("a hole in nothing", "<p>Words</p>", Collect("", """{"text":"Words"}"""), "refused not_found"),
    ];

    private const string Hangs = "<ul id=l></ul><button onclick='for(;;);'>Next</button><script>by('l').innerHTML=li(1,10)</script>";

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task Lists(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var (wrong, told) = (new ConcurrentQueue<string>(), new ConcurrentQueue<string>());
        var only = System.Environment.GetEnvironmentVariable("HPD_TEST_ONLY");
        await Parallel.ForEachAsync(Cases.Where(c => only is null || c.Name.Contains(only)), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (c, stop) => await OneAsync(c, stop));
        // One that hangs holds the others up in Firefox, where they share a process.
        if (only is null || "a page that never comes back".Contains(only)) await OneAsync(new("a page that never comes back", Hangs, Collect(Next), "partial delivery_uncertain refused 10: Row 1-10", Most: 30_000), default);
        foreach (var line in told.Order(StringComparer.Ordinal)) output.WriteLine(line);
        string.Concat(wrong).Should().BeEmpty();

        async Task OneAsync(Case c, CancellationToken stop)
        {
            await using var conversation = await hub.OpenConversationAsync(stop);
            var tab = conversation.Current = await conversation.OpenTabAsync(PageTests.Address("<!doctype html><meta charset=utf-8><title>.</title>" + Script + c.Html), stop);
            var reader = new PageReader(hub, conversation, tab);
            var view = await PageTests.UntilAsync(reader, static v => !v.Loading && v.Title == "." && v.Lines.Count > 0);
            await reader.ToldAsync(view.Text, stop);
            var steps = System.Text.RegularExpressions.Regex.Replace(c.Steps, @"REF\((.*?)\)", m => System.Text.RegularExpressions.Regex.Matches(view.Lines.First(l => l.Contains(m.Groups[1].Value)), @"\bb\d+\b")[^1].Value);
            string? list;
            // The list is named by something in it, as a model does that saw one of its rows.
            list = (await reader.FindAsync(new() { Text = c.Html.Contains("Mug") ? "Mug 0" : c.Html.Contains("Order") ? "Order" : "Row 3" }, null, 1, false, stop)).Found.FirstOrDefault()?.Ref;
            var closes = steps.StartsWith("CLOSES", StringComparison.Ordinal);
            var (said, rows, next, longest) = ("", new List<string>(), (int?)null, 0L);
            try
            {
                foreach (var call in steps.Replace("CLOSES", "").Split('¦'))
                {
                    var clock = Stopwatch.StartNew();
                    var acting = new BrowserActor(conversation, new()).RunAsync(ContractTests.Steps(call.Replace("NEXT", $"{next}").Replace("LIST", list)), stop);
                    if (closes) { await Task.Delay(700 * Slow, stop); await hub.Client.SendAsync(hub.Client.Protocol == BrowserProtocol.Cdp ? "Target.closeTarget" : "browsingContext.close", Encoding.UTF8.GetBytes(hub.Client.Protocol == BrowserProtocol.Cdp ? $$"""{"targetId":"{{tab.Id}}"}""" : $$"""{"context":"{{tab.Id}}"}"""), cancellationToken: stop); }
                    var result = await acting;
                    longest = Math.Max(longest, clock.ElapsedMilliseconds);
                    said += JsonSerializer.Serialize(result, new JsonSerializerOptions(BrowserJson.Default.Options) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
                    foreach (var step in result.Steps.Where(static s => s.Step == "collect")) { rows.Add(Short(step)); (next, list) = (step.Next ?? next, step.On?.Ref ?? list); }
                    // What the answer has as rows, its view has not once more.
                    var twice = result.Steps.SelectMany(static s => s.Told ?? []).Where(static r => r.On is not null && r.Cells[0].StartsWith("Row ", StringComparison.Ordinal)).Select(static r => string.Join(' ', r.Cells[0].Split(' ').Take(2)))
                        .Where(r => System.Text.RegularExpressions.Regex.IsMatch(result.View ?? "", $@"\b{r}\b")).ToList();
                    if (twice.Count > 0) rows.Add($"the view has {string.Join(", ", twice)} again");
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { said += e; rows.Add("threw"); }

            var log = "";
            if (c.Log is not null) log = await ActTests.ValueAsync(hub, conversation, tab, "log.join()");
            var all = string.Join(" ¦ ", rows);
            told.Enqueue($"{c.Name}: {all} ({longest} ms)");
            // What counts is that nobody is told of a whole list that is none. A machine with much to do can be too late for such a wheel, or come to the end of the time with what it has so far.
            if (Slow > 1 && c.Name.StartsWith("the wheel works", StringComparison.Ordinal)
                && (said.Contains("may be missing") || System.Text.RegularExpressions.Regex.IsMatch(all, @"^partial wait_timeout time (\d+): Row 1-\1(, \d+ shown)?$"))) return;
            var fits = c.Rows.Contains('*') ? all.StartsWith(c.Rows[..c.Rows.IndexOf('*')], StringComparison.Ordinal) : all == c.Rows;
            if (!fits || longest > c.Most * Slow * Slow || c.Log is { } seen && log != seen || c.Says is { } words && (words[0] == '!' ? said.Contains(words[1..]) : !said.Contains(words)))
                wrong.Enqueue($"\n== {c.Name}: {all} in {longest} ms, log [{log}]\n   wanted {c.Rows} {c.Says} [{c.Log}]\n   {(said.Length > 5000 ? said[..4000] + " … " + said[^1000..] : said)}");
        }
    }

    /// <summary>A site whose pages are documents of their own. Its name goes through the filter of the sandbox to the proxy of this machine, which here is the site itself.</summary>
    private sealed class Site : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string? _before = System.Environment.GetEnvironmentVariable("HTTP_PROXY");

        public Site()
        {
            _listener.Start();
            System.Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            _ = ServeAsync();
        }

        private static string Rows(int page, int each = 10) => string.Concat(Enumerable.Range((page - 1) * each + 1, each).Select(static i => $"<li><a href=/row/{i}>Row {i}</a> <span>costs {i * 3} francs</span></li>"));

        /// <summary>Loads the next ones with a request when the end of the page is reached.</summary>
        private static string Endless(string request) => $$"""<ul>{{Rows(1)}}</ul><script>let p=1,on=0;onscroll=async()=>{if(on||p>3||scrollY+innerHeight<document.documentElement.scrollHeight-50)return;on=1;try{const r=await fetch({{request}});document.querySelector('ul').insertAdjacentHTML('beforeend',await r.text())}catch{document.body.append('It failed')}on=0}</script>""";

        private static (string Status, string Text, int Wait) Answer(string path, int page) => path switch
        {
            "/pages" => ("200 OK", $"<h1>Mugs</h1>{(page == 2 ? "<div>A notice</div>" : "")}<ul><li><a href=/>Home</a><li><a href=/help>Help</a><li><a href=/cart>Cart</a></ul><p>{page * 10 - 9}-{page * 10} of 40</p><ul class=rows>{Rows(page)}</ul>{(page < 4 ? $"<a href=/pages?page={page + 1}>Next</a>" : "")}", 0),
            "/again" => ("200 OK", $"<ul class=rows>{Rows(Math.Min(page, 3))}</ul><a href=/again?page={page + 1}>Next</a>", 0),
            "/late" => ("200 OK", $"<ul class=rows></ul><a href=/late?page={page + 1}>Next</a><script>setTimeout(()=>document.querySelector('ul').innerHTML=`{(page < 4 ? Rows(page) : "")}`,{(page == 1 ? 0 : 900)});if({page}==3)document.querySelector('a').remove()</script>", 0),
            "/broken" when page == 3 => ("500 Oops", "<h1>Something went wrong</h1>", 0),
            "/broken" => ("200 OK", $"<ul class=rows>{Rows(page)}</ul><a href=/broken?page={page + 1}>Next</a>", 0),
            "/advert" => ("200 OK", $"<ul class=rows>{Rows(page)}</ul>{(page < 3 ? $"<a href=/advert?page={page + 1} onclick=\"open('/else')\">Next</a>" : "")}", 0),
            "/slow" => ("200 OK", Endless("'/more?page='+(++p)"), 0),
            "/asks" => ("200 OK", Endless("'/more?page='+(++p),{method:'POST',body:'page='+p}"), 0),
            "/leaves" => ("200 OK", $"<ul>{Rows(1, 30)}</ul><script>addEventListener('wheel',()=>setTimeout(()=>location='/else',300),{{once:true}})</script>", 0),
            "/more" => ("200 OK", Rows(page), page == 3 ? 2000 : 300),
            _ => ("200 OK", "<title>Else</title><p>Something else</p>", 0),
        };

        private async Task ServeAsync()
        {
            try { while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync()); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }

        private static async Task AnswerAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                for (var one = new byte[1]; !head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal); head.Append((char)one[0])) if (await stream.ReadAsync(one) == 0) return;
                var lines = head.ToString().Split("\r\n");
                await stream.ReadExactlyAsync(new byte[lines.FirstOrDefault(static l => l.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)) is { } said ? int.Parse(said[15..]) : 0]);
                var at = new Uri(new Uri("http://list.example"), lines[0].Split(' ')[1]);
                var (status, text, wait) = Answer(at.AbsolutePath, at.Query.Split('=') is [_, var page] ? int.Parse(page) : 1);
                await Task.Delay(wait);
                var style = at.AbsolutePath == "/more" ? "" : "<!doctype html><meta charset=utf-8><style>li{height:90px}</style>";
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(style + text)}\r\nConnection: close\r\n\r\n{style}{text}"));
            }
            catch (IOException) { }
        }

        public ValueTask DisposeAsync()
        {
            System.Environment.SetEnvironmentVariable("HTTP_PROXY", _before);
            _listener.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>What needs a server: pages that are documents of their own, rows that are long on their way, and a person who is asked.</summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task Of_a_site(string name)
    {
        await using var site = new Site();
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Only("list.example"));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var wrong = new ConcurrentQueue<string>();
        var asked = 0;
        Func<bool, int, Func<BrowserSending, CancellationToken, Task<SendingAnswer>>> says = (yes, wait) => async (_, stop) => { Interlocked.Increment(ref asked); await Task.Delay(wait, stop); return new(yes, yes ? null : "Not that."); };
        var all = new (string Path, string More, string Rows, ActOptions Options)[]
        {
            ("/pages", "," + Next, "confirmed nothing_more 40/40: Row 1-40", new()),
            ("/pages", "," + Next + ",\"limit\":25", "confirmed limit 25/40: Row 1-25", new()),
            ("/again", "," + Next, "confirmed nothing_more 30: Row 1-30", new()),
            ("/late", "," + Next, "confirmed nothing_more 30: Row 1-30", new()),
            ("/broken", "," + Next, "partial not_found refused 20: Row 1-20", new()),
            ("/advert", "," + Next, "confirmed nothing_more 30: Row 1-30", new()),
            ("/slow", "", "confirmed nothing_more 40: Row 1-40", new()),
            ("/asks", "", "confirmed nothing_more 40: Row 1-40", new() { Ask = says(true, 4000 * Slow), Collects = TimeSpan.FromSeconds(9 * Slow) }),
            ("/asks", "", "partial policy_denied refused 10: Row 1-10", new() { Ask = says(false, 200) }),
            ("/pages", "," + Next, "partial wait_timeout time *", new() { Collects = TimeSpan.Zero }),
            ("/leaves", ",\"limit\":100", "partial not_found|stale_element refused 30: Row 1-30", new()),
            ("/slow", "", "partial user_message refused *", new() { PersonWaits = new Waiting(600).So }),
        };
        await Parallel.ForEachAsync(all, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (c, stop) =>
        {
            await using var conversation = await hub.OpenConversationAsync(stop);
            var opened = await new BrowserActor(conversation, new()).RunAsync(ContractTests.Steps($$"""{"step":"navigate","to":"http://list.example{{c.Path}}"}"""), stop);
            await Task.Delay(300, stop);
            var clock = Stopwatch.StartNew();
            var result = await new BrowserActor(conversation, c.Options).RunAsync(ContractTests.Steps($$"""{"step":"collect","on":{"text":"costs 9 francs"}{{c.More}}}"""), stop);
            var got = Short(result.Steps[0]);
            output.WriteLine($"{c.Path} {c.More}: {got} ({clock.ElapsedMilliseconds} ms) {result.Steps[0].Error?.Message} {string.Join(' ', result.Notes?.Select(static n => $"[{n.Kind}: {n.Text}]") ?? [])}");
            var fits = c.Rows.Contains('*') ? got.StartsWith(c.Rows[..c.Rows.IndexOf('*')], StringComparison.Ordinal) : got == c.Rows || got == c.Rows.Replace("not_found|", "") || got == c.Rows.Replace("|stale_element", "");
            // Only what is on the page that is there has a ref.
            if (c.Path == "/pages" && result.Steps[0].Error is null) fits &= result.Steps[0].Collected!.All is var rows && rows[0].On is null && rows[20].On is not null == rows.Count < 30 && result.Steps[0].On!.Ref != "b1";
            if (!fits) wrong.Enqueue($"\n== {c.Path} {c.More}: {got}\n   wanted {c.Rows}\n   {JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult)}");
        });
        string.Concat(wrong).Should().BeEmpty();
        asked.Should().Be(2, "the same is asked about once in a step");
    }

    /// <summary>A person who writes something after a while. It counts from when it is first asked.</summary>
    private sealed class Waiting(int ms)
    {
        private long _since;
        public bool So() => System.Environment.TickCount64 - (_since = _since == 0 ? System.Environment.TickCount64 : _since) > ms;
    }

    internal static string Short(StepAnswer step)
    {
        var head = step.Effect + (step.Error is { } e ? " " + e.Code : "");
        if (step.Got is not { } got) return head;
        List<string> parts = [];
        foreach (var row in step.Collected!.All)
        {
            var text = row.Cells[0];
            if (text.StartsWith("Row ", StringComparison.Ordinal)) text = text.Split(' ', '|') is [var a, var b, ..] ? $"{a} {b}" : text;
            if (parts.Count > 0 && text.Split(' ') is [var word, var now] && parts[^1].Split(' ') is [var same, var range] && word == same && int.TryParse(now, out var n) && int.TryParse(range.Split('-')[^1], out var last) && n == last + 1) parts[^1] = $"{word} {range.Split('-')[0]}-{n}";
            else parts.Add(text);
        }
        return $"{head} {got.GetProperty("ended").GetString()} {got.GetProperty("found").GetInt32()}{(step.Total is { } total ? $"/{total}" : "")}: {string.Join(", ", parts)}{(got.GetProperty("rows").GetArrayLength() is var shown && shown < step.Collected.All.Count ? $", {shown} shown" : "")}";
    }
}
