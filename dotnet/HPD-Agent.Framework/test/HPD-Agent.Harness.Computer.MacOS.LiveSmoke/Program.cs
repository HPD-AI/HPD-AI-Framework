using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.MacOS;

// Live smoke test: drives the AppKit fixture (fixtures/ax_fixture.swift) through the AX backend and
// checks observation, canonical mapping, actions with read-back, properties, events and refusals.
// Same control names as the GTK and WinForms fixtures. Needs the Accessibility (TCC) permission.
//   hpd-computer-macos-smoke --fixture <hpd-ax-fixture> [--record dump.json]
if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("macOS is required."); return 2; }
return await Smoke.RunAsync(args);

[SupportedOSPlatform("macos")]
internal static class Smoke
{
    private static readonly List<string> Failures = [];

    private static void Check(bool ok, string what, string? detail = null)
    {
        Console.WriteLine($"{(ok ? "  ok  " : "  FAIL")} {what}{(detail is null ? "" : "  [" + detail + "]")}");
        if (!ok) Failures.Add(what);
    }

    public static async Task<int> RunAsync(string[] args)
    {
        string? fixture = null, record = null;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--fixture": fixture = args[++i]; break;
                case "--record": record = args[++i]; break;
                default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        if (fixture is null) { Console.Error.WriteLine("--fixture is required"); return 2; }

        using var app = Process.Start(new ProcessStartInfo(fixture) { UseShellExecute = false })!;
        try
        {
            await using var backend = AxBackend.Connect();

            WindowInfo? window = null;
            for (var attempt = 0; attempt < 60 && window is null; attempt++)
            {
                var inv = await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)));
                window = inv.Windows.FirstOrDefault(w => w.ProcessId == app.Id);
                if (window is null) await Task.Delay(250);
            }
            Check(window is not null, "fixture window listed by process id");
            if (window is null) return Finish();
            Check(window.Title.Value == "HPD A11y Fixture", "window title", window.Title.ToString());

            // The window can be listed before AppKit has laid out its controls.
            ObservedTree tree;
            var waited = Stopwatch.StartNew();
            while (true)
            {
                var sw = Stopwatch.StartNew();
                tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(30)));
                Console.WriteLine($"observed {tree.Nodes.Count} nodes in {sw.ElapsedMilliseconds} ms, complete={tree.Complete} {tree.IncompleteReason}");
                if (tree.Nodes.Count > 1 || waited.Elapsed > TimeSpan.FromSeconds(10)) break;
                await Task.Delay(500);
            }
            Check(tree.Nodes.Count > 1, "window has children", $"{tree.Nodes.Count} node(s) after {waited.ElapsedMilliseconds} ms");
            if (record is not null) await Record(tree, record);
            Check(tree.Complete, "tree complete", tree.IncompleteReason);
            Check(tree.Nodes.All(n => n.Role.Matched), "every node matched a vocabulary rule",
                string.Join(",", tree.Nodes.Where(n => !n.Role.Matched).Select(n => n.NativeRole).Distinct()));
            ObservedNode? Find(string name) => tree.Nodes.FirstOrDefault(n => n.Name.Value == name);

            foreach (var (name, role) in new (string, Role)[]
            {
                ("Fixture button", Role.Button), ("Fixture checkbox", Role.Checkbox), ("Fixture radio B", Role.Radio),
                ("Fixture switch", Role.Switch), ("Fixture entry", Role.TextBox), ("Fixture password", Role.TextBox),
                ("Fixture combo", Role.ComboBox), ("Fixture spin", Role.SpinButton), ("Fixture slider", Role.Slider),
                ("Fixture progress", Role.ProgressBar), ("Fixture expander", Role.Button), ("Fixture table", Role.Table),
                ("Fixture tabs", Role.TabList), ("Tab two", Role.Tab), ("Fixture static text", Role.Text),
            })
            {
                // A control can be several elements with one name (WinForms LinkLabel: a Text with a Hyperlink child).
                var named = tree.Nodes.Where(n => n.Name.Value == name).ToList();
                Check(named.Any(n => n.Role.Role == role), $"{name} is {RoleInfo.Token(role)}",
                    named.Count == 0 ? "not found" : string.Join(", ", named.Select(n => $"{n.NativeRole} -> {RoleInfo.Token(n.Role.Role)}{(n.Role.Variant is null ? "" : "/" + n.Role.Variant)}")));
            }
            bool HasState(string name, State s) => Find(name)?.States.Present.Contains(s) == true;
            Check(HasState("Fixture checkbox", State.Checked), "checkbox is checked");
            Check(HasState("Fixture radio B", State.Checked), "selected radio is checked (spec hook: SelectionItemIsSelected)");
            Check(HasState("Fixture password", State.Secure), "password field is secure");
            Check(HasState("Fixture toggle", State.Pressed), "toggle button is pressed");
            Check(Find("Fixture expander")?.Role.Variant == "disclosure", "expander is the disclosure variant", Find("Fixture expander")?.Role.Variant);

            async Task<Outcome> Do(string name, AccessibleAction action, string? value = null)
            {
                var node = Find(name);
                if (node is null) return Outcome.Refused(RefusalCode.StaleElement, "find", $"{name} not observed");
                var live = await backend.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
                if (!live.IsKnown) return Outcome.Refused(RefusalCode.StaleElement, "resolve", live.ToString());
                return await backend.PerformAsync(live.Value!, new AccessibleActionRequest(action, value), Deadline.After(TimeSpan.FromSeconds(5)));
            }
            void Expect(Outcome o, ActionEffect effect, string what) =>
                Check(o.Effect == effect, what, $"{o.Effect} via {o.Route}{(o.Evidence.Count > 0 ? ": " + o.Evidence[0].Detail : "")}{(o.Hint is null ? "" : " | " + o.Hint)}");

            // ---- properties, through the generated sources (before any action changes them)
            async Task<Evidence<string>> Prop(string name, Property property)
            {
                var node = Find(name);
                if (node is null) return Evidence<string>.Unknown("not observed");
                var live = await backend.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
                if (!live.IsKnown) return Evidence<string>.Unknown(live.ToString());
                return (await backend.ReadPropertiesAsync(live.Value!, [property], Deadline.After(TimeSpan.FromSeconds(5))))[property];
            }
            void ExpectProp(Evidence<string> e, string expected, string what) => Check(e.IsKnown && e.Value == expected, what, e.ToString());
            ExpectProp(await Prop("Fixture entry", Property.Value), "hello", "entry value");
            var secretValue = await Prop("Fixture password", Property.Value);
            Check(secretValue.IsAbsent && !(secretValue.Reason ?? "").Contains("s3cret"), "password value is never read", secretValue.ToString());
            ExpectProp(await Prop("Fixture slider", Property.Value), "40", "slider value");
            ExpectProp(await Prop("Fixture table", Property.RowCount), "3", "table row count");
            ExpectProp(await Prop("Fixture table", Property.ColumnCount), "2", "table column count");
            ExpectProp(await Prop("Fixture button", Property.ProcessId), app.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "process id");
            ExpectProp(await Prop("Fixture slider", Property.Range), "0..100", "slider range");
            var withProps = await backend.ReadTreeAsync(window.Id, new TreeQuery(Properties: new HashSet<Property> { Property.NativeId, Property.Level }), Deadline.After(TimeSpan.FromSeconds(30)));
            // AppKit adds or drops transient elements between walks, so compare the reads, not the node counts.
            Check(withProps.Nodes.Count > 1 && withProps.Nodes.All(n => n.Properties.Count == 2), "tree walk reads requested properties for every node", $"{withProps.Nodes.Count} nodes");

            // ---- events: dirty bits from the generated event table, and the settle wait
            await using var changes = await backend.SubscribeAsync(window.Id, new HashSet<EventKind> { EventKind.PropertyChanged, EventKind.StructureChanged, EventKind.FocusChanged }, Deadline.After(TimeSpan.FromSeconds(5)));
            Check(changes.Listening.Contains(EventKind.PropertyChanged), "subscribed to property changes", string.Join(",", changes.Listening));
            var idle = await changes.Feed.SettleAsync(DateTimeOffset.UtcNow, Deadline.After(TimeSpan.FromSeconds(1)));
            Check(idle == SettleResult.NoChange, "no input: no change", $"{idle}, {changes.Feed.Count} signal(s)");
            changes.Feed.Drain(out _);
            var beforeToggle = DateTimeOffset.UtcNow;
            Expect(await Do("Fixture checkbox", AccessibleAction.Toggle), ActionEffect.Confirmed, "toggle checkbox (checked -> unchecked)");
            var settled = await changes.Feed.SettleAsync(beforeToggle, Deadline.After(TimeSpan.FromSeconds(5)));
            var heard = changes.Feed.Drain(out var overflowed);
            Check(settled == SettleResult.Settled && heard.Any(h => h.Kind == EventKind.PropertyChanged) && !overflowed, "a toggle is heard and then settles",
                $"{settled}; {string.Join(", ", heard.Select(h => h.Native).Distinct())}");
            Expect(await Do("Fixture checkbox", AccessibleAction.Check), ActionEffect.Confirmed, "check checkbox (toggles back on)");
            var again = await Do("Fixture checkbox", AccessibleAction.Check);
            Check(again.Effect == ActionEffect.Confirmed && again.Delivery == Delivery.NotDelivered, "check an already-checked checkbox sends nothing", again.Evidence.FirstOrDefault()?.Detail);
            Expect(await Do("Fixture radio A", AccessibleAction.Check), ActionEffect.Confirmed, "check radio A (selects it)");
            Expect(await Do("Fixture entry", AccessibleAction.SetValue, "typed by HPD"), ActionEffect.Confirmed, "set_value on entry");
            Expect(await Do("Fixture expander", AccessibleAction.Expand), ActionEffect.Confirmed, "expand disclosure");
            var expandAgain = await Do("Fixture expander", AccessibleAction.Expand);
            Check(expandAgain.Effect == ActionEffect.Confirmed && expandAgain.Delivery == Delivery.NotDelivered, "expanding an expanded disclosure sends nothing (pressing would collapse it)", expandAgain.Evidence.FirstOrDefault()?.Detail);
            Expect(await Do("Tab two", AccessibleAction.Select), ActionEffect.Confirmed, "select second tab");
            Expect(await Do("Fixture slider", AccessibleAction.Increment), ActionEffect.Confirmed, "increment slider");
            Expect(await Do("Fixture entry", AccessibleAction.Focus), ActionEffect.Confirmed, "focus entry");
            var press = await Do("Fixture button", AccessibleAction.Press);
            Check(press.Effect == ActionEffect.Unverifiable && press.Delivery == Delivery.DeliveredUnverified, "press is delivered but unverifiable (no read-back proves a click)", press.Route);
            var secret = await Do("Fixture password", AccessibleAction.SetValue, "hunter2");
            Check(secret.Effect == ActionEffect.Unverifiable && !(secret.Hint ?? "").Contains("hunter2"), "secure set_value is never read back or echoed", $"{secret.Effect} via {secret.Route} | {secret.Hint}");
            var unsupported = await Do("Fixture progress", AccessibleAction.Expand);
            Check(unsupported.Refusal == RefusalCode.ActionUnsupported && unsupported.Delivery == Delivery.NotDelivered, "unsupported action refused before sending", unsupported.Hint);

            if (Find("Fixture button")?.Identity is not { } button) { Check(false, "changed name resolves as stale", "button not observed"); return Finish(); }
            var forged = button with { Fields = new Dictionary<string, string>(button.Fields) { ["name"] = "Something else" } };
            var stale = await backend.ResolveAsync(forged, Deadline.After(TimeSpan.FromSeconds(5)));
            Check(stale.IsAbsent && (stale.Reason ?? "").StartsWith("stale", StringComparison.Ordinal), "changed name resolves as stale", stale.ToString());
        }
        finally
        {
            try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        return Finish();
    }

    private static int Finish()
    {
        Console.WriteLine(Failures.Count == 0 ? "LIVE SMOKE OK" : $"LIVE SMOKE FAILED: {string.Join("; ", Failures)}");
        return Failures.Count == 0 ? 0 : 1;
    }

    // Raw native facts of the observed tree, for a unit-test fixture. Secure values are never read.
    private static async Task Record(ObservedTree tree, string path)
    {
        var nodes = new JsonArray();
        foreach (var n in tree.Nodes)
        {
            var props = new JsonObject();
            foreach (var (key, v) in n.NativeDetail.Where(d => d.Key.StartsWith("attribute.", StringComparison.Ordinal)))
                props[key["attribute.".Length..]] = v[0] == "known" ? v[1] : "<" + v[0] + ">";
            nodes.Add((JsonNode)new JsonObject
            {
                ["depth"] = n.Depth,
                ["parent"] = n.Parent,
                ["native_role"] = n.NativeRole,
                ["name"] = n.Name.IsKnown ? n.Name.Value : null,
                ["role"] = RoleInfo.Token(n.Role.Role) + (n.Role.Variant is null ? "" : "/" + n.Role.Variant),
                ["native_subrole"] = n.NativeSubrole,
                ["actions"] = new JsonArray(n.NativeDetail["actions"].Select(s => (JsonNode?)s).ToArray()),
                ["properties"] = props,
            });
        }
        var doc = new JsonObject
        {
            ["source"] = "HPD-Agent.Harness.Computer.MacOS.LiveSmoke --record: AX walk of the AppKit fixture",
            ["node_count"] = tree.Nodes.Count,
            ["complete"] = tree.Complete,
            ["nodes"] = nodes,
        };
        await File.WriteAllTextAsync(path, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        Console.WriteLine($"recorded {tree.Nodes.Count} nodes to {path}");
    }
}
