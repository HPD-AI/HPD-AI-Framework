using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;
using Xunit.Abstractions;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// Measures the composed plan schema (048 6.4b) so the owner can choose operator subsets from numbers. Prints the tables
/// through the test output and asserts only loose sanity bounds, never exact sizes.
/// </summary>
public sealed class ToolGraphSchemaMeasurementTests(ITestOutputHelper output)
{
    private static JsonElement Base => ToolGraphPlan.AIContract.JsonSchema;

    private static (int Bytes, int Chars) Size(JsonElement element)
    {
        var text = element.GetRawText();
        return (Encoding.UTF8.GetByteCount(text), text.Length);
    }

    private static string Row(string label, (int Bytes, int Chars) size) =>
        string.Create(CultureInfo.InvariantCulture,
            $"| {label,-52} | {size.Bytes / 1024.0,8:0.0} | {size.Bytes / 4.0,9:0} | {size.Chars / 3.5,9:0} |");

    internal static JsonElement WithoutDescriptions(JsonElement schema)
    {
        var node = JsonNode.Parse(schema.GetRawText())!;
        Strip(node);
        return JsonDocument.Parse(node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })).RootElement.Clone();
    }

    private static void Strip(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                // "description" is a keyword unless it sits in a "properties" map, where it would be a property name.
                if (obj["description"] is JsonValue)
                    obj.Remove("description");
                foreach (var child in obj.Select(static pair => pair.Value).ToList())
                    Strip(child);
                break;
            case JsonArray array:
                foreach (var child in array)
                    Strip(child);
                break;
        }
    }

    [Fact]
    public void MeasureTheComposedPlanSchema()
    {
        var baseSize = Size(Base);
        var all = ToolGraphOperatorSet.WithMathExtras;
        var full = ToolGraphSchema.Compose(Base, null, includeDescriptions: true, all);
        var operatorsBare = ToolGraphSchema.Compose(Base, null, includeDescriptions: false, all);
        var bare = WithoutDescriptions(full);
        var defaults = ToolGraphSchema.Compose(Base);
        var defaultsDescribed = ToolGraphSchema.Compose(Base, null, includeDescriptions: true);

        var builder = new StringBuilder();
        builder.AppendLine();
        builder.AppendLine("| Composed plan schema                                 |       KB | tok bytes/4 | tok chars/3.5 |");
        builder.AppendLine("|------------------------------------------------------|----------|-----------|-----------|");
        builder.AppendLine(Row("base: plan without expressions (placeholders)", baseSize));
        builder.AppendLine(Row("DEFAULT: 114 operators, no op/option descriptions", Size(defaults)));
        builder.AppendLine(Row("114 operators, with descriptions", Size(defaultsDescribed)));
        builder.AppendLine(Row("full 146 operators, with descriptions (reference)", Size(full)));
        builder.AppendLine(Row("full 146 operators, op/option descriptions off", Size(operatorsBare)));
        builder.AppendLine(Row("full 146 operators, no descriptions anywhere", Size(bare)));
        builder.AppendLine(Row("math extras (32), delta without descriptions", (Size(operatorsBare).Bytes - Size(defaults).Bytes, Size(operatorsBare).Chars - Size(defaults).Chars)));
        builder.AppendLine(Row("math extras (32), delta with descriptions", (Size(full).Bytes - Size(defaultsDescribed).Bytes, Size(full).Chars - Size(defaultsDescribed).Chars)));

        var definitions = full.GetProperty("$defs");
        var operatorCount = definitions.EnumerateObject().Count(static d => d.Name.StartsWith("op.", StringComparison.Ordinal));
        var optionCount = definitions.EnumerateObject().Count(static d => d.Name.StartsWith("options.", StringComparison.Ordinal));
        builder.AppendLine();
        builder.AppendLine($"$defs: {definitions.EnumerateObject().Count()} ({operatorCount} operators, {optionCount} options objects, " +
            $"{definitions.EnumerateObject().Count() - operatorCount - optionCount} other)");
        builder.AppendLine($"$ref hops from the plan root to the deepest definition (recursion cut): {Depth(full)}");

        foreach (var (title, schema) in new[] { ("with descriptions", full), ("without descriptions", bare) })
        {
            var table = ByCategory(schema);
            builder.AppendLine();
            builder.AppendLine($"By category, {title}: operator case + its key + its entry in expression + its share of options defs");
            builder.AppendLine("| Category      | Operators |    KB | tok bytes/4 |");
            builder.AppendLine("|---------------|-----------|-------|-------------|");
            foreach (var (category, count, bytes) in table.Rows)
                builder.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {category,-13} | {count,9} | {bytes / 1024.0,5:0.0} | {bytes / 4.0,11:0} |"));
            builder.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| shared        |           | {table.Shared / 1024.0,5:0.0} | {table.Shared / 4.0,11:0} |   (expression scalars, literal, when, upstream, base plan)"));
            Assert.Equal(Size(schema).Bytes, table.Rows.Sum(static row => row.Bytes) + table.Shared);
        }
        output.WriteLine(builder.ToString());

        // Loose sanity only: the sizes are what the owner reads, not a contract.
        Assert.InRange(baseSize.Bytes, 2_000, 60_000);
        Assert.InRange(Size(full).Bytes, 20_000, 600_000);
        Assert.True(Size(bare).Bytes < Size(operatorsBare).Bytes && Size(operatorsBare).Bytes < Size(full).Bytes);
        Assert.True(Size(defaults).Bytes < Size(operatorsBare).Bytes && Size(defaults).Bytes < Size(defaultsDescribed).Bytes);
        Assert.True(operatorCount >= 100);
        Assert.InRange(Depth(full), 3, 12);
    }

    private static (List<(string Category, int Count, int Bytes)> Rows, int Shared) ByCategory(JsonElement schema)
    {
        var definitions = schema.GetProperty("$defs");
        int Bytes(string text) => Encoding.UTF8.GetByteCount(text);

        // options objects: bytes shared equally by the operators that refer to them
        var users = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var descriptor in ExpressionOperators.Descriptors)
        {
            var text = definitions.GetProperty("op." + descriptor.Name).GetRawText();
            for (var at = text.IndexOf("#/$defs/options.", StringComparison.Ordinal); at >= 0; at = text.IndexOf("#/$defs/options.", at + 1, StringComparison.Ordinal))
            {
                var end = text.IndexOf('"', at);
                var name = text[("#/$defs/".Length + at)..end];
                (users.TryGetValue(name, out var list) ? list : users[name] = []).Add(descriptor.Name);
            }
        }

        var perOperator = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var descriptor in ExpressionOperators.Descriptors)
        {
            var definition = definitions.GetProperty("op." + descriptor.Name).GetRawText();
            var key = "\"op." + descriptor.Name + "\":";
            var entry = "{\"$ref\":\"#/$defs/op." + descriptor.Name + "\"},";
            perOperator[descriptor.Name] = Bytes(key) + Bytes(definition) + 1 + Bytes(entry);
        }
        foreach (var (name, operators) in users)
        {
            var size = Bytes("\"" + name + "\":" + definitions.GetProperty(name).GetRawText() + ",");
            foreach (var operatorName in operators.Distinct())
                perOperator[operatorName] += (double)size / operators.Distinct().Count();
        }

        var rows = ExpressionOperators.Descriptors.GroupBy(static d => d.Category)
            .Select(group => (group.Key.ToString(), group.Count(), (int)Math.Round(group.Sum(d => perOperator[d.Name]))))
            .ToList();
        var attributed = rows.Sum(static row => row.Item3);
        // Rounding is absorbed by the shared remainder so the table sums to the schema size.
        return (rows, Size(schema).Bytes - attributed);
    }

    // The longest chain of $ref hops from the plan root, where a definition already on the chain is not entered again.
    private static int Depth(JsonElement schema)
    {
        var definitions = schema.GetProperty("$defs");
        var cache = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string> Targets(JsonElement node, bool skipDefs)
        {
            var found = new List<string>();
            void Walk(JsonElement current, bool top)
            {
                if (current.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in current.EnumerateObject())
                    {
                        if (top && skipDefs && property.Name == "$defs")
                            continue;
                        if (property.Name == "$ref")
                            found.Add(property.Value.GetString()!["#/$defs/".Length..]);
                        else
                            Walk(property.Value, false);
                    }
                }
                else if (current.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in current.EnumerateArray())
                        Walk(item, false);
                }
            }
            Walk(node, true);
            return found;
        }

        int Longest(string name, HashSet<string> path)
        {
            if (!cache.TryGetValue(name, out var targets))
                cache[name] = targets = Targets(definitions.GetProperty(name), false).Distinct().ToList();
            var best = 0;
            path.Add(name);
            foreach (var target in targets.Where(target => !path.Contains(target)))
                best = Math.Max(best, 1 + Longest(target, path));
            path.Remove(name);
            return best;
        }

        return Targets(schema, skipDefs: true).Distinct().Max(name => 1 + Longest(name, []));
    }
}
