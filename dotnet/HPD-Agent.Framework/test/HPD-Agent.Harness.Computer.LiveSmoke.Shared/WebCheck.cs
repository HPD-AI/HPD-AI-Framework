using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// A web page in a real browser through the tools' own code: every control is used the way an agent would, and the page's
/// own status line says whether it arrived. Lists every failure, not only the first; null when it all holds.
/// </summary>
internal static class WebCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, ICaptureBackend? capture, string browser, string page)
    {
        var profile = Directory.CreateTempSubdirectory("hpd-web-").FullName;
        var firefox = Path.GetFileName(browser).Contains("firefox", StringComparison.OrdinalIgnoreCase);
        // The basic password store: else the desktop's keyring asks for a password in a dialog that takes the keyboard.
        string[] arguments = firefox
            ? ["--no-remote", "--profile", profile, new Uri(page).AbsoluteUri]
            : [$"--user-data-dir={profile}", "--no-first-run", "--no-default-browser-check", "--password-store=basic", "--use-mock-keychain", new Uri(page).AbsoluteUri];
        // Safari takes a page only through the system's opener.
        var safari = Path.GetFileName(browser) == "Safari";
        using var process = Process.Start(new ProcessStartInfo(safari ? "/usr/bin/open" : browser, safari ? ["-a", "Safari", page] : arguments) { RedirectStandardError = true })!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        try
        {
            if (await AppCheck.OpenAsync("web", a11y, input, windows, capture, "Web fixture") is not { } app) return "web: the browser window did not appear";

            // The first look must hold the page: a browser builds its tree only once someone asks.
            // A page still loading says busy; what it shows until then is not its content.
            var first = await app.OutlineAsync();
            for (var i = 0; i < 40 && first.Contains("[busy", StringComparison.Ordinal); i++, await Task.Delay(250)) first = await app.OutlineAsync();
            // Safari's page comes from its own process, with nothing that says it is on its way: looked for again, and the wait is told.
            var clock = Stopwatch.StartNew();
            for (; safari && clock.Elapsed.TotalSeconds < 15 && !first.Contains("Include drafts", StringComparison.Ordinal); await Task.Delay(250)) first = await app.OutlineAsync();
            if (safari) Console.WriteLine($"  (the page was there after {clock.ElapsedMilliseconds} ms)");
            app.Check(first.Contains("Include drafts", StringComparison.Ordinal), "the first look at the window holds the page", first);
            for (var i = 0; i < 20 && await app.OneAsync("checkbox", "Include drafts") is null; i++) await Task.Delay(250);

            app.Check(await app.OneAsync("button", "Save") is not null, "a button is a button", (await app.OneAsync(null, "Save"))?.Role ?? "none");
            app.Check(await app.OneAsync("link", "Go there") is not null, "a link is a link", "none");
            await app.UseAsync("pressing a button", "saved", new ActPress { Find = AppCheck.Find("button", "Save") });
            var off = await app.Act(new ActPress { Find = AppCheck.Find("button", "Unavailable") });
            app.Check(off.Steps.FirstOrDefault()?.Error?.Code == "element_disabled", "a disabled button is refused", AppCheck.Show(off));
            await app.UseAsync("checking a checkbox", "drafts true", new ActCheck { Find = AppCheck.Find("checkbox", "Include drafts") });
            await app.UseAsync("unchecking a checkbox", "alerts false", new ActUncheck { Find = AppCheck.Find("checkbox", "Send alerts") });
            await app.UseAsync("toggling a checkbox", "drafts false", new ActToggle { Find = AppCheck.Find("checkbox", "Include drafts") });
            await app.UseAsync("pressing a checkbox", "drafts true", new ActPress { Find = AppCheck.Find("checkbox", "Include drafts") });
            await app.UseAsync("choosing a radio button", "size Large", new ActCheck { Find = AppCheck.Find("radio", "Large") });
            await app.UseAsync("switching a tab", "tab Week", new ActSelect { Find = AppCheck.Find("tab", "Week") });
            await app.ConfirmAsync("opening a dropdown", new ActExpand { Find = AppCheck.Find("combobox", "Region") });
            await app.ConfirmAsync("closing a dropdown", new ActCollapse { Find = AppCheck.Find("combobox", "Region") });
            // Windows calls a dropdown's options options, and a button that opens something a menu button.
            var (option, disclosure) = OperatingSystem.IsWindows() ? ("option", "menubutton") : ("menuitem", "button");
            // On macOS and Windows the options exist only while the dropdown is open.
            ActStep choose = new ActSelect { Find = AppCheck.Find(option, "West") };
            await app.UseAsync("choosing a dropdown's option", "region West", OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? [new ActExpand { Find = AppCheck.Find("combobox", "Region") }, choose] : [choose]);
            await app.UseAsync("pressing an option of an open dropdown", "region South", new ActExpand { Find = AppCheck.Find("combobox", "Region") }, new ActPress { Find = AppCheck.Find(option, "South") });
            app.Check(await app.OneAsync("combobox", "Region") is { } box && !box.States.Contains("expanded"), "the dropdown is closed again", string.Join(", ", (await app.OneAsync("combobox", "Region"))?.States ?? ["not found"]));
            app.Check((await app.OneAsync("combobox", "Region"))?.Value == "South", "a dropdown's value is its chosen option", (await app.OneAsync("combobox", "Region"))?.Value ?? "none");
            await app.UseAsync("choosing an option by its name", "region North", new ActSelect { Find = AppCheck.Find("combobox", "Region"), Option = "North" });
            var none = await app.Act(new ActSelect { Find = AppCheck.Find("combobox", "Region"), Option = "Nowhere" });
            app.Check(none.Steps.FirstOrDefault()?.Error is { Code: "option_not_found" } e && e.Message.Contains("South", StringComparison.Ordinal), "an option that is not there is refused with the names", AppCheck.Show(none));
            await app.UseAsync("choosing in a dropdown the page draws itself", "country Norway", new ActSelect { Find = new ActQuery { Name = "Country" }, Option = "Norway" });
            await app.UseAsync("setting a date", "delivery 2027-03-14", new ActSetValue { Find = AppCheck.Find("textbox", "Delivery"), Value = "2027-03-14" });
            // A time field is a field in one browser and a group in another.
            var alarm = await app.OneAsync("textbox", "Alarm") is null ? "group" : "textbox";
            await app.UseAsync("setting a time", "alarm 14:05", new ActSetValue { Find = AppCheck.Find(alarm, "Alarm"), Value = "14:05" });
            await app.UseAsync("typing into a field", "city Oslo", new ActType { Find = AppCheck.Find("textbox", "City"), Text = "Oslo" }, new ActKeys { Keys = "tab" });
            // Chrome lets nobody set a field through accessibility on Linux: the refusal has to name the way that works.
            var set = await app.Act(new ActSetValue { Find = AppCheck.Find("textbox", "City"), Value = "Rome" });
            app.Check(set.Ok || set.Steps.FirstOrDefault()?.Error?.Message?.Contains("mode replace", StringComparison.Ordinal) == true, "a field that cannot be set says to type instead", AppCheck.Show(set));
            await app.UseAsync("replacing a field's text by typing", "city Rome", new ActType { Find = AppCheck.Find("textbox", "City"), Text = "Rome", Mode = "replace" }, new ActKeys { Keys = "tab" });
            await app.UseAsync("typing another alphabet", "city " + AppCheck.OtherAlphabets, new ActType { Find = AppCheck.Find("textbox", "City"), Text = AppCheck.OtherAlphabets, Mode = "replace" }, new ActKeys { Keys = "tab" });
            var more = await app.Act(new ActExpand { Find = AppCheck.Find(disclosure, "More") });
            app.Check(more.Ok && await app.OneAsync(null, text: "Hidden words") is not null, "opening a disclosure", AppCheck.Show(more));

            await app.MoveAsync("scrolling a region down", "log at ", new ActScroll { Find = new ActQuery { Name = "Log" }, Direction = "down" });
            // At the top the first row is wholly in view; the list's border may leave one pixel to go.
            var up = await app.Act(new ActScroll { Find = new ActQuery { Name = "Log" }, Direction = "up", Amount = 5 });
            var top = await app.SaidAsync();
            app.Check(up.Ok && (top is "log at 0" or "log at 1"), "scrolling a region back up", $"{top}; {AppCheck.Show(up)}");
            await app.UseAsync("scrolling to a button far below and pressing it", "end", new ActScrollIntoView { Find = AppCheck.Find("button", "At the end") }, new ActPress { Find = AppCheck.Find("button", "At the end") });
            // A browser's own field, beside the page: a key that ends the edit there could open a suggestion.
            if (!safari)
            {
                var bar = await app.Act(new ActSetValue { Find = firefox ? AppCheck.Find("combobox", "Search with Google or enter address") : AppCheck.Find("textbox", "Address and search bar"), Value = "hpd" });
                Console.WriteLine($"  (address bar: {AppCheck.Show(bar)} {bar.Steps.FirstOrDefault()?.Route} {bar.Steps.FirstOrDefault()?.Committed})");
                app.Check(bar.Steps.FirstOrDefault() is { } step && step.Route?.Contains("+commit", StringComparison.Ordinal) != true && step.Committed is (null or "unproven"), "no key ends an edit in the address bar", AppCheck.Show(bar));
            }
            if (app.Failed is not null) { Console.WriteLine(await app.OutlineAsync()); await NativeAsync(a11y); }
            return app.Failed;
        }
        finally
        {
            if (safari) foreach (var own in Process.GetProcessesByName("Safari")) own.Kill();
            try { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } catch (InvalidOperationException) { }
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>What a failure needs besides the outline: the browser's own names for the fields, and what a scroll's read-back said.</summary>
    private static async Task NativeAsync(IAccessibilityBackend a11y)
    {
        var d = Deadline.After(TimeSpan.FromSeconds(30));
        if ((await a11y.ListWindowsAsync(d)).Windows.FirstOrDefault(w => (w.Title.ValueOr("") ?? "").Contains("Web fixture", StringComparison.Ordinal)) is not { } window) return;
        var nodes = (await a11y.ReadTreeAsync(window.Id, new TreeQuery(), d)).Nodes;
        foreach (var n in nodes.Where(n => n.Name.ValueOr("") is "Delivery" or "Alarm" or "Country" or "Countries" or "Norway"))
            Console.WriteLine($"  native: \"{n.Name.ValueOr("")}\" {n.NativeRole}/{n.NativeSubrole} as {n.Role.Role}, in {(n.Parent is { } p ? nodes.FirstOrDefault(o => o.Index == p)?.NativeRole : null)}");
        if (nodes.FirstOrDefault(n => n.Name.ValueOr("") == "Log") is not { } log) return;
        foreach (var (action, value) in new (AccessibleAction, string?)[] { (AccessibleAction.ScrollIntoView, null), (AccessibleAction.Scroll, "down"), (AccessibleAction.Scroll, "down"), (AccessibleAction.Scroll, "up") })
            if (await a11y.ResolveAsync(log.Identity, d) is { IsKnown: true } live)
            {
                var o = await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(action, value), d);
                Console.WriteLine($"  native: {action} {value}: {o.Effect} via {o.Route}; {string.Join("; ", o.Evidence.Select(e => e.Detail))} {o.Hint}");
            }
    }
}
