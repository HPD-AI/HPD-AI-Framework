using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace HPD.Agent.ComputerUse.CodeGen;

/// <summary>
/// Wayland protocol constants from the pinned protocol XML (Schema/*.xml): for each interface its name, the version
/// the XML defines, every request and event opcode in declaration order, and every enum. The Wayland wire carries
/// opcodes, not names, so a hand-written number is a silent bug; these are generated.
/// </summary>
internal sealed partial class Generator
{
    private string WaylandProtocol()
    {
        var b = Begin(NativeNs);
        b.AppendLine("/// <summary>Wayland interfaces, opcodes and enums from the pinned protocol XML.</summary>");
        b.AppendLine("internal static class WaylandProtocol\n{");
        foreach (var file in Directory.GetFiles(schemaDir, "*.xml").Order(StringComparer.Ordinal))
        {
            var protocol = XDocument.Load(file).Root!;
            if (protocol.Name.LocalName != "protocol") continue;
            b.Append("    // ").Append(Path.GetFileName(file)).AppendLine();
            foreach (var iface in protocol.Elements("interface"))
            {
                var name = iface.Attribute("name")!.Value;
                b.Append("    public static class ").Append(Pascal(name)).AppendLine("\n    {");
                b.Append("        public const string Name = ").Append(Q(name)).AppendLine(";");
                b.Append("        public const uint Version = ").Append(iface.Attribute("version")!.Value).AppendLine(";\n");
                Opcodes(b, "Request", iface.Elements("request"));
                Opcodes(b, "Event", iface.Elements("event"));
                foreach (var e in iface.Elements("enum"))
                {
                    b.Append("        public static class ").Append(Pascal(e.Attribute("name")!.Value)).AppendLine("\n        {");
                    foreach (var entry in e.Elements("entry"))
                        b.Append("            public const uint ").Append(Pascal(entry.Attribute("name")!.Value)).Append(" = ").Append(Number(entry.Attribute("value")!.Value)).AppendLine(";");
                    b.AppendLine("        }\n");
                }
                b.AppendLine("    }\n");
            }
        }
        b.AppendLine("}");
        return b.ToString();
    }

    private static void Opcodes(StringBuilder b, string kind, IEnumerable<XElement> members)
    {
        var list = members.ToList();
        if (list.Count == 0) return;
        b.Append("        public static class ").Append(kind).AppendLine("\n        {");
        for (var i = 0; i < list.Count; i++)
        {
            var since = list[i].Attribute("since")?.Value;
            b.Append("            public const ushort ").Append(Pascal(list[i].Attribute("name")!.Value)).Append(" = ").Append(i.ToString(CultureInfo.InvariantCulture)).Append(';')
             .AppendLine(since is null ? "" : $" // since version {since}");
        }
        b.AppendLine("        }\n");
    }

    private static string Number(string v) =>
        v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.Parse(v[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            : uint.Parse(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
}
