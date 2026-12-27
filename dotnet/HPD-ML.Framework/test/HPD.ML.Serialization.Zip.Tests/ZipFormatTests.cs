namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;

public class ZipFormatTests
{
    [Fact]
    public void FormatId_ReturnsExpected()
    {
        var format = new ZipFormat();
        Assert.Equal("hpd-ml-zip", format.FormatId);
    }

    [Theory]
    [InlineData(SaveContent.LearnedParameters)]
    [InlineData(SaveContent.PipelineTopology)]
    [InlineData(SaveContent.All)]
    public void SupportsContent_AllFlags(SaveContent content)
    {
        var format = new ZipFormat();
        Assert.True(format.SupportsContent(content));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)] // was InferenceState, which could be saved but never loaded
    [InlineData(7)]
    public void SupportsContent_RejectsAnythingElse(int content)
        => Assert.False(new ZipFormat().SupportsContent((SaveContent)content));
}
