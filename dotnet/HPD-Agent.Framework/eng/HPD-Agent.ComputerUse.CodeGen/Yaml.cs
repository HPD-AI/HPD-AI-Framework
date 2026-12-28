using YamlDotNet.RepresentationModel;

namespace HPD.Agent.ComputerUse.CodeGen;

/// <summary>Small typed view over YamlDotNet's node model (no reflection, AOT-safe).</summary>
internal static class Yaml
{
    public static YamlMappingNode Load(string path)
    {
        var stream = new YamlStream();
        using var reader = new StreamReader(path);
        stream.Load(reader);
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    public static YamlNode? Get(this YamlNode node, string key) =>
        node is YamlMappingNode m && m.Children.TryGetValue(new YamlScalarNode(key), out var v) ? v : null;

    public static YamlMappingNode? Map(this YamlNode node, string key) => node.Get(key) as YamlMappingNode;

    public static string? Str(this YamlNode node, string key) => (node.Get(key) as YamlScalarNode)?.Value;

    public static bool Flag(this YamlNode node, string key) => node.Str(key) is "true";

    /// <summary>A scalar or a sequence of scalars, as a list of strings.</summary>
    public static List<string> List(this YamlNode node, string key) => Strings(node.Get(key));

    public static List<string> Strings(YamlNode? node) => node switch
    {
        null => [],
        YamlScalarNode s when s.Value is null or "null" => [],
        YamlScalarNode s => [s.Value!],
        YamlSequenceNode q => q.Children.OfType<YamlScalarNode>().Select(x => x.Value!).ToList(),
        _ => [],
    };

    public static IEnumerable<(string Key, YamlNode Value)> Entries(this YamlNode? node) =>
        node is YamlMappingNode m ? m.Children.Select(kv => (((YamlScalarNode)kv.Key).Value!, kv.Value)) : [];

    public static IEnumerable<YamlNode> Items(this YamlNode? node) => node is YamlSequenceNode q ? q.Children : [];
}
