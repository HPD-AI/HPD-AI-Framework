using System.Text.Json;
using HPD.Agent;
using HPD.Environment.Contracts;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

public sealed class EnvironmentSettingsTests
{
    private static AgentFileAccess Folders(params (string Name, FolderAccess Access)[] folders) =>
        AgentFileAccess.For(folders.Select(folder => KeyValuePair.Create(folder.Name, folder.Access)));

    [Fact]
    public void TheBuilder_WritesWhatADefinitionStores()
    {
        var config = new AgentConfig().UseEnvironment("box", e => e.Sandbox("gpu").Files("project").Files("docs", readOnly: true).Commands()
            .Services("db").Services("cache", "db").NoInternet());

        var json = JsonSerializer.SerializeToElement(config, HPDJsonContext.Default.AgentConfig).GetProperty("environment");

        Assert.Equal(
            """{"name":"box","sandbox":"gpu","files":{"docs":"readOnly","project":"readWrite"},"commands":true,"services":["cache","db"],"internet":"blocked"}""",
            JsonSerializer.Serialize(json));
        Assert.Equal(config.Environment, Settings.FromJson<EnvironmentSettings>(json));
    }

    [Theory]
    [InlineData("""{"files":"all"}""")]
    [InlineData("""{"files":{"docs":"write"}}""")]
    [InlineData("""{"desktop":1}""")]
    [InlineData("""{"services":"db"}""")]
    [InlineData("""{"services":[""]}""")]
    [InlineData("""{"internet":"open"}""")]
    [InlineData("""{"image":"debian"}""")]
    public void AValueThatIsNotOne_IsRefused(string json) =>
        Assert.Throws<AgentRunConfigurationException>(() =>
            Settings.FromJson<EnvironmentSettings>(JsonDocument.Parse(json).RootElement));

    public static TheoryData<AgentFileAccess?, AgentFileAccess?, AgentFileAccess?> Limits => new()
    {
        { null, AgentFileAccess.ReadOnly, AgentFileAccess.ReadOnly },
        { AgentFileAccess.ReadOnly, null, AgentFileAccess.ReadOnly },
        { AgentFileAccess.ReadOnly, AgentFileAccess.ReadWrite, AgentFileAccess.ReadOnly },
        { Folders(("a", FolderAccess.ReadWrite), ("b", FolderAccess.ReadOnly)), AgentFileAccess.ReadOnly, Folders(("a", FolderAccess.ReadOnly), ("b", FolderAccess.ReadOnly)) },
        { AgentFileAccess.ReadOnly, Folders(("a", FolderAccess.ReadWrite)), Folders(("a", FolderAccess.ReadOnly)) },
        { Folders(("a", FolderAccess.ReadWrite), ("b", FolderAccess.ReadOnly)), Folders(("b", FolderAccess.ReadWrite), ("c", FolderAccess.ReadWrite)), Folders(("b", FolderAccess.ReadOnly)) },
        { Folders(("a", FolderAccess.ReadWrite)), Folders(("b", FolderAccess.ReadWrite)), AgentFileAccess.None },
    };

    [Theory]
    [MemberData(nameof(Limits))]
    public void ForEachFolder_ARunKeepsTheLesserAccess(AgentFileAccess? definition, AgentFileAccess? run, AgentFileAccess? expected) =>
        Assert.Equal(expected, Resolve(new() { Files = definition }, new() { Files = run }).Files);

    [Fact]
    public void ARunTakesAway_AndNeverGives()
    {
        var definition = new EnvironmentSettings { Commands = false, Internet = AgentInternetAccess.Blocked };
        var asked = Resolve(definition, new() { Commands = true, Internet = AgentInternetAccess.Inherit });
        Assert.False(asked.Commands);
        Assert.Equal(AgentInternetAccess.Blocked, asked.Internet);

        var taken = Resolve(new() { Commands = true, Desktop = AgentDesktopChoice.Named("qa") },
            new() { Commands = false, Internet = AgentInternetAccess.Blocked, Desktop = AgentDesktopChoice.None });
        Assert.False(taken.Commands);
        Assert.Equal(AgentInternetAccess.Blocked, taken.Internet);
        Assert.Null(taken.Desktop!.Value.Name);

        // Taking the files away takes the commands with them, because a command can read files.
        Assert.False(Resolve(new() { Commands = true }, new() { Files = AgentFileAccess.None }).Commands);
    }

    [Fact]
    public void ARunKeepsOnlyTheServicesItsAgentHas()
    {
        Assert.Equal<string>(["db"], Resolve(new() { Services = ["db", "cache"] }, new() { Services = ["db", "mail"] }).Services!);
        Assert.Equal<string>(["db"], Resolve(new() { Services = ["db"] }, new()).Services!);
        Assert.Empty(Resolve(new() { Services = ["db"] }, new() { Services = [] }).Services!);
        // A definition that names none gives none.
        Assert.Null(Resolve(new(), new() { Services = ["db"] }).Services);
    }

    public static TheoryData<EnvironmentSettings?, string[], string?, string[]?> Needs => new()
    {
        // The only one of its kind, and the one named "default" of several.
        { null, ["office"], "office", ["db"] },
        { null, ["office", "default"], "default", ["db"] },
        // Nobody can know which one of several is meant.
        { null, ["office", "qa"], null, ["db"] },
        // What is written holds exactly.
        { new() { Desktop = AgentDesktopChoice.None, Services = [] }, ["office"], null, [] },
        { new() { Desktop = AgentDesktopChoice.Named("qa"), Services = ["mail"] }, ["office", "qa"], "qa", ["mail"] },
        { new() { Files = AgentFileAccess.ReadOnly }, ["office"], "office", ["db"] },
    };

    [Theory]
    [MemberData(nameof(Needs))]
    public void WhatAHarnessNeeds_IsGivenWhenTheDefinitionDoesNotMentionIt(EnvironmentSettings? definition, string[] desktops, string? desktop, string[]? services)
    {
        var offered = new EnvironmentFeatures([Of(EnvironmentFeatureIds.Desktop, desktops), Of("database", "db"), Of("mail", "one", "two"), Of(EnvironmentFeatureIds.Services, "db", "one", "two")]);

        var given = EnvironmentSettings.WithNeeds(definition, [EnvironmentFeatureIds.Files, EnvironmentFeatureIds.Desktop, "database", "mail", "missing"], offered);

        Assert.Equal(desktop, given.Desktop?.Name);
        Assert.Equal(services, given.Services?.ToArray());
        Assert.Equal(definition?.Files, given.Files);
        // Without a harness that needs something, nothing is given.
        Assert.Equal(definition ?? new(), EnvironmentSettings.WithNeeds(definition, [EnvironmentFeatureIds.Files], offered));

        static EnvironmentFeature Of(string id, params string[] parts) => new(id) { Parts = parts.Select(static part => new EnvironmentFeaturePart(part)).ToArray() };
    }

    [Fact]
    public void ARunTakesAway_WhatAHarnessWasGiven()
    {
        var offered = new EnvironmentFeatures([new(EnvironmentFeatureIds.Desktop) { Parts = [new("office")] }, new("database") { Parts = [new("db")] }]);
        var given = EnvironmentSettings.WithNeeds(null, [EnvironmentFeatureIds.Desktop, "database"], offered);

        Assert.Equal(("office", 1), (Resolve(given, new()).Desktop?.Name, Resolve(given, new()).Services!.Count));
        var taken = Resolve(given, new() { Desktop = AgentDesktopChoice.None, Services = [] });
        Assert.Null(taken.Desktop!.Value.Name);
        Assert.Empty(taken.Services!);
    }

    [Fact]
    public void ARunCannotChooseADesktop() =>
        Assert.Throws<AgentRunConfigurationException>(() => Resolve(new(), new() { Desktop = AgentDesktopChoice.Named("qa") }));

    [Fact]
    public void AHigherLayer_CannotUndoWhatALowerOneTookAway()
    {
        var lower = new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadOnly } };
        RunSections.Compose(lower, new AgentRunConfig { Environment = new() { Files = AgentFileAccess.ReadWrite } });
        Assert.Equal(AgentFileAccess.ReadOnly, lower.Environment!.Files);

        Assert.Throws<AgentRunConfigurationException>(() =>
            RunSections.Compose(lower, new AgentRunConfig { Resets = ["/environment/files"] }));
    }

    private static AgentEnvironmentSettings Resolve(EnvironmentSettings definition, EnvironmentSettings run) =>
        EnvironmentSettings.ForRun(definition, new AgentRunConfig { Environment = run });
}
