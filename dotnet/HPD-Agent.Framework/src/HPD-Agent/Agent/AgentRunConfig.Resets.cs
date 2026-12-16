using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace HPD.Agent;

public partial class AgentRunConfig
{
    /// <summary>
    /// Top-level resets: RFC 6901 pointers relative to this document's root, in camelCase (for example
    /// <c>["/compaction", "/clients/chat"]</c>). Each returns the named member to the agent's definition, undoing what every
    /// layer beneath this one gave for it; a node's resets in a workflow return to the node agent's definition, whatever the
    /// workflow-wide entries gave. The root pointer, unknown members and members a run cannot change are refused, and so is a reset
    /// alongside a value for the same member (or an ancestor or descendant of it) in one layer. Layering keeps the resets, so a
    /// layer stacked above one still undoes whatever lies beneath it.
    /// </summary>
    [JsonPropertyName("resets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<string> Resets { get => _resets; set => _resets = value.IsDefaultOrEmpty ? default : value; }
    private ImmutableArray<string> _resets;

    /// <summary>Whether this is the product of layering, which may hold a reset and the value a later layer gave after it.</summary>
    [JsonIgnore]
    internal bool IsLayered { get; set; }

    /// <summary>The members, beyond the shared ones, that a derived run configuration lets a layer reset.</summary>
    internal virtual IReadOnlyList<string> ExtraResettableMembers => [];

    private static readonly string[] ConcernMembers =
        ["toolOutputs", "voice", "compaction", "collapsing", "systemInstructions", "tools", "context", "streaming", "security", "goals", "toolGraph"];

    private static readonly string[] ScalarMembers =
        ["allowUserQuestions", "enableParentCommunication", "uploadStrategy", "workspace", "structuredOutput"];

    private static readonly string[] NotResettable = ["harnesses", "middlewares", "resets"];

    private static readonly string[] ClientFamilies =
        ["chat", "textToSpeech", "speechToText", "realtime", "imageGeneration", "embeddings", "hostedFiles", "voiceActivity", "endOfTurn", "decision", "modelCatalog"];

    /// <summary>Whether this layer gives a reset for the member (a depth-one pointer after normalization).</summary>
    internal bool ResetsMember(string json) => ConfigOverrideSupport.HasReset(Resets, "/" + json);

    /// <summary>
    /// Checks the top-level resets of one layer as supplied: each pointer, and a reset beside a value for the same member or for an
    /// ancestor or descendant of it. A layering product is not checked for the last, which it may hold legitimately.
    /// </summary>
    /// <exception cref="AgentRunConfigurationException">A pointer is malformed, unknown, not resettable or conflicts.</exception>
    internal void ValidateResets(string path = "runConfig")
    {
        // The product of layering holds pointers its inputs already passed, and may hold a derived entry's own members.
        if (Resets.IsDefaultOrEmpty || IsLayered)
            return;
        foreach (var pointer in Resets)
        {
            var segments = ConfigOverrideSupport.Pointer(pointer, path);
            var head = segments[0];
            var location = path + ".resets";
            if (Array.IndexOf(NotResettable, head) >= 0)
                throw ConfigOverrideSupport.Error("override_reset_not_overridable", location,
                    $"{location}: '{pointer}' names a member a run cannot reset; entries of harnesses and middlewares carry their own resets.");
            var extra = ExtraResettableMembers.Contains(head);
            var concern = Array.IndexOf(ConcernMembers, head) >= 0 || head == "clients";
            if (!concern && !extra && Array.IndexOf(ScalarMembers, head) < 0)
                throw ConfigOverrideSupport.Error("override_reset_unknown", location, $"{location}: '{pointer}' does not name a run-overridable setting.");
            if (segments.Length > 1 && !concern)
                throw ConfigOverrideSupport.Error("override_reset_unknown", location, $"{location}: '{pointer}' names a member that has no members of its own.");
            if (head == "clients" && segments.Length > 1 && (segments.Length > 2 || Array.IndexOf(ClientFamilies, segments[1]) < 0))
                throw ConfigOverrideSupport.Error("override_reset_unknown", location, $"{location}: '{pointer}' does not name a client family.");
        }

        foreach (var pointer in Resets)
        {
            foreach (var other in Resets)
                if (other.Length > pointer.Length && other.StartsWith(pointer + "/", StringComparison.Ordinal))
                    throw ConfigOverrideSupport.Error("override_reset_conflict", path + ".resets",
                        $"{path}.resets: '{pointer}' and '{other}' are both given; reset the ancestor or the descendant, not both.");
            if (pointer.IndexOf('/', 1) < 0 && GivesValue(pointer[1..]))
                throw ConfigOverrideSupport.Error("override_reset_conflict", path + "." + pointer[1..],
                    $"{path}.{pointer[1..]} is both given a value and reset in the same layer.");
        }
    }

    private bool GivesValue(string json) => json switch
    {
        "toolOutputs" => ToolOutputs?.HasValues() == true,
        "voice" => Voice?.HasValues() == true,
        "compaction" => Compaction?.HasValues() == true,
        "collapsing" => Collapsing?.HasValues() == true,
        "systemInstructions" => SystemInstructions?.HasValues() == true,
        "tools" => Tools?.HasValues() == true,
        "context" => Context?.HasValues() == true,
        "streaming" => Streaming?.HasValues() == true,
        "security" => Security?.HasValues() == true,
        "goals" => Goals?.HasValues() == true,
        "toolGraph" => ToolGraph?.HasValues() == true,
        "clients" => Clients.HasValues(),
        "allowUserQuestions" => AllowUserQuestions is not null,
        "enableParentCommunication" => EnableParentCommunication is not null,
        "uploadStrategy" => UploadStrategy is not null,
        "workspace" => Workspace is not null,
        "structuredOutput" => StructuredOutput is not null,
        _ => GivesExtraValue(json)
    };

    /// <summary>Whether a derived configuration gives a value for one of its own resettable members.</summary>
    internal virtual bool GivesExtraValue(string json) => false;

    /// <summary>
    /// Moves each pointer that reaches into a setting (for example <c>/clients/chat</c> or
    /// <c>/compaction/automatic</c>) into that setting's own resets, where its layering already handles it. The pointers stay in
    /// <see cref="Resets"/> too, so the document a configuration was given as is the document it is written as. Applies to a captured copy.
    /// </summary>
    internal void NormalizeResets()
    {
        if (Resets.IsDefaultOrEmpty)
            return;
        var deep = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pointer in Resets)
        {
            var cut = pointer.IndexOf('/', 1);
            if (cut < 0)
                continue;

            var head = pointer[1..cut];
            if (!deep.TryGetValue(head, out var list))
                deep[head] = list = [];
            list.Add(pointer[cut..]);
        }

        foreach (var (head, rest) in deep)
        {
            var extra = ImmutableArray.CreateRange(rest);
            switch (head)
            {
                case "toolOutputs": ToolOutputs = (ToolOutputs ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(ToolOutputs?.Resets ?? default, extra) }; ToolOutputs.Validate("ToolOutputs"); break;
                case "voice": Voice = (Voice ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Voice?.Resets ?? default, extra) }; Voice.Validate("Voice"); break;
                case "compaction": Compaction = (Compaction ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Compaction?.Resets ?? default, extra) }; Compaction.Validate("Compaction"); break;
                case "collapsing": Collapsing = (Collapsing ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Collapsing?.Resets ?? default, extra) }; Collapsing.Validate("Collapsing"); break;
                case "systemInstructions": SystemInstructions = (SystemInstructions ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(SystemInstructions?.Resets ?? default, extra) }; SystemInstructions.Validate("SystemInstructions"); break;
                case "tools": Tools = (Tools ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Tools?.Resets ?? default, extra) }; Tools.Validate("Tools"); break;
                case "context": Context = (Context ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Context?.Resets ?? default, extra) }; Context.Validate("Context"); break;
                case "streaming": Streaming = (Streaming ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Streaming?.Resets ?? default, extra) }; Streaming.Validate("Streaming"); break;
                case "security": Security = (Security ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Security?.Resets ?? default, extra) }; Security.Validate("Security"); break;
                case "goals": Goals = (Goals ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(Goals?.Resets ?? default, extra) }; Goals.Validate("Goals"); break;
                case "toolGraph": ToolGraph = (ToolGraph ?? new()) with { Resets = ConfigOverrideSupport.MergeResets(ToolGraph?.Resets ?? default, extra) }; ToolGraph.Validate("ToolGraph"); break;
                case "clients": Clients = Clients with { Resets = ConfigOverrideSupport.MergeResets(Clients.Resets, extra) }; Clients.Validate("Clients"); break;
            }
        }
    }
}
