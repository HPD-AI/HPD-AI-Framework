using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;
using Xunit.Abstractions;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// Measures the plan input schema in both modes (048 6.4b, 6.4c) so the owner can choose operator subsets from numbers. Prints the tables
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

    [Fact]
    public void MeasureTheComposedPlanSchema()
    {
        var baseSize = Size(Base);
        var all = ToolGraphOperatorSet.WithMathExtras;
        var minimal = ToolGraphSchema.Compose(Base);
        var full = ToolGraphSchema.Compose(Base, null, includeDescriptions: true, all, ToolGraphSchemaMode.Full);
        var bare = ToolGraphSchema.Compose(Base, null, includeDescriptions: false, all, ToolGraphSchemaMode.Full);
        var defaults = ToolGraphSchema.Compose(Base, mode: ToolGraphSchemaMode.Full);
        var defaultsDescribed = ToolGraphSchema.Compose(Base, null, includeDescriptions: true, mode: ToolGraphSchemaMode.Full);

        var builder = new StringBuilder();
        builder.AppendLine();
        builder.AppendLine("| Plan input schema                                    |       KB | tok bytes/4 | tok chars/3.5 |");
        builder.AppendLine("|------------------------------------------------------|----------|-----------|-----------|");
        builder.AppendLine(Row("generated base: plan with placeholders (no mode)", baseSize));
        builder.AppendLine(Row("MINIMAL (default): the plan as plain JSON", Size(minimal)));
        builder.AppendLine(Row("FULL: 114 operators (default set), no descriptions", Size(defaults)));
        builder.AppendLine(Row("FULL: 114 operators, with descriptions (reference)", Size(defaultsDescribed)));
        builder.AppendLine(Row("FULL: 146 operators, no descriptions", Size(bare)));
        builder.AppendLine(Row("FULL: 146 operators, with descriptions (reference)", Size(full)));
        builder.AppendLine(Row("math extras (32), delta without descriptions", (Size(bare).Bytes - Size(defaults).Bytes, Size(bare).Chars - Size(defaults).Chars)));
        builder.AppendLine(Row("math extras (32), delta with descriptions", (Size(full).Bytes - Size(defaultsDescribed).Bytes, Size(full).Chars - Size(defaultsDescribed).Chars)));

        var definitions = full.GetProperty("$defs");
        var operatorCount = definitions.EnumerateObject().Count(static d => d.Name.StartsWith("op.", StringComparison.Ordinal));
        var optionCount = definitions.EnumerateObject().Count(static d => d.Name.StartsWith("options.", StringComparison.Ordinal));
        builder.AppendLine();
        builder.AppendLine($"$defs: {definitions.EnumerateObject().Count()} ({operatorCount} operators, {optionCount} options objects, " +
            $"{definitions.EnumerateObject().Count() - operatorCount - optionCount} other)");
        builder.AppendLine($"$ref hops from the plan root to the deepest definition (recursion cut): {Depth(full)}");

        foreach (var (title, schema) in new[] { ("FULL with descriptions", full), ("FULL without descriptions", bare) })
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
        Assert.InRange(Size(minimal).Bytes, 100, 400);
        Assert.True(Size(minimal).Bytes * 50 < Size(defaults).Bytes);
        Assert.True(Size(bare).Bytes < Size(full).Bytes);
        Assert.True(Size(defaults).Bytes < Size(bare).Bytes && Size(defaults).Bytes < Size(defaultsDescribed).Bytes);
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
