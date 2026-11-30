#nullable enable

using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.RealtimeMedia.ProtobufGenerator;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// The vectors come from @livekit/protocol, which is built from a slightly older protocol commit
/// than the pinned .proto files. Fields and enum values the pinned files add are not covered by
/// vectors (live server interop covers them); contracts/livekit/README.md lists every one, and this
/// test keeps that list exact.
/// </summary>
public sealed partial class ProtocolVersionCoverageTests
{
    private const string Start = "<!-- not-in-vectors:start -->";
    private const string End = "<!-- not-in-vectors:end -->";

    [Fact]
    public void Readme_ListsExactlyThePinnedFieldsAndValuesMissingFromTheVectorPackage()
    {
        string[] computed = ComputeMissing();
        string[] listed = ReadReadmeList();

        string[] notListed = computed.Except(listed, StringComparer.Ordinal).ToArray();
        string[] stale = listed.Except(computed, StringComparer.Ordinal).ToArray();
        Assert.True(
            notListed.Length == 0 && stale.Length == 0,
            $"contracts/livekit/README.md is out of date.\nAdd:\n{string.Join("\n", notListed.Select(static line => "- " + line))}\nRemove:\n{string.Join("\n", stale)}");
    }

    [Fact]
    public void FieldsKnownToBothVersions_HaveTheSameNames()
    {
        using JsonDocument schema = LoadSchema();
        JsonElement messages = schema.RootElement.GetProperty("messages");
        GeneratorModel model = ProtoCodeGenerator.GenerateFromDirectory(RepositoryPaths.Contracts).Model;
        var renamed = new List<string>();
        foreach (ProtoMessage message in model.Messages)
        {
            if (!messages.TryGetProperty(message.FullName, out JsonElement fields))
            {
                continue;
            }

            foreach (ProtoField field in message.Fields)
            {
                if (fields.TryGetProperty(field.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), out JsonElement name) && name.GetString() != field.Name)
                {
                    renamed.Add($"{message.FullName}.{field.Number}: {name.GetString()} -> {field.Name}");
                }
            }
        }

        Assert.Empty(renamed);
    }

    [Fact]
    public void EveryFieldAndEnumValueOfTheVectorPackage_IsInThePinnedFiles()
    {
        using JsonDocument schema = LoadSchema();
        GeneratorModel model = ProtoCodeGenerator.GenerateFromDirectory(RepositoryPaths.Contracts).Model;
        Dictionary<string, ProtoMessage> generated = model.Messages.ToDictionary(static m => m.FullName, StringComparer.Ordinal);
        var unknown = new List<string>();
        foreach (JsonProperty message in schema.RootElement.GetProperty("messages").EnumerateObject())
        {
            if (!generated.TryGetValue(message.Name, out ProtoMessage? ours))
            {
                unknown.Add(message.Name);
                continue;
            }

            foreach (JsonProperty field in message.Value.EnumerateObject())
            {
                if (!ours.Fields.Any(f => f.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) == field.Name))
                {
                    unknown.Add($"{message.Name}.{field.Value.GetString()} = {field.Name}");
                }
            }
        }

        Dictionary<string, ProtoEnum> enums = model.Enums.ToDictionary(static e => e.FullName, StringComparer.Ordinal);
        foreach (JsonProperty protoEnum in schema.RootElement.GetProperty("enums").EnumerateObject())
        {
            if (!enums.TryGetValue(protoEnum.Name, out ProtoEnum? ours))
            {
                unknown.Add(protoEnum.Name);
                continue;
            }

            foreach (JsonProperty value in protoEnum.Value.EnumerateObject())
            {
                if (!ours.Values.Any(v => v.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) == value.Name && v.Name == value.Value.GetString()))
                {
                    unknown.Add($"{protoEnum.Name}.{value.Value.GetString()} = {value.Name}");
                }
            }
        }

        Assert.Empty(unknown);
        Assert.Empty(schema.RootElement.GetProperty("missingMessages").EnumerateArray());
    }

    private static string[] ComputeMissing()
    {
        using JsonDocument schema = LoadSchema();
        JsonElement messages = schema.RootElement.GetProperty("messages");
        JsonElement enums = schema.RootElement.GetProperty("enums");
        GeneratorModel model = ProtoCodeGenerator.GenerateFromDirectory(RepositoryPaths.Contracts).Model;
        var missing = new List<string>();

        foreach (ProtoMessage message in model.Messages)
        {
            if (message.File.IsWellKnown)
            {
                continue;
            }

            if (!messages.TryGetProperty(message.FullName, out JsonElement fields))
            {
                missing.Add($"`{message.FullName}` (message)");
                continue;
            }

            foreach (ProtoField field in message.Fields.Where(field => !model.IsOmitted(field)))
            {
                if (!fields.TryGetProperty(field.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), out _))
                {
                    missing.Add($"`{message.FullName}.{field.Name}` = {field.Number}");
                }
            }
        }

        foreach (ProtoEnum protoEnum in model.Enums)
        {
            if (!enums.TryGetProperty(protoEnum.FullName, out JsonElement values))
            {
                missing.Add($"`{protoEnum.FullName}` (enum)");
                continue;
            }

            foreach (ProtoEnumValue value in protoEnum.Values)
            {
                if (!values.TryGetProperty(value.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), out _))
                {
                    missing.Add($"`{protoEnum.FullName}.{value.Name}` = {value.Number} (enum value)");
                }
            }
        }

        return missing.Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] ReadReadmeList()
    {
        string readme = File.ReadAllText(Path.Combine(RepositoryPaths.Contracts, "README.md")).ReplaceLineEndings("\n");
        int start = readme.IndexOf(Start, StringComparison.Ordinal);
        int end = readme.IndexOf(End, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"contracts/livekit/README.md has no {Start} ... {End} section.");
        return readme[(start + Start.Length)..end]
            .Split('\n')
            .Select(static line => ListItem().Match(line))
            .Where(static match => match.Success)
            .Select(static match => match.Groups["item"].Value.Trim())
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static JsonDocument LoadSchema()
    {
        string path = Directory.EnumerateFiles(RepositoryPaths.Vectors, "schema-*.json").Single();
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    [GeneratedRegex(@"^- (?<item>.+)$")]
    private static partial Regex ListItem();
}
