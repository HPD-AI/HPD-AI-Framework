using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

// Native AOT smoke test for the computer harness lower layer: the generated
// vocabulary and the resolvers must work with no reflection and no YAML.
var failures = new List<string>();
void Check(bool ok, string what) { if (!ok) failures.Add(what); }

foreach (var role in Enum.GetValues<Role>())
    Check(RoleInfo.TryParse(RoleInfo.Token(role), out var back) && back == role, $"role token {role}");
Check(RoleInfo.TryParse("textfield", out var tb) && tb == Role.TextBox, "role alias textfield");

Check(KeyInfo.Parse("delete", out _, out _, out var c) == KeyParseResult.Ambiguous && c.Length == 2, "delete is ambiguous");
Check(KeyInfo.Parse("cmd", out _, out var m, out _) == KeyParseResult.Modifier && m == Modifier.Meta, "cmd is meta");

var button = RoleResolver.Resolve(AccessibilityPlatform.Uia, new Facts("Button", "ExpandCollapse"));
Check(button.Role == Role.MenuButton, "UIA Button + ExpandCollapse -> menubutton");
var check = StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.Checkbox, new Facts("CHECK_BOX", "CHECKED", "ENABLED"));
Check(check.Present.Contains(State.Checked) && !check.Present.Contains(State.Disabled), "AT-SPI checked checkbox");

var route = InputRouteCatalog.All.First(r => r.Id == "win_sendinput");
Check(route.Effects == (Effect.FocusSteal | Effect.CursorMove), "win_sendinput effects");
Check(InputRouteCatalog.Ladder("linux_wayland", "keyboard").Count > 0, "wayland keyboard ladder");
Check(Evidence<bool>.Unknown().Not().IsUnknown, "unknown stays unknown when negated");

// Act's request and result through the agent's JSON options: the harness registers its source-generated contracts on load.
var actJson = """{"window":"w1","steps":[{"step":"press","find":{"role":"button","name":"Save"}},{"step":"type","target":"e3","text":"hi","mode":"replace"},{"step":"wait","until":{"window":{"titleContains":"Export"}},"timeoutMs":2000},{"step":"keys","keys":"primary+s"}]}""";
var act = System.Text.Json.JsonSerializer.Deserialize(actJson, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<ActRequest>)HPD.Agent.Serialization.HpdAgentJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ActRequest)));
Check(act is { Steps: [ActPress { Find.Name: "Save" }, ActType { Mode: "replace" }, ActWait { TimeoutMs: 2000 }, ActKeys { Keys: "primary+s" }] }, "act request steps by kind");
var actResult = new ActResult { Ok = false, Completed = 0, Total = 1, NotAttempted = 1, InputEmitted = false, Steps = [], Next = new ActNext("Observe", new ObserveTree("w1", Interactive: true)) };
var written = System.Text.Json.JsonSerializer.Serialize(actResult, HPD.Agent.Serialization.HpdAgentJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ActResult)));
Check(written.Contains("\"notAttempted\":1", StringComparison.Ordinal) && written.Contains("\"action\":\"tree\"", StringComparison.Ordinal), "act result json");

if (failures.Count > 0) { Console.Error.WriteLine("FAILED: " + string.Join("; ", failures)); return 1; }
Console.WriteLine($"computer harness AOT smoke OK: {Enum.GetValues<Role>().Length} roles, {Enum.GetValues<Key>().Length} keys, {InputRouteCatalog.All.Count} routes ({ComputerVocabularySource.Source})");
return 0;

sealed class Facts(string role, params string[] trueNames) : INativeFacts
{
    public string? NativeRole => role;
    public string? NativeSubrole => null;
    public Role? ParentRole => null;
    public Evidence<bool> Test(NativeCondition condition) => Evidence<bool>.Known(trueNames.Contains(condition.Name));
}
