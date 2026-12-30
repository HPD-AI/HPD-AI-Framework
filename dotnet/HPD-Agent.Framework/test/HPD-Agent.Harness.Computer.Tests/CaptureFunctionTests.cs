using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// The Capture function (Capture.Proposal.md) over a replayed real tree and a capture backend that runs the real
/// crop, fit, encode and ledger: targets, zoom geometry, refusals as tokens, and the content the model gets.
/// </summary>
public class CaptureFunctionTests
{
    /// <summary>A screen whose window is a gradient (never black), captured 1:1 through <see cref="CaptureCore.Finish"/>.</summary>
    private sealed class FakeScreen(Rect window) : ICaptureBackend
    {
        public Rect Window { get; set; } = window;
        public bool Minimized { get; set; }
        public IReadOnlyList<InputRoute> AvailableRoutes { get; } = [];
        public CaptureLedger Ledger { get; } = new();
        public List<CaptureTarget> Asked { get; } = [];

        public ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken ct = default)
        {
            Asked.Add(target);
            if (Minimized) return new(CaptureShot.Refused(RefusalCode.WindowMinimized));
            var bounds = target.Kind == CaptureTargetKind.Window ? Window : new Rect(0, 0, 1920, 1080);
            var frame = Gradient((int)bounds.Width, (int)bounds.Height);
            return new(CaptureCore.Finish(Ledger, (frame, true), bounds, target.Kind == CaptureTargetKind.Window ? target.Window : null, route: "fake", crop: target.Crop));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static RawFrame Gradient(int w, int h)
        {
            var bgra = new byte[w * h * 4];
            for (var i = 0; i < w * h; i++) { bgra[i * 4] = (byte)(i % 251); bgra[i * 4 + 1] = (byte)(i / w % 253); bgra[i * 4 + 2] = 200; bgra[i * 4 + 3] = 255; }
            return new RawFrame(w, h, bgra);
        }
    }

    private static async Task<(ComputerDesk Desk, FakeScreen Screen, ObservedTree Tree, string Window)> OpenAsync()
    {
        var (header, tree) = TreeCapture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Trees", "atspi-gtk3-fixture.tree.json"));
        var screen = new FakeScreen(tree.Nodes[0].Bounds.Value);
        var desk = new ComputerDesk(new CaptureBackend(tree, header.Platform), capture: screen);
        await desk.ObserveAsync(new ObserveWindows());
        return (desk, screen, tree, desk.WindowRef(tree.Window));
    }

    [Fact]
    public async Task A_window_capture_has_an_id_its_window_ref_and_the_image_as_a_second_content_part()
    {
        var (desk, screen, _, w) = await OpenAsync();
        var r = await desk.CaptureAsync(new CaptureRequest(Window: w));
        r.Ok.Should().BeTrue(r.Error?.Message);
        r.Capture!.Of.Should().Be(new CaptureOf(Window: w));
        r.Capture.Id.Should().StartWith($"cap-{screen.Ledger.Generation}-");
        r.Capture.Parent.Should().BeNull();
        r.Image.Length.Should().BeGreaterThan(0);
        var content = await ComputerToolHarness.ContentAsync(r, d => new ValueTask<AIContent>(d));
        content.Should().HaveCount(2);
        content[0].Should().BeOfType<TextContent>().Which.Text.Should().Contain($"\"id\":\"{r.Capture.Id}\"");
        content[1].Should().BeOfType<DataContent>().Which.MediaType.Should().Be(r.Capture.MediaType);
    }

    [Fact]
    public async Task An_element_capture_is_its_window_cut_to_the_element_live_bounds()
    {
        var (desk, screen, tree, w) = await OpenAsync();
        var find = await desk.ObserveAsync(new ObserveFind(w, Role: "button"));
        var button = find.Matches!.First(m => m.Bounds is { Width: > 0 });
        var r = await desk.CaptureAsync(new CaptureRequest(Element: button.Ref));
        r.Ok.Should().BeTrue(r.Error?.Message);
        r.Capture!.Of.Should().Be(new CaptureOf(Window: w, Element: button.Ref));
        screen.Asked[^1].Crop.Should().NotBeNull();
        var b = button.Bounds!;
        r.Capture.Native.Bounds.Should().Be(new RectView(b.X, b.Y, b.Width, b.Height)); // 1:1 frame, whole-pixel bounds
        (r.Capture.Width, r.Capture.Height).Should().Be(((int)b.Width, (int)b.Height));
    }

    [Fact]
    public async Task A_zoom_is_a_capture_of_its_own_whose_box_maps_onto_the_parent_and_keeps_what_it_shows()
    {
        var (desk, screen, _, w) = await OpenAsync();
        var parent = (await desk.CaptureAsync(new CaptureRequest(Window: w))).Capture!;
        var zoom = await desk.CaptureAsync(new CaptureRequest(Zoom: new CaptureZoom(parent.Id, 10, 20, 110, 70)));
        zoom.Ok.Should().BeTrue(zoom.Error?.Message);
        zoom.Capture!.Parent.Should().Be(parent.Id);
        zoom.Capture.Of.Should().Be(parent.Of);
        zoom.Capture.Id.Should().NotBe(parent.Id);
        // The parent image fits 1366x768, so its pixels are scaled; the zoom's box covers the same native rectangle.
        var p = parent.Native;
        var expect = new RectView(p.Bounds.X + 10 * p.ScaleX, p.Bounds.Y + 20 * p.ScaleY, 100 * p.ScaleX, 50 * p.ScaleY);
        zoom.Capture.Native.Bounds.X.Should().BeApproximately(expect.X, 1);
        zoom.Capture.Native.Bounds.Y.Should().BeApproximately(expect.Y, 1);
        zoom.Capture.Native.Bounds.Width.Should().BeApproximately(expect.Width, 2);
        zoom.Capture.Native.Bounds.Height.Should().BeApproximately(expect.Height, 2);
        // Never enlarged: a zoom's image has the screen's own pixels.
        zoom.Capture.Native.ScaleX.Should().BeApproximately(1, 0.01);
    }

    [Fact]
    public async Task A_zoom_after_the_window_moved_is_layout_changed()
    {
        var (desk, screen, _, w) = await OpenAsync();
        var parent = (await desk.CaptureAsync(new CaptureRequest(Window: w))).Capture!;
        screen.Window = screen.Window with { X = screen.Window.X + 40 };
        var zoom = await desk.CaptureAsync(new CaptureRequest(Zoom: new CaptureZoom(parent.Id, 10, 20, 110, 70)));
        zoom.Error!.Code.Should().Be("layout_changed");
    }

    [Theory]
    [InlineData("cap-000000-1", 0, 0, 50, 50, "capture_expired")]
    [InlineData(null, 0, 0, 4, 50, "invalid_argument")]      // under the minimum side
    [InlineData(null, -1, 0, 50, 50, "invalid_argument")]    // outside the image: never clamped
    public async Task A_bad_zoom_is_refused_with_its_reason(string? id, double x0, double y0, double x1, double y1, string code)
    {
        var (desk, _, _, w) = await OpenAsync();
        var parent = (await desk.CaptureAsync(new CaptureRequest(Window: w))).Capture!;
        var r = await desk.CaptureAsync(new CaptureRequest(Zoom: new CaptureZoom(id ?? parent.Id, x0, y0, x1, y1)));
        r.Ok.Should().BeFalse();
        r.Error!.Code.Should().Be(code);
    }

    [Fact]
    public async Task A_backend_refusal_is_its_token_and_no_image_travels()
    {
        var (desk, screen, _, w) = await OpenAsync();
        screen.Minimized = true;
        var r = await desk.CaptureAsync(new CaptureRequest(Window: w));
        r.Error!.Code.Should().Be("window_minimized");
        r.Error.Message.Should().Be(RefusalInfo.Meaning(RefusalCode.WindowMinimized));
        (await ComputerToolHarness.ContentAsync(r, d => new ValueTask<AIContent>(d))).Should().ContainSingle().Which.Should().BeOfType<TextContent>();
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("w1", null, "primary")]
    public async Task Exactly_one_target_is_given(string? window, string? element, string? display)
    {
        var (desk, _, _, _) = await OpenAsync();
        (await desk.CaptureAsync(new CaptureRequest(window, element, display))).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task Unknown_refs_and_displays_are_refused()
    {
        var (desk, _, _, _) = await OpenAsync();
        (await desk.CaptureAsync(new CaptureRequest(Window: "w99"))).Error!.Code.Should().Be("unknown_ref");
        (await desk.CaptureAsync(new CaptureRequest(Element: "e999"))).Error!.Code.Should().Be("unknown_ref");
        (await desk.CaptureAsync(new CaptureRequest(Display: "second"))).Error!.Code.Should().Be("invalid_argument");
        (await desk.CaptureAsync(new CaptureRequest(Window: "w1", SettleMs: 5000))).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public void A_model_known_to_take_no_images_is_refused_and_an_undescribed_one_is_not()
    {
        ComputerToolHarness.WithoutImages("blind", ["text"])!.Error!.Code.Should().Be("images_unsupported");
        ComputerToolHarness.WithoutImages("sighted", ["text", "image"]).Should().BeNull();
        ComputerToolHarness.WithoutImages("undescribed", null).Should().BeNull();
    }

    [Fact]
    public async Task A_display_capture_names_the_display()
    {
        var (desk, _, _, _) = await OpenAsync();
        var r = await desk.CaptureAsync(new CaptureRequest(Display: "primary"));
        r.Capture!.Of.Should().Be(new CaptureOf(Display: "primary"));
        (r.Capture.Width, r.Capture.Height).Should().Be((1365, 768)); // 1920x1080 fits 1366x768 keeping its aspect, never enlarged
    }

    [Fact]
    public void A_crop_snaps_to_whole_pixels_and_is_clipped_to_the_frame()
    {
        var frame = new RawFrame(100, 50, new byte[100 * 50 * 4]);
        var bounds = new Rect(1000, 500, 200, 100); // 2 native units per pixel
        var (f, native) = CaptureCore.Crop(frame, bounds, new Rect(1001, 501, 10, 10))!.Value;
        (f.Width, f.Height).Should().Be((6, 6)); // 0.5..5.5 px snapped outward: 0..6
        native.Should().Be(new Rect(1000, 500, 12, 12));
        CaptureCore.Crop(frame, bounds, new Rect(1190, 590, 100, 100))!.Value.Native.Should().Be(new Rect(1190, 590, 10, 10));
        CaptureCore.Crop(frame, bounds, new Rect(0, 0, 10, 10)).Should().BeNull();
    }
}
