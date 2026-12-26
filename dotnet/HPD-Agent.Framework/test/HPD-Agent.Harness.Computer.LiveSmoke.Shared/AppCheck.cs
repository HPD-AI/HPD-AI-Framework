using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// One app's window used through the tools' own code, as an agent would. The app has a status line ("Said: ...") that says
/// what reached it, so a check rests on the app's own word. Collects every failure, not only the first.
/// </summary>
internal sealed class AppCheck(string kind, ComputerDesk desk, string window)
{
    private readonly List<string> _failures = [];

    public ComputerDesk Desk => desk;

    public string? Failed => _failures.Count == 0 ? null : $"{kind}: {string.Join("; ", _failures)}";

    /// <summary>Waits for a window whose title holds <paramref name="title"/>. Null when none appears within a minute: a browser's first start on a busy machine is slow.</summary>
    public static async Task<AppCheck?> OpenAsync(string kind, IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, ICaptureBackend? capture, string title)
    {
        var desk = new ComputerDesk(a11y, input, windows, TimeSpan.FromSeconds(15), InputRouteCatalog.Allowed("headed"), capture);
        ObserveResult? seen = null;
        for (var i = 0; i < 240; i++, await Task.Delay(250))
            if ((seen = await desk.ObserveAsync(new ObserveWindows())).Windows?.FirstOrDefault(x => x.Title?.Contains(title, StringComparison.Ordinal) == true)?.Ref is { } w)
                return new AppCheck(kind, desk, w);
        Console.WriteLine($"  {kind}: no window \"{title}\"; listed: {string.Join(", ", seen?.Windows?.Select(w => $"\"{w.Title}\" ({w.ProcessId})") ?? [])}; {string.Join("; ", seen?.Issues ?? [])} {seen?.Error?.Message}");
        return null;
    }

    public void Check(bool ok, string what, string detail)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {kind}: {what}{(ok ? "" : $"  [{detail}]")}");
        if (!ok) _failures.Add(what);
    }

    public static ActQuery Find(string role, string name) => new() { Role = role, Name = name };

    public static string Show(ActResult r) =>
        string.Join("; ", r.Steps.Select(s => $"{s.Step} {s.Effect}/{s.Delivery} via {s.Route} {s.Error?.Code} {s.Error?.Message}{s.Warning} {string.Join(", ", (s.Evidence ?? []).Select(e => e.Detail))}")) + r.Error?.Message;

    public Task<ActResult> Act(params ActStep[] steps) => desk.ActAsync(new ActRequest { Window = window, Steps = steps });

    public async Task<ElementView?> OneAsync(string? role, string? name = null, string? text = null) =>
        (await desk.ObserveAsync(new ObserveFind(window, Role: role, Name: name, Text: text))).Matches?.FirstOrDefault();

    /// <summary>Alphabets a US keyboard layout does not have, with more characters than a keyboard has spare keys, even with two on each.</summary>
    public static readonly string OtherAlphabets = ("\u0421\u044a\u0435\u0448\u044c \u0435\u0449\u0451 \u044d\u0442\u0438\u0445 \u043c\u044f\u0433\u043a\u0438\u0445 \u0444\u0440\u0430\u043d\u0446\u0443\u0437\u0441\u043a\u0438\u0445 \u0431\u0443\u043b\u043e\u043a, \u0434\u0430 \u0432\u044b\u043f\u0435\u0439 \u0447\u0430\u044e. " + "\u0421\u044a\u0435\u0448\u044c \u0435\u0449\u0451 \u044d\u0442\u0438\u0445 \u043c\u044f\u0433\u043a\u0438\u0445 \u0444\u0440\u0430\u043d\u0446\u0443\u0437\u0441\u043a\u0438\u0445 \u0431\u0443\u043b\u043e\u043a, \u0434\u0430 \u0432\u044b\u043f\u0435\u0439 \u0447\u0430\u044e. ".ToUpperInvariant() + string.Concat(Enumerable.Range(0, 90).Select(i => (char)(0x4e00 + i * 7)))).Trim();

    public async Task<string> OutlineAsync() => (await desk.ObserveAsync(new ObserveTree(window))) is var r ? r.Tree?.Outline ?? r.Error?.Message ?? "" : "";

    public async Task<string> SaidAsync()
    {
        await Task.Delay(250);
        return (await desk.ObserveAsync(new ObserveFind(window, Text: "Said: "))).Matches?.Select(m => m.Name ?? m.Value)
            .FirstOrDefault(n => n?.StartsWith("Said: ", StringComparison.Ordinal) == true)?["Said: ".Length..] ?? "";
    }

    /// <summary>The steps run, and the app says <paramref name="said"/>.</summary>
    public async Task UseAsync(string what, string said, params ActStep[] steps)
    {
        var r = await Act(steps);
        var now = await SaidAsync();
        Check(r.Ok && now == said, what, $"\"{now}\", not \"{said}\"; {Show(r)}");
    }

    /// <summary>The step runs and its effect is confirmed by reading it back.</summary>
    public async Task ConfirmAsync(string what, ActStep step)
    {
        var r = await Act(step);
        var ok = r.Ok && r.Steps[0].Effect == "confirmed";
        var target = r.Steps.FirstOrDefault()?.Target;
        // Whether it came late or never came.
        async Task<string> StatesAsync() => target is null ? "" : (await desk.ObserveAsync(new ObserveRead([target], ["states"]))).Read?.FirstOrDefault()?.Values?.GetValueOrDefault("states") ?? "none";
        var after = "";
        if (!ok)
        {
            after = $"; states now: {await StatesAsync()}";
            await Task.Delay(3000);
            after += $"; 3 s later: {await StatesAsync()}";
        }
        Check(ok, what, Show(r) + after);
    }

    /// <summary>The step runs, is confirmed, and the app's word changes to one that starts with <paramref name="said"/>.</summary>
    public async Task MoveAsync(string what, string said, ActStep step)
    {
        var before = await SaidAsync();
        var r = await Act(step);
        var after = await SaidAsync();
        Check(r.Ok && r.Steps[0].Effect == "confirmed" && after != before && after.StartsWith(said, StringComparison.Ordinal), what, $"{before} -> {after}; {Show(r)}");
    }
}
