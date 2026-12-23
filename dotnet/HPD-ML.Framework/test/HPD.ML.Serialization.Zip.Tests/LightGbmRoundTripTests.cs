namespace HPD.ML.Serialization.Zip.Tests;

using System.IO.Compression;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM;

/// <summary>How the trees of a LightGBM model are stored.</summary>
public class LightGbmRoundTripTests
{
    [Fact]
    public void Trees_AreStoredOnce_AndSharedAfterLoading()
    {
        var model = Models.Trees(TreeEnsembleScoringTransform.OutputMode.Regression, 1);
        Assert.Same(model.Parameters, ((TreeEnsembleScoringTransform)model.Transform).Parameters);

        using var stream = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), stream);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            var components = archive.Entries.Where(e => e.FullName != "manifest.json").Select(e => e.Length).Order().ToList();
            Assert.Equal(2, components.Count);
            Assert.True(components[0] < 50, $"The transform takes {components[0]} bytes.");
        }

        stream.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), stream);
        Assert.Same(loaded.Parameters, Assert.IsType<TreeEnsembleScoringTransform>(loaded.Transform).Parameters);
    }
}
