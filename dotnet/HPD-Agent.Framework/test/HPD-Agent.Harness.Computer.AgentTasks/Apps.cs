using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>
/// An app a task runs in: how it is started, and what it did, read from the files it writes. <paramref name="Files"/> are
/// copied to the task's own directory first; the app works on the copies.
/// </summary>
/// <param name="Command">The command, given the task's directory.</param>
/// <param name="State">What is in that directory now; null when there is nothing to read yet.</param>
internal sealed record TaskApp(string Name, string[] Files, Func<string, string[]> Command, Func<string, JsonNode?> State)
{
    private static string Resource(string name) => Path.Combine(AppContext.BaseDirectory, "apps", name);

    /// <summary>Copies the app's files; a name ending in <c>/</c> is an empty directory.</summary>
    public void Prepare(string dir)
    {
        foreach (var file in Files)
            if (file.EndsWith('/')) Directory.CreateDirectory(Path.Combine(dir, file));
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, file))!);
                File.Copy(Resource(Path.Combine("files", Path.GetFileName(file))), Path.Combine(dir, file));
            }
    }

    /// <summary>What the state is before the app did anything, for apps that start with files.</summary>
    public JsonNode Shipped()
    {
        var dir = Directory.CreateTempSubdirectory("hpd-task").FullName;
        try { Prepare(dir); return State(dir)!; }
        finally { Directory.Delete(dir, recursive: true); }
    }

    public static readonly TaskApp Orders = new("orders", [], dir => ["/usr/bin/python3.12", Resource("orders.py"), Path.Combine(dir, "state.json")], Json("state.json"));
    public static readonly TaskApp Uploads = new("uploads", [], dir => ["/usr/bin/python3.12", Resource("restless.py"), Path.Combine(dir, "state.json")], Json("state.json"));
    public static readonly TaskApp Transfers = Waiting("transfers"), Report = Waiting("report"), Vault = Waiting("vault");
    public static readonly TaskApp Shop = new("shop", [], dir => ["/usr/bin/python3.12", Resource("shop.py"), Path.Combine(dir, "state.json")], Json("state.json"));
    public static readonly TaskApp Calc = new("calc", ["budget.fods"], dir => Office("--calc", dir, "budget.fods"), dir => Cells(Path.Combine(dir, "budget.fods")));
    public static readonly TaskApp Writer = new("writer", ["report.fodt"], dir => Office("--writer", dir, "report.fodt"), dir => Paragraphs(Path.Combine(dir, "report.fodt")));
    public static readonly TaskApp Mousepad = new("mousepad", ["server.conf"], dir => ["/usr/bin/mousepad", Path.Combine(dir, "server.conf")], Texts);
    public static readonly TaskApp TextEditor = new("text-editor", ["notes.txt"], dir => ["/usr/bin/gnome-text-editor", "--standalone", Path.Combine(dir, "notes.txt")], Texts);
    public static readonly TaskApp Folder = new("files", ["Work/notes.txt", "Work/server.conf", "Work/report.fodt", "Work/Archive/"],
        dir => ["/usr/bin/nautilus", "--new-window", Path.Combine(dir, "Work")], Names);

    /// <summary>An app that gives no accessibility information at all.</summary>
    public static readonly TaskApp Terminal = new("terminal", ["Work/"], dir => ["/bin/sh", "-c", $"cd '{Path.Combine(dir, "Work")}' && PS1='$ ' exec /usr/bin/xterm -fs 12 -geometry 90x30+60+60 -T Terminal -e /bin/sh"], Texts);

    private static TaskApp Waiting(string mode) => new(mode, [], dir => ["/usr/bin/python3.12", Resource("waiting.py"), mode, Path.Combine(dir, "state.json")], Json("state.json"));

    private static string[] Office(string kind, string dir, string file) =>
        ["/usr/bin/soffice", "--norestore", "-env:UserInstallation=file:///tmp/office", kind, Path.Combine(dir, file)];

    private static Func<string, JsonNode?> Json(string name) => dir => File.Exists(Path.Combine(dir, name)) ? JsonNode.Parse(File.ReadAllText(Path.Combine(dir, name))) : null;

    /// <summary>The files' text by name; what an editor leaves beside them (locks, swap files) is hidden.</summary>
    private static JsonObject Texts(string dir) => new(Listed(dir).Select(f => KeyValuePair.Create(Path.GetRelativePath(dir, f), (JsonNode?)File.ReadAllText(f))));

    private static JsonArray Names(string dir) => new([.. Listed(dir).Select(f => (JsonNode?)Path.GetRelativePath(dir, f)).OrderBy(n => n!.GetValue<string>(), StringComparer.Ordinal)]);

    private static IEnumerable<string> Listed(string dir) =>
        Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.Hidden });

    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0", Table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0",
        OfficeNs = "urn:oasis:names:tc:opendocument:xmlns:office:1.0", Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";

    /// <summary>The filled cells by address: the value, and the formula as <c>B14=</c>.</summary>
    private static JsonObject Cells(string path)
    {
        var cells = new JsonObject();
        var row = 0;
        foreach (var r in XDocument.Load(path).Descendants(Table + "table").First().Descendants(Table + "table-row"))
        {
            var column = 0;
            foreach (var cell in r.Elements().Where(e => e.Name == Table + "table-cell" || e.Name == Table + "covered-table-cell"))
            {
                var repeat = (int?)cell.Attribute(Table + "number-columns-repeated") ?? 1;
                var value = (string?)cell.Attribute(OfficeNs + "value") ?? string.Join("\n", cell.Elements(Text + "p").Select(p => p.Value));
                if (value.Length > 0)
                    for (var rr = 0; rr < Math.Min(100, (int?)r.Attribute(Table + "number-rows-repeated") ?? 1); rr++)
                        for (var c = 0; c < Math.Min(26, repeat); c++)
                        {
                            var at = $"{(char)('A' + column + c)}{row + rr + 1}";
                            cells[at] = value;
                            if ((string?)cell.Attribute(Table + "formula") is { } formula) cells[at + "="] = formula;
                        }
                column += repeat;
            }
            row += (int?)r.Attribute(Table + "number-rows-repeated") ?? 1;
        }
        return cells;
    }

    /// <summary>The paragraphs in order, each with its style by the name the app shows (an automatic style is its parent).</summary>
    private static JsonArray Paragraphs(string path)
    {
        var document = XDocument.Load(path);
        var parents = document.Descendants(OfficeNs + "automatic-styles").Elements(Style + "style")
            .Where(s => s.Attribute(Style + "parent-style-name") is not null)
            .GroupBy(s => (string)s.Attribute(Style + "name")!).ToDictionary(g => g.Key, g => (string)g.First().Attribute(Style + "parent-style-name")!);
        return new([.. document.Descendants(OfficeNs + "text").First().Descendants().Where(e => e.Name == Text + "p" || e.Name == Text + "h").Select(p =>
        {
            var style = (string?)p.Attribute(Text + "style-name") ?? "Standard";
            return (JsonNode?)new JsonObject { ["style"] = parents.GetValueOrDefault(style, style).Replace("_20_", " "), ["text"] = p.Value };
        })]);
    }
}
