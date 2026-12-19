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
