using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Pictures of pages with known colours, and steps that point into them.</summary>
public sealed class PictureTests(ITestOutputHelper output)
{
    /// <summary>The points of a PNG as the browsers write them: 8 bits, three or four colours, not interlaced.</summary>
    private sealed class Png
    {
        private readonly byte[] _points;
        private readonly int _each;
        public int Width { get; }
        public int Height { get; }

        public Png(byte[] file)
        {
            (Width, Height) = PageActor.Size(file);
            file[24].Should().Be(8);
            _each = file[25] switch { 2 => 3, 6 => 4, var other => throw new InvalidOperationException($"colour type {other}") };
            using var packed = new MemoryStream();
            for (var i = 8; i < file.Length;)
            {
                var length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(i));
                if (file.AsSpan(i + 4, 4).SequenceEqual("IDAT"u8)) packed.Write(file, i + 8, length);
                i += 12 + length;
            }
            packed.Position = 0;
            using var open = new MemoryStream();
            using (var inflate = new ZLibStream(packed, CompressionMode.Decompress)) inflate.CopyTo(open);
            var (raw, row) = (open.ToArray(), Width * _each);
            _points = new byte[row * Height];
            for (var y = 0; y < Height; y++)
                for (var x = 0; x < row; x++)
                {
                    int a = x >= _each ? _points[y * row + x - _each] : 0, b = y > 0 ? _points[(y - 1) * row + x] : 0, c = x >= _each && y > 0 ? _points[(y - 1) * row + x - _each] : 0;
                    int p = a + b - c, near = Math.Abs(p - a) <= Math.Abs(p - b) && Math.Abs(p - a) <= Math.Abs(p - c) ? a : Math.Abs(p - b) <= Math.Abs(p - c) ? b : c;
                    _points[y * row + x] = (byte)(raw[y * (row + 1) + 1 + x] + raw[y * (row + 1)] switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => near });
                }
        }

        /// <summary>The colour there, by its strongest part.</summary>
        public string At(double x, double y)
        {
            var i = ((int)y * Width + (int)x) * _each;
            var (r, g, b) = (_points[i], _points[i + 1], _points[i + 2]);
            return (r > 150, g > 120, b > 150) switch { (true, false, false) => "red", (false, true, false) => "green", (false, false, true) => "blue", (true, true, true) => "white", var other => $"{r},{g},{b}" };
        }
    }

    private const string Log = "<script>var log=[];const L=x=>log.push(x)</script>";

    private async Task<(Capturing Taken, Png? Picture)> TakeAsync(BrowserConversation conversation, string? on = null, bool whole = false, bool labels = false)
    {
        var taken = await BrowserCapturer.RunAsync(conversation, null, on is null ? null : JsonSerializer.Deserialize(on, BrowserJson.Default.On), whole, labels, 10, default);
        output.WriteLine($"{on} {JsonSerializer.Serialize(taken.Result, BrowserJson.Default.BrowserCaptureResult)} {taken.Image?.Length}");
        return (taken, taken.Image is { } image ? new(image) : null);
    }

    private async Task<BrowserActResult> ActAsync(BrowserConversation conversation, string steps, int? pictures = null)
    {
        var result = await new BrowserActor(conversation, new() { Pictures = pictures }).RunAsync(ContractTests.Steps(steps), default);
        output.WriteLine($"{steps}\n  {JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult)}");
        return result;
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task A_picture_shows_what_was_asked_for(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var tab = conversation.Current = await conversation.OpenTabAsync(PageTests.Address("<!doctype html><title>.</title><style>body{margin:0;background:#fff}div{position:absolute}</style>" + Log
            + "<div id=r role=img aria-label=Red style='left:100px;top:100px;width:200px;height:100px;background:#e00'></div><div id=g role=img aria-label=Green style='left:400px;top:1500px;width:300px;height:200px;background:#0a0'></div>"
            + "<iframe title=Inner style='position:absolute;left:600px;top:100px;width:300px;height:200px;border:10px solid #fff' srcdoc=\"<style>body{margin:0;background:#fff}</style><div role=img aria-label=Blue style='margin:50px;width:100px;height:50px;background:#00e'></div>\"></iframe>"
            + "<button style='position:absolute;left:100px;top:300px;width:100px;height:40px' onclick='L(1)'>Go</button>"));
        await PageTests.UntilAsync(new PageReader(hub, conversation, tab), static v => !v.Loading && v.Title == "." && v.Text.Contains("Blue"));

        // The screen, fitted where the browser can.
        var (screen, shown) = await TakeAsync(conversation);
        var k = shown!.Width / 1280.0;
        (shown.Width, shown.Height).Should().Be(name == "firefox" ? (1280, 800) : (1229, 768));
        (shown.At(200 * k, 150 * k), shown.At(50 * k, 50 * k), shown.At(700 * k, 180 * k)).Should().Be(("red", "white", "blue"));
        (screen.Result.Got!.Capture, screen.Result.Got.Quiescent).Should().Be(("cap-1", true));
        // The same once more is not sent.
        var (again, none) = await TakeAsync(conversation);
        none.Should().BeNull();
        (again.Result.Got!.Capture, again.Result.Notes![0].Kind).Should().Be(("cap-1", "repeated"));

        // One thing: in sight, far below, and in a frame. The page stays where it is.
        foreach (var (what, size, colour) in new[] { ("Red", (200, 100), "red"), ("Green", (300, 200), "green"), ("Blue", (100, 50), "blue") })
        {
            var (_, one) = await TakeAsync(conversation, $$"""{"role":"image","name":"{{what}}"}""");
            (one!.Width, one.Height).Should().Be(size);
            (one.At(3, 3), one.At(size.Item1 - 4, size.Item2 - 4)).Should().Be((colour, colour));
        }
        (await ActTests.ValueAsync(hub, conversation, tab, "String(scrollY)")).Should().Be("0");

        // A part of the first one, larger.
        var (_, part) = await TakeAsync(conversation, $$"""{"capture":"cap-1","x":{{90 * k:0}},"y":{{90 * k:0}},"width":{{40 * k:0}},"height":{{30 * k:0}}}""");
        part!.Width.Should().BeInRange(name == "firefox" ? 40 : 155, name == "firefox" ? 40 : 161, "four times as large where the browser can");
        (part.At(2, 2), part.At(part.Width - 3, part.Height - 3)).Should().Be(("white", "red"));

        // The whole page, as it is short enough.
        var (_, whole) = await TakeAsync(conversation, whole: true);
        var w = whole!.Width / 1280.0;
        (whole.At(200 * w, 150 * w), whole.At(500 * w, 1600 * w)).Should().Be(("red", "green"));
        await ActTests.ValueAsync(hub, conversation, tab, "document.body.style.height='9000px'");
        var (far, _) = await TakeAsync(conversation, whole: true);
        far.Result.Error!.Code.Should().Be("page_too_long");

        // With what is in it, each with a place that can be used as it is.
        var (labelled, _) = await TakeAsync(conversation, """{"role":"button","name":"Go"}""", labels: true);
        var go = labelled.Result.Got!.Labels.Should().ContainSingle().Which;
        (go.Name, go.X, go.Y).Should().Be(("Go", 50, 20));
        var pressed = await ActAsync(conversation, $$"""{"step":"click","on":{{JsonSerializer.Serialize(go, BrowserJson.Default.On)}}}""");
        pressed.Steps[0].On!.Name.Should().Be("Go");
        (await ActTests.ValueAsync(hub, conversation, tab, "log.join()")).Should().Be("1");
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task A_step_points_into_a_picture(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var tab = conversation.Current = await conversation.OpenTabAsync(PageTests.Address("<!doctype html><title>.</title><style>body{margin:0;height:3000px}</style>" + Log
            + "<canvas id=c width=600 height=400 style='display:block'></canvas><button id=b style='position:absolute;left:700px;top:100px;width:100px;height:50px' onclick='L(this.textContent)'>Keep</button>"
            + "<script>const x=c.getContext('2d');x.fillStyle='#e00';x.fillRect(200,100,100,100);c.onclick=e=>{L('canvas '+e.offsetX+' '+e.offsetY);x.fillStyle='#00e';x.fillRect(200,100,100,100)};c.onpointerdown=e=>L('down');c.onpointerup=e=>L('up '+e.offsetX)</script>"));
        await PageTests.UntilAsync(new PageReader(hub, conversation, tab), static v => !v.Loading && v.Title == ".");
        Task<string?> LogAsync() => ActTests.ValueAsync(hub, conversation, tab, "log.splice(0).join()");
        string At(string capture, double x, double y, double k) => $$"""{"capture":"{{capture}}","x":{{x * k:0}},"y":{{y * k:0}}}""";

        var (_, first) = await TakeAsync(conversation);
        var k = first!.Width / 1280.0;
        // A drawing has nothing but places. The picture after it shows what came of it.
        var result = await ActAsync(conversation, $$"""{"step":"click","on":{{At("cap-1", 250, 150, k)}}}""", pictures: 10);
        (await LogAsync()).Should().MatchRegex(@"^down,up 2(49|50|51)[.0-9]*,canvas 2(49|50|51) 1(49|50|51)$");
        result.Picture!.Capture.Should().Be("cap-2");
        new Png(result.Taken!.Image!).At(250 * k, 150 * k).Should().Be("blue");

        // Scrolled since: the same place of the page, and not of the screen.
        await ActAsync(conversation, """{"step":"scroll","down":1}""");
        (await ActAsync(conversation, $$"""{"step":"click","on":{{At("cap-1", 250, 150, k)}}}""")).Ok.Should().BeTrue();
        (await LogAsync()).Should().Contain("canvas 2");

        // From one point to another.
        await ActAsync(conversation, $$"""{"step":"drag","on":{{At("cap-1", 50, 50, k)}},"to":{{At("cap-1", 350, 60, k)}}}""");
        (await LogAsync()).Should().MatchRegex("^down,up 3(49|50|51)");

        // What it says is another thing now, and what lies there is another one: neither is pressed.
        await ActTests.ValueAsync(hub, conversation, tab, "b.textContent='Delete'");
        (await ActAsync(conversation, $$"""{"step":"click","on":{{At("cap-1", 750, 125, k)}}}""")).Steps[0].Error!.Code.Should().Be("layout_changed");
        await ActTests.ValueAsync(hub, conversation, tab, "b.textContent='Keep';document.body.insertAdjacentHTML('beforeend','<div style=\"position:fixed;inset:0\" onclick=\"L(9)\">Over</div>')");
        (await ActAsync(conversation, $$"""{"step":"click","on":{{At("cap-1", 750, 125, k)}}}""")).Steps[0].Error!.Code.Should().Be("layout_changed");
        await ActTests.ValueAsync(hub, conversation, tab, "document.body.lastElementChild.remove()");
        (await ActAsync(conversation, $$"""{"step":"click","on":{{At("cap-1", 750, 125, k)}}}""")).Steps[0].On!.Name.Should().Be("Keep");
        (await LogAsync()).Should().Be("Keep");

        (await ActAsync(conversation, """{"step":"click","on":{"capture":"cap-99","x":1,"y":1}}""")).Steps[0].Error!.Code.Should().Be("capture_not_found");
        await ActAsync(conversation, $$"""{"step":"navigate","to":"{{PageTests.Address("<title>Other</title><p>x</p>")}}"}""");
        (await ActAsync(conversation, $$"""{"step":"click","on":{{At("cap-1", 250, 150, k)}}}""")).Steps[0].Error!.Code.Should().Be("layout_changed");
    }

    /// <summary>A tab behind another one is drawn too, and a page that never stands still is not waited for.</summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task A_tab_behind_another_and_a_page_that_moves(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var first = await conversation.OpenTabAsync(PageTests.Address("<!doctype html><title>.</title><body style='margin:0;background:#e00'><p id=p style='position:absolute'>x</p><script>let n=0;setInterval(()=>p.style.left=(n+=7)%600+'px',16)</script>"));
        conversation.Current = first;
        await PageTests.UntilAsync(new PageReader(hub, conversation, first), static v => !v.Loading && v.Title == ".");
        await conversation.OpenTabAsync(PageTests.Address("<title>Front</title><p>x</p>"));
        var (taken, picture) = await TakeAsync(conversation);
        picture!.At(5, 300).Should().Be("red");
        taken.Result.Got!.Quiescent.Should().BeFalse();
    }
}
