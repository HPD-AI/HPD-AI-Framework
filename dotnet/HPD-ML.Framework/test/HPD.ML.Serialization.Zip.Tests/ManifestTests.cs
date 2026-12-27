namespace HPD.ML.Serialization.Zip.Tests;

using System.Text.Json;

public class ManifestTests
{
    [Fact]
    public void Defaults_ClaimNothing()
    {
        var manifest = new Manifest();
        Assert.Null(manifest.FormatId);
        Assert.Equal(0, manifest.FormatVersion);
        Assert.Null(manifest.Transform);
        Assert.Null(manifest.Parameters);
        Assert.Null(manifest.Components);
    }

    [Fact]
    public void Json_RoundTrips()
    {
        var manifest = new Manifest
        {
            FormatId = "hpd-ml-zip",
            FormatVersion = 2,
            SavedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Transform = 1,
            Parameters = 0,
            Components =
            [
                new ManifestComponent { Kind = "parameters", TypeId = "test.parameters", Version = 1 },
                new ManifestComponent { Kind = "transform", TypeId = "test.transform", Version = 3 }
            ]
        };

        string json = JsonSerializer.Serialize(manifest, ManifestJsonContext.Default.Manifest);
        var loaded = JsonSerializer.Deserialize(json, ManifestJsonContext.Default.Manifest)!;

        Assert.Contains("\"formatId\": \"hpd-ml-zip\"", json);
        Assert.Equal(2, loaded.FormatVersion);
        Assert.Equal(manifest.SavedAtUtc, loaded.SavedAtUtc);
        Assert.Equal(1, loaded.Transform);
        Assert.Equal(0, loaded.Parameters);
        Assert.Equal(2, loaded.Components!.Count);
        Assert.Equal("transform", loaded.Components[1]!.Kind);
        Assert.Equal("test.transform", loaded.Components[1]!.TypeId);
        Assert.Equal(3, loaded.Components[1]!.Version);
    }
}
