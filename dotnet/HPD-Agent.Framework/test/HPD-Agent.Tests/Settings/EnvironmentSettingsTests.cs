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
        var config = new AgentConfig().UseEnvironment(e => e.On("box").In("gpu").Files("project").Files("docs", readOnly: true).Commands()
            .Use("db").Use("cache", "db").NoInternet());

        var json = JsonSerializer.SerializeToElement(config, HPDJsonContext.Default.AgentConfig).GetProperty("environment");

        Assert.Equal(
            """{"name":"box","sandbox":"gpu","files":{"docs":"readOnly","project":"readWrite"},"commands":true,"parts":["cache","db"],"internet":"blocked"}""",
            JsonSerializer.Serialize(json));
        Assert.Equal(config.Environment, Settings.FromJson<EnvironmentSettings>(json));
    }

    [Theory]
    [InlineData("""{"files":"all"}""")]
    [InlineData("""{"files":{"docs":"write"}}""")]
    [InlineData("""{"desktop":1}""")]
    [InlineData("""{"parts":"db"}""")]
    [InlineData("""{"parts":[""]}""")]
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

        var taken = Resolve(new() { Commands = true, Desktop = AgentPartChoice.Named("qa") },
            new() { Commands = false, Internet = AgentInternetAccess.Blocked, Desktop = AgentPartChoice.None });
        Assert.False(taken.Commands);
        Assert.Equal(AgentInternetAccess.Blocked, taken.Internet);
        Assert.Null(taken.Desktop!.Value.Name);

        // Taking the files away takes the commands with them, because a command can read files.
        Assert.False(Resolve(new() { Commands = true }, new() { Files = AgentFileAccess.None }).Commands);
    }

    [Fact]
    public void ARunKeepsOnlyThePartsItsAgentHas()
    {
        Assert.Equal<string>(["db"], Resolve(new() { Parts = ["db", "cache"] }, new() { Parts = ["db", "mail"] }).Parts!);
        Assert.Equal<string>(["db"], Resolve(new() { Parts = ["db"] }, new()).Parts!);
        Assert.Empty(Resolve(new() { Parts = ["db"] }, new() { Parts = [] }).Parts!);
        // A definition that names none gives none.
        Assert.Null(Resolve(new(), new() { Parts = ["db"] }).Parts);
    }

    [Fact]
    public void ARunCannotChooseADesktop() =>
        Assert.Throws<AgentRunConfigurationException>(() => Resolve(new(), new() { Desktop = AgentPartChoice.Named("qa") }));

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
