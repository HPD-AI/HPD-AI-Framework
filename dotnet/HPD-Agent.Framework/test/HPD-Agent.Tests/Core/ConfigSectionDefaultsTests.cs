using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// A configuration section that leaves members out keeps their defaults, on every target framework. The System.Text.Json
/// source generator of net10.0 set init-only properties through a parameterized constructor and passed default(T) for
/// every member the JSON left out (found 2026-12-08); these pin that it no longer does, for every section type.
/// </summary>
public sealed class ConfigSectionDefaultsTests
{
    [Fact]
    public void APartialVoiceSection_KeepsTheDefaultsOfWhatItLeavesOut()
    {
        var voice = HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "voice": { "greeting": "hi" } }""")!.Voice!;

        Assert.Equal(new VoiceSettings { Greeting = "hi" }, voice);
        Assert.True(voice.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(2), voice.GreetingRedialWindow);
        Assert.Equal(TimeSpan.FromSeconds(15), voice.ApprovalTimeout);
        Assert.NotNull(voice.Turn);
    }

    [Fact]
    public void PartialNestedVoiceSections_KeepTheDefaultsOfWhatTheyLeaveOut()
    {
        var voice = HpdAgentConfigSerializer.Deserialize("""
            {
              "name": "a",
              "voice": {
                "bargeIn": { "minWords": 2 },
                "turn": { "transcriptWait": "00:00:00.800" },
                "output": { "chunking": "phrase" },
                "recording": { "callAudio": true }
              }
            }
            """)!.Voice!;

        Assert.Equal(new VoiceBargeInSettings { MinWords = 2 }, voice.BargeIn);
        Assert.Equal(new VoiceTurnSettings { TranscriptWait = TimeSpan.FromMilliseconds(800) }, voice.Turn);
        Assert.Equal(new VoiceOutputSettings { Chunking = VoiceTextChunking.Phrase }, voice.Output);
        Assert.Equal(new VoiceRecordingSettings { CallAudio = true }, voice.Recording);
        Assert.Empty(HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "turn": { "completeSilence": "00:00:00.400" } } }""")!.Voice!.Validate("voice"));
    }

    [Fact]
    public void APartialRunVoiceSection_KeepsTheDefaultsOfTheSectionsItSets()
    {
        var run = HpdAgentConfigSerializer.DeserializeRunConfig("""{ "voice": { "turn": { "commits": "provider" } } }""")!;

        Assert.Equal(new VoiceTurnSettings { Commits = VoiceTranscriptCommits.Provider }, run.Voice!.Turn);
        Assert.False(Settings.IsSet(run.Voice, "enabled")); // unset in the run: the agent's value is inherited
    }

    /// <summary>
    /// Every object type reachable from <see cref="AgentConfig"/> and <see cref="AgentRunConfig"/> in the core JSON
    /// contract, read from <c>{}</c>, equals a new instance: no member the JSON leaves out loses its default.
    /// </summary>
    [Fact]
    public void EveryConfigSectionType_ReadFromAnEmptyObject_EqualsItsDefaults()
    {
        var options = HPDJsonContext.Default.Options;
        var seen = new HashSet<Type>();
        var queue = new Queue<Type>([typeof(AgentConfig), typeof(AgentRunConfig)]);
        var compared = new List<Type>();
        var failures = new List<string>();
        while (queue.TryDequeue(out var type))
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (!seen.Add(type))
                continue;
            JsonTypeInfo info;
            try
            {
                info = options.GetTypeInfo(type);
            }
            catch (NotSupportedException)
            {
                continue;
            }
            if (info.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary)
            {
                if (info.ElementType is { } element)
                    queue.Enqueue(element);
                continue;
            }
            if (info.Kind == JsonTypeInfoKind.None && type.GetInterfaces().Any(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ISettings<>)))
            {
                // A settings record is read by its own strict reader (no property metadata); {} must still equal a new instance.
                foreach (var property in type.GetProperties())
                    queue.Enqueue(property.PropertyType);
                var settings = JsonSerializer.Deserialize("{}", info);
                compared.Add(type);
                if (!Equals(settings, Activator.CreateInstance(type)))
                    failures.Add($"{type.FullName}: {{}} does not read as a new instance");
                continue;
            }
            if (info.Kind != JsonTypeInfoKind.Object)
                continue;
            foreach (var property in info.Properties)
                queue.Enqueue(property.PropertyType);
            if (type.IsAbstract || type.IsInterface || type.GetConstructor(Type.EmptyTypes) is null)
                continue;

            object? read;
            try
            {
                read = JsonSerializer.Deserialize("{}", info);
            }
            catch (JsonException)
            {
                continue; // Has required members: there is no partial section without them.
            }
            var expected = JsonSerializer.Serialize(Activator.CreateInstance(type), info);
            var actual = JsonSerializer.Serialize(read, info);
            compared.Add(type);
            if (expected != actual)
                failures.Add($"{type.FullName}: a new instance is {expected}, but {{}} reads as {actual}");
        }

        Assert.Empty(failures);
        Assert.Contains(typeof(VoiceSettings), compared);
        Assert.Contains(typeof(VoiceTurnSettings), compared);
        Assert.Contains(typeof(AgentClientsConfig), compared);
        Assert.Contains(typeof(ToolOutputSettings), compared);
        Assert.True(compared.Count > 20, $"only {compared.Count} section types were compared");
    }
}
