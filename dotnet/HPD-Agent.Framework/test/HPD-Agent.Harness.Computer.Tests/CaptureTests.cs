using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The OS-independent capture pipeline: PNG, scaling, black frames, stillness and the coordinate ledger.</summary>
public class CaptureTests
{
    private static RawFrame Solid(int w, int h, byte b, byte g, byte r)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255; }
        return new RawFrame(w, h, px);
    }

    [Fact]
    public void Png_round_trips_through_the_decoder()
    {
        var f = Solid(5, 3, 10, 20, 30);
        f.Bgra[(1 * 5 + 2) * 4 + 2] = 200; // one red pixel
        var back = CaptureCore.DecodePng(CaptureCore.Png(f));
        back.IsKnown.Should().BeTrue(back.ToString());
        back.Value!.Width.Should().Be(5);
        back.Value.Bgra.Should().Equal(f.Bgra);
    }

    [Fact]
    public void A_large_frame_fits_the_model_image_and_a_small_one_is_never_enlarged()
    {
        var big = CaptureCore.FitModel(Solid(2732, 1536, 1, 2, 3));
        big.Width.Should().Be(1366);
        big.Height.Should().Be(768);
        CaptureCore.FitModel(Solid(300, 200, 1, 2, 3)).Width.Should().Be(300);
    }

    [Fact]
    public void A_black_frame_is_a_failure()
    {
        CaptureCore.IsBlack(Solid(64, 64, 2, 3, 1)).Should().BeTrue();
        CaptureCore.IsBlack(Solid(64, 64, 200, 200, 200)).Should().BeFalse();
        var ledger = new CaptureLedger();
        CaptureCore.Finish(ledger, (Solid(64, 64, 0, 0, 0), true), new Rect(0, 0, 64, 64), null).Refusal.Should().Be(RefusalCode.CaptureBlank);
    }

    [Fact]
    public void Points_map_by_the_spec_formula_and_outside_points_are_refused()
    {
        var ledger = new CaptureLedger();
        var id = ledger.Register(100, 50, new Rect(1000, 500, 200, 100), null); // a 2x capture
        var p = ledger.Map(new ScreenPoint(0, 0, id));
        p.Value.Should().Be((1000.5, 500.5));
        ledger.Map(new ScreenPoint(99, 49, id)).Value.Should().Be((1198.5, 598.5));
        ledger.Map(new ScreenPoint(100, 0, id)).IsAbsent.Should().BeTrue();
        ledger.Map(new ScreenPoint(1, 1, "cap-404")).Reason.Should().Contain("unknown here");
    }

    [Fact]
    public void Two_ledgers_never_mint_the_same_id_and_an_unknown_id_is_capture_expired()
    {
        // A helper that restarts starts a fresh ledger: its ids must not collide with ids the model still holds.
        var before = new CaptureLedger();
        var after = new CaptureLedger();
        var old = before.Register(10, 10, new Rect(0, 0, 10, 10), null);
        var fresh = after.Register(10, 10, new Rect(50, 50, 10, 10), null);
        before.Generation.Should().NotBe(after.Generation);
        old.Should().NotBe(fresh).And.StartWith($"cap-{before.Generation}-");
        after.TryGet(old, out _, out _, out _, out _).Should().BeFalse();
        PointerPlan.Map(after, [new ScreenPoint(1, 1, old)], "r", _ => null).Refusal!.Refusal.Should().Be(RefusalCode.CaptureExpired);
    }

    [Fact]
    public void Old_captures_expire()
    {
        var ledger = new CaptureLedger { Capacity = 2 };
        var first = ledger.Register(10, 10, new Rect(0, 0, 10, 10), null);
        ledger.Register(10, 10, new Rect(0, 0, 10, 10), null);
        ledger.Register(10, 10, new Rect(0, 0, 10, 10), null);
        ledger.Map(new ScreenPoint(1, 1, first)).IsAbsent.Should().BeTrue();
    }

    [Fact]
    public async Task A_still_image_settles_and_a_changing_one_does_not()
    {
        var still = await CaptureCore.SettleAsync(() => Evidence<RawFrame>.Known(Solid(8, 8, 9, 9, 9)), TimeSpan.FromSeconds(2), Deadline.After(TimeSpan.FromSeconds(5)), default);
        still.Value.Quiescent.Should().BeTrue();
        byte n = 0;
        var moving = await CaptureCore.SettleAsync(() => Evidence<RawFrame>.Known(Solid(8, 8, n++, 9, 9)), TimeSpan.FromMilliseconds(500), Deadline.After(TimeSpan.FromSeconds(5)), default);
        moving.Value.Quiescent.Should().BeFalse();
        var one = Solid(8, 8, 0, 9, 9); // a backend fills one buffer again for every sample
        var refilled = await CaptureCore.SettleAsync(() => { one.Bgra[0]++; return Evidence<RawFrame>.Known(one); }, TimeSpan.FromMilliseconds(500), Deadline.After(TimeSpan.FromSeconds(5)), default);
        refilled.Value.Quiescent.Should().BeFalse();
    }

    [Fact]
    public async Task A_frame_proven_still_is_taken_at_once_and_one_that_becomes_still_as_soon_as_it_is()
    {
        async Task<(int Grabs, bool Quiescent)> TakeAsync(TimeSpan settle, params bool[] still)
        {
            var (grabs, asked) = (0, 0);
            var shot = await CaptureCore.SettleAsync(() => { grabs++; return Evidence<RawFrame>.Known(Solid(8, 8, 9, 9, 9)); }, settle, Deadline.After(TimeSpan.FromSeconds(5)), () => still[Math.Min(asked++, still.Length - 1)], default);
            return (grabs, shot.Value.Quiescent);
        }

        (await TakeAsync(TimeSpan.FromSeconds(1), true)).Should().Be((1, true));
        (await TakeAsync(TimeSpan.FromSeconds(1), false, true)).Should().Be((2, true));
        (await TakeAsync(TimeSpan.Zero, true)).Should().Be((1, false), "stillness was not asked for");
    }

    [Fact]
    public void An_area_is_still_when_nothing_was_drawn_in_it_for_long_enough()
    {
        var drawn = new Linux.DrawnAreas(TimeSpan.FromMilliseconds(300));
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        long At(int ms) => start + ms * System.Diagnostics.Stopwatch.Frequency / 1000;
        var window = new Rect(100, 100, 50, 50);

        drawn.Still(window, At(100)).Should().BeFalse("what came before the listening began is not known");
        drawn.Add(new Rect(0, 0, 100, 500), At(1000)); // beside it, up to its edge
        drawn.Still(window, At(1001)).Should().BeTrue();
        drawn.Add(new Rect(149, 149, 1, 1), At(1100));
        drawn.Still(window, At(1300)).Should().BeFalse();
        drawn.Still(window, At(1401)).Should().BeTrue();
        for (var i = 0; i <= Linux.DrawnAreas.Kept; i++) drawn.Add(new Rect(0, 0, 1, 1), At(2000));
        drawn.Still(window, At(2100)).Should().BeFalse("more was drawn than is kept");
        drawn.Still(window, At(2301)).Should().BeTrue();
    }

    /// <summary>Scaling works inside the frame's own buffer, so every size is checked against the plain mean of each block.</summary>
    [Theory]
    [InlineData(1280, 1024, 960, 768), InlineData(97, 61, 96, 60), InlineData(50, 40, 7, 3), InlineData(33, 9, 33, 4), InlineData(5, 5, 1, 1)]
    public void Scaling_gives_the_mean_of_each_block(int width, int height, int w, int h)
    {
        var px = new byte[width * height * 4];
        new Random(3).NextBytes(px);
        var expected = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < 4; c++)
                {
                    int sum = 0, n = 0;
                    for (var sy = y * height / h; sy < Math.Max(y * height / h + 1, (y + 1) * height / h); sy++)
                        for (var sx = x * width / w; sx < Math.Max(x * width / w + 1, (x + 1) * width / w); sx++, n++) sum += px[(sy * width + sx) * 4 + c];
                    expected[(y * w + x) * 4 + c] = (byte)(sum / n);
                }
        var scaled = CaptureCore.Resize(new RawFrame(width, height, px), w, h);
        (scaled.Width, scaled.Height).Should().Be((w, h));
        scaled.Bgra.AsSpan(0, expected.Length).SequenceEqual(expected).Should().BeTrue();
    }

    [Theory]
    [InlineData(20, 1, 300)] // a caret that fades: still is never reached, and no longer waited for
    [InlineData(20, 100, 1500)] // two places far apart are no caret
    public async Task A_picture_where_only_a_caret_changes_is_taken_soon_and_is_not_called_still(int height, int apart, int atLeast)
    {
        byte n = 0;
        var started = DateTime.UtcNow;
        var shot = await CaptureCore.SettleAsync(() =>
        {
            var frame = Solid(200, 200, 9, 9, 9);
            for (var y = 0; y < height; y++) frame.Bgra[((y + 50) * 200 + (n % 2 == 0 ? 50 : 50 + apart)) * 4] = n;
            n++;
            return Evidence<RawFrame>.Known(frame);
        }, TimeSpan.FromMilliseconds(1500), Deadline.After(TimeSpan.FromSeconds(5)), default);
        shot.Value.Quiescent.Should().BeFalse();
        var took = (DateTime.UtcNow - started).TotalMilliseconds;
        took.Should().BeInRange(atLeast, atLeast + 1100);
    }

    [Fact]
    public async Task A_change_in_one_spot_that_ends_is_waited_out()
    {
        var n = 0;
        var shot = await CaptureCore.SettleAsync(() =>
        {
            var frame = Solid(100, 100, 9, 9, 9);
            frame.Bgra[0] = (byte)(n++ >= 2 ? 1 : 9);
            return Evidence<RawFrame>.Known(frame);
        }, TimeSpan.FromSeconds(2), Deadline.After(TimeSpan.FromSeconds(5)), default);
        shot.Value.Quiescent.Should().BeTrue();
        shot.Value.Frame.Bgra[0].Should().Be(1);
    }

    [Fact]
    public void The_changed_box_holds_every_tile_with_a_pixel_that_differs()
    {
        var (a, b) = (Solid(101, 70, 1, 2, 3), Solid(101, 70, 1, 2, 3));
        b.Changed(b.Marks(), a.Marks()).Should().BeNull();
        b.Bgra[(33 * 101 + 100) * 4] = 9; // the last, single pixel of a row
        b.Changed(b.Marks(), a.Marks()).Should().Be((3, 1, 4, 2));
        b.Bgra[(69 * 101 + 31) * 4 + 1] = 9;
        b.Changed(b.Marks(), a.Marks()).Should().Be((0, 1, 4, 3));
    }
}

/// <summary>Pointer planning: mapping through the ledger, the layout check, drag interpolation.</summary>
public class PointerPlanTests
{
    [Fact]
    public void A_moved_window_is_layout_changed_and_nothing_is_mapped()
    {
        var ledger = new CaptureLedger();
        var w = new WindowId("w");
        var id = ledger.Register(100, 100, new Rect(10, 10, 100, 100), w);
        var ok = PointerPlan.Map(ledger, [new ScreenPoint(50, 50, id)], "r", _ => new Rect(10, 10, 100, 100));
        ok.Points.Should().ContainSingle().Which.Should().Be((60.0, 60.0));
        var moved = PointerPlan.Map(ledger, [new ScreenPoint(50, 50, id)], "r", _ => new Rect(40, 10, 100, 100));
        moved.Refusal!.Refusal.Should().Be(RefusalCode.LayoutChanged);
        var mixed = PointerPlan.Map(ledger, [new ScreenPoint(1, 1, id), new ScreenPoint(1, 1, "cap-x")], "r", _ => null);
        mixed.Refusal!.Refusal.Should().Be(RefusalCode.LayoutChanged);
    }

    [Fact]
    public void A_drag_is_interpolated_one_step_per_16_ms_and_ends_on_the_target()
    {
        var path = PointerPlan.Interpolate([(0, 0), (100, 0), (100, 100)], TimeSpan.FromMilliseconds(320), out var step);
        path.Should().HaveCount(21);
        path[^1].Should().Be((100.0, 100.0));
        path[10].Should().Be((100.0, 0.0));
        step.Should().Be(TimeSpan.FromMilliseconds(16));
    }
}
