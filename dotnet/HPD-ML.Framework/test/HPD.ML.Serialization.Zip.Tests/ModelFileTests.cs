namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Transforms;

public sealed class ModelFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("hpdml_model_").FullName;
    private string PathOf(string name) => Path.Combine(_directory, name);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static IModel Fitted(IDataHandle data) => ILearner.OneHotEncode("Colour").Fit(new LearnerInput(data));

    private static ZipSerializer WithTestCodecs()
    {
        var serializer = new ZipSerializer();
        serializer.RegisterParameterCodec(new TestParameterCodec());
        serializer.RegisterTransformCodec(new TestTransformCodec());
        return serializer;
    }

    [Fact]
    public void SaveThenLoad_GivesTheSameModel()
    {
        var data = Data.Table(30, seed: 5);
        var model = Fitted(data);

        model.Save(PathOf("model.zip"));

        RoundTrip.AssertSame(model, IModel.Load(PathOf("model.zip")), data);
        Assert.Equal([PathOf("model.zip")], Directory.GetFiles(_directory)); // and nothing temporary
    }

    [Fact]
    public void Save_WritesACompleteZipSerializerArchive()
    {
        Fitted(Data.Table(30, seed: 5)).Save(PathOf("model.zip"));

        using var file = File.OpenRead(PathOf("model.zip"));
        Assert.IsType<OneHotEncodeTransform>(new ZipSerializer().Load(new ZipFormat(), file).Transform);
    }

    [Fact]
    public void Save_ReplacesALongerFile()
    {
        File.WriteAllBytes(PathOf("model.zip"), new byte[100_000]);
        var data = Data.Table(30, seed: 5);
        var model = Fitted(data);

        model.Save(PathOf("model.zip"));

        RoundTrip.AssertSame(model, IModel.Load(PathOf("model.zip")), data);
    }

    [Fact]
    public void FailedSave_KeepsTheExistingFile()
    {
        var data = Data.Table(30, seed: 5);
        Fitted(data).Save(PathOf("model.zip"));
        var before = File.ReadAllBytes(PathOf("model.zip"));

        Assert.Throws<InvalidOperationException>(
            () => new Model(new TestTransform(), new TestParameters(), Contract: ByHand.Contract).Save(PathOf("model.zip")));

        Assert.Equal(before, File.ReadAllBytes(PathOf("model.zip")));
        Assert.Equal([PathOf("model.zip")], Directory.GetFiles(_directory));
    }

    [Fact]
    public void SaveThatCannotReplaceItsTarget_LeavesNothingBehind()
    {
        Directory.CreateDirectory(PathOf("taken"));

        Assert.ThrowsAny<Exception>(() => Fitted(Data.Table(30, seed: 5)).Save(PathOf("taken")));

        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void Save_FollowsALink_AndKeepsTheFileMode()
    {
        if (OperatingSystem.IsWindows()) return; // links need a privilege there, and files have no mode
        File.WriteAllText(PathOf("v1.zip"), "old");
        File.SetUnixFileMode(PathOf("v1.zip"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.CreateSymbolicLink(PathOf("current.zip"), PathOf("v1.zip"));

        Fitted(Data.Table(30, seed: 5)).Save(PathOf("current.zip"));

        Assert.NotNull(new FileInfo(PathOf("current.zip")).LinkTarget);
        Assert.IsType<OneHotEncodeTransform>(IModel.Load(PathOf("v1.zip")).Transform);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PathOf("v1.zip")));
    }

    [Fact]
    public void OwnCodecs_AreUsed()
    {
        new Model(new TestTransform("mine"), new TestParameters { Bias = 2 }, new DataSchema()).Save(PathOf("model.zip"), WithTestCodecs());

        var loaded = IModel.Load(PathOf("model.zip"), WithTestCodecs());

        Assert.Equal("mine", Assert.IsType<TestTransform>(loaded.Transform).Name);
        Assert.Equal(2, Assert.IsType<TestParameters>(loaded.Parameters).Bias);
        Assert.Throws<InvalidOperationException>(() => IModel.Load(PathOf("model.zip")));
    }

    [Fact]
    public void Load_RejectsAPartialModel()
    {
        using (var file = File.Create(PathOf("parameters.zip")))
            new ZipSerializer().Save(
                Fitted(Data.Table(30, seed: 5)), SaveContent.LearnedParameters, new ZipFormat(), file);

        Assert.Throws<InvalidOperationException>(() => IModel.Load(PathOf("parameters.zip")));
    }

    [Fact]
    public void Load_MissingFile_IsNamed()
        => Assert.Contains("nowhere.zip",
            Assert.Throws<FileNotFoundException>(() => IModel.Load(PathOf("nowhere.zip"))).Message);
}
