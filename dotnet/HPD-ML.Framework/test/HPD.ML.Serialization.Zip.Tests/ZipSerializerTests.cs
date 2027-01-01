namespace HPD.ML.Serialization.Zip.Tests;

using System.IO.Compression;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks;
using HPD.ML.Evaluation;

public class ZipSerializerTests
{
    private static ZipSerializer CreateSerializer()
    {
        var serializer = new ZipSerializer();
        serializer.RegisterParameterCodec(new TestParameterCodec());
        serializer.RegisterTransformCodec(new TestTransformCodec());
        return serializer;
    }

    private static IModel CreateTestModel(double[] weights, double bias)
        => new Model(new TestTransform(), new TestParameters { Weights = weights, Bias = bias }, new DataSchema());

    private static MemoryStream Save(IModel model, SaveContent content = SaveContent.All, ZipSerializer? serializer = null)
    {
        var stream = new MemoryStream();
        (serializer ?? CreateSerializer()).Save(model, content, new ZipFormat(), stream);
        stream.Position = 0;
        return stream;
    }

    private static Manifest ReadManifest(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        using var manifest = archive.GetEntry("manifest.json")!.Open();
        return JsonSerializer.Deserialize(manifest, ManifestJsonContext.Default.Manifest)!;
    }

    private static string[] EntryNames(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return [.. archive.Entries.Select(e => e.FullName).Order()];
    }

    // ── Save/Load Round-Trip ────────────────────────────────

    [Fact]
    public void SaveAndLoad_AllContent_RoundTrips()
    {
        var model = new Model(new TestTransform("mine"), new TestParameters { Weights = [1.0, 2.0, 3.0], Bias = 0.5 }, Contract: ByHand.Contract);

        var loaded = CreateSerializer().Load(new ZipFormat(), Save(model));

        var loadedParams = Assert.IsType<TestParameters>(loaded.Parameters);
        Assert.Equal([1.0, 2.0, 3.0], loadedParams.Weights);
        Assert.Equal(0.5, loadedParams.Bias);
        Assert.Equal("mine", Assert.IsType<TestTransform>(loaded.Transform).Name);
    }

    [Fact]
    public void SaveAndLoad_ParametersOnly_RoundTrips()
    {
        var stream = Save(CreateTestModel([4.0, 5.0], -1.0), SaveContent.LearnedParameters);

        var loadedParams = Assert.IsType<TestParameters>(CreateSerializer().LoadParameters(new ZipFormat(), stream));
        Assert.Equal([4.0, 5.0], loadedParams.Weights);
        Assert.Equal(-1.0, loadedParams.Bias);
    }

    [Fact]
    public void SaveAndLoad_NetworkParameters_RoundTripsWithoutExplicitRegistration()
    {
        var model = Models.NeuralNetwork();
        var original = (NetworkParameters)model.Parameters;

        var stream = Save(model, SaveContent.LearnedParameters, new ZipSerializer());

        var loaded = Assert.IsType<NetworkParameters>(new ZipSerializer().LoadParameters(new ZipFormat(), stream));
        Assert.Equal(["hidden.weights", "hidden.bias", "output.weights", "output.bias"], loaded.Weights.Keys);
        Assert.Equal(original.Weights, loaded.Weights);
    }

    // ── Partial artifacts are never complete models ─────────

    [Fact]
    public void Load_ParametersOnly_Throws()
    {
        var stream = Save(CreateTestModel([1.0], 0.0), SaveContent.LearnedParameters);

        var ex = Assert.Throws<InvalidOperationException>(() => CreateSerializer().Load(new ZipFormat(), stream));
        Assert.Contains("without the model's transform", ex.Message);
        Assert.Contains(nameof(ISerializer.LoadParameters), ex.Message);

        stream.Position = 0;
        Assert.Throws<InvalidOperationException>(() => CreateSerializer().LoadTransform(new ZipFormat(), stream));
    }

    [Fact]
    public void Load_TopologyOnly_Throws_AndLoadTransformReturnsIt()
    {
        var model = new Model(new TestTransform("mine"), new TestParameters(), Contract: ByHand.Contract);
        var stream = Save(model, SaveContent.PipelineTopology);

        var ex = Assert.Throws<InvalidOperationException>(() => CreateSerializer().Load(new ZipFormat(), stream));
        Assert.Contains("without the model's learned parameters", ex.Message);
        Assert.Contains(nameof(ISerializer.LoadTransform), ex.Message);

        stream.Position = 0;
        Assert.Throws<InvalidOperationException>(() => CreateSerializer().LoadParameters(new ZipFormat(), stream));

        stream.Position = 0;
        Assert.Equal("mine", Assert.IsType<TestTransform>(CreateSerializer().LoadTransform(new ZipFormat(), stream)).Name);
    }

    [Fact]
    public void LoadParameters_FromCompleteModel_DoesNotNeedTheTransformCodec()
    {
        var stream = Save(CreateTestModel([1.0], 2.0));
        var serializer = new ZipSerializer();
        serializer.RegisterParameterCodec(new TestParameterCodec());

        Assert.Equal(2.0, Assert.IsType<TestParameters>(serializer.LoadParameters(new ZipFormat(), stream)).Bias);
    }

    // ── ZIP Archive Structure ───────────────────────────────

    [Fact]
    public void Save_AllContent_ContainsExpectedEntries()
        => Assert.Equal(
            ["components/0.bin", "components/1.bin", "manifest.json"],
            EntryNames(Save(CreateTestModel([1.0], 0.0))));

    [Fact]
    public void Save_ParametersOnly_NoTopologyEntries()
    {
        var stream = Save(CreateTestModel([1.0], 0.0), SaveContent.LearnedParameters);
        Assert.Equal(["components/0.bin", "manifest.json"], EntryNames(new MemoryStream(stream.ToArray())));

        var manifest = ReadManifest(stream);
        Assert.Null(manifest.Transform);
        Assert.Equal("parameters", Assert.Single(manifest.Components!)!.Kind);
    }

    // ── Manifest Correctness ────────────────────────────────

    [Fact]
    public void Save_ManifestHasCorrectContent()
    {
        var before = DateTime.UtcNow;
        var manifest = ReadManifest(Save(CreateTestModel([1.0, 2.0], 0.5)));

        Assert.Equal("hpd-ml-zip", manifest.FormatId);
        Assert.Equal(4, manifest.FormatVersion);
        Assert.InRange(manifest.SavedAtUtc, before, DateTime.UtcNow);
        Assert.Equal(2, manifest.Components!.Count);
        var transform = manifest.Components[manifest.Transform!.Value]!;
        Assert.Equal(("transform", "test.transform", 1), (transform.Kind, transform.TypeId, transform.Version));
        var parameters = manifest.Components[manifest.Parameters!.Value]!;
        Assert.Equal(("parameters", "test.parameters", 1), (parameters.Kind, parameters.TypeId, parameters.Version));
    }

    // ── What cannot be saved leaves the destination untouched ──

    private sealed class UnknownParameters : ILearnedParameters;

    private sealed class CustomFormat(string id) : ISerializationFormat
    {
        public string FormatId => id;
        public bool SupportsContent(SaveContent content) => true;
    }

    private static string AssertRefused<TException>(IModel model, SaveContent content = SaveContent.All, ISerializationFormat? format = null)
        where TException : Exception
    {
        using var stream = new MemoryStream();
        stream.Write([1, 2, 3]);
        var ex = Assert.Throws<TException>(() => new ZipSerializer().Save(model, content, format ?? new ZipFormat(), stream));
        Assert.Equal([1, 2, 3], stream.ToArray());
        return ex.Message;
    }

    [Fact]
    public void Save_UnknownParameters_ThrowsBeforeWriting()
    {
        string message = AssertRefused<InvalidOperationException>(
            new Model(new ColumnCopyTransform("a", "b"), new UnknownParameters(), Contract: ByHand.Contract));
        Assert.Contains(nameof(UnknownParameters), message);
        Assert.Contains(nameof(ZipSerializer.RegisterParameterCodec), message);
    }

    [Fact]
    public void Save_UnknownTransformDeepInAPipeline_ThrowsBeforeWriting()
    {
        var pipeline = TransformComposer.Compose(
            new ColumnCopyTransform("a", "b"),
            TransformComposer.Compose(new ColumnCopyTransform("b", "c"), new TestTransform()));
        string message = AssertRefused<InvalidOperationException>(new Model(pipeline, new LinearModelParameters([1], 0), Contract: ByHand.Contract));
        Assert.Contains(nameof(TestTransform), message);
        Assert.Contains(nameof(ZipSerializer.RegisterTransformCodec), message);
    }

    [Fact]
    public void Save_LambdaTransform_ThrowsBeforeWriting()
    {
        string message = AssertRefused<InvalidOperationException>(
            new Model(new LambdaTransform(r => r, s => s), new LinearModelParameters([1], 0), Contract: ByHand.Contract));
        Assert.Contains(nameof(LambdaTransform), message);
        Assert.Contains("delegates", message);
    }

    [Fact]
    public void Save_MetricsTransform_ThrowsBeforeWriting()
    {
        string message = AssertRefused<InvalidOperationException>(
            new Model(ITransform.BinaryClassificationMetrics(), new LinearModelParameters([1], 0), Contract: ByHand.Contract));
        Assert.Contains(nameof(BinaryClassificationMetricsTransform), message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(7)]
    public void Save_UnsupportedContent_ThrowsBeforeWriting(int content)
        => AssertRefused<ArgumentException>(
            new Model(new ColumnCopyTransform("a", "b"), new LinearModelParameters([1], 0), Contract: ByHand.Contract), (SaveContent)content);

    [Fact]
    public void AnotherFormat_IsRefused()
    {
        var model = new Model(new ColumnCopyTransform("a", "b"), new LinearModelParameters([1], 0), Contract: ByHand.Contract);
        Assert.Contains("'onnx'", AssertRefused<ArgumentException>(model, format: new CustomFormat("onnx")));
        Assert.Throws<ArgumentException>(() => new ZipSerializer().Load(new CustomFormat("onnx"), Save(model)));
    }

    // ── Error Handling ──────────────────────────────────────

    /// <summary>Rewrites one entry of a valid archive. A null result removes it.</summary>
    private static MemoryStream Tamper(IModel model, string entryName, Func<byte[], byte[]?> change)
    {
        var stream = new MemoryStream();
        stream.Write(Save(model).ToArray());
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry(entryName)!;
            using var content = new MemoryStream();
            using (var source = entry.Open())
                source.CopyTo(content);
            entry.Delete();
            if (change(content.ToArray()) is { } changed)
                using (var target = archive.CreateEntry(entryName).Open())
                    target.Write(changed);
        }
        stream.Position = 0;
        return stream;
    }

    private static Func<byte[], byte[]?> Replace(string oldText, string newText) => bytes =>
    {
        string json = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains(oldText, json);
        return System.Text.Encoding.UTF8.GetBytes(json.Replace(oldText, newText));
    };

    private static string LoadError(Stream stream)
        => Assert.Throws<InvalidOperationException>(() => CreateSerializer().Load(new ZipFormat(), stream)).Message;

    [Fact]
    public void Load_MissingManifest_Throws()
    {
        var serializer = CreateSerializer();

        // Create empty ZIP
        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            // empty
        }

        zipStream.Position = 0;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            serializer.Load(new ZipFormat(), zipStream));
        Assert.Contains("missing manifest.json", ex.Message);
    }

    [Theory]
    [InlineData("""{"formatId":"wrong-format","formatVersion":2}""")]
    [InlineData("""{"formatId":"hpd-ml-zip-v1","schemaVersion":1,"content":7,"parameterType":"NeuralNetworkParameters"}""")] // the old layout
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":1}""")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":5,"components":"laid out in some future way"}""")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":2}""")] // from before models said what they take
    [InlineData("{}")]
    public void Load_WrongFormat_Throws(string manifest)
    {
        var stream = Tamper(CreateTestModel([1.0], 0.0), "manifest.json", _ => System.Text.Encoding.UTF8.GetBytes(manifest));
        Assert.Contains("Unsupported format", LoadError(stream));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":4}""")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":4,"transform":0,"parameters":0,"components":[]}""")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":4,"transform":-1,"parameters":0,"components":[null]}""")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":4,"transform":0,"parameters":0,"components":[null]}""")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":4,"transform":0,"parameters":0,"components":[{"kind":"transform"}]}""")]
    [InlineData("""{"formatId":"hpd-ml-zip","formatVersion":4,"transform":0,"parameters":0,"components":[{"kind":"parameters","typeId":"test.parameters","version":1}]}""")]
    public void Load_MalformedManifest_Throws(string manifest)
    {
        var stream = Tamper(CreateTestModel([1.0], 0.0), "manifest.json", _ => System.Text.Encoding.UTF8.GetBytes(manifest));
        Assert.Contains("manifest.json is malformed", LoadError(stream));
    }

    [Theory]
    [InlineData("components/0.bin")]
    [InlineData("components/1.bin")]
    public void Load_MissingComponentEntry_Throws(string entry)
        => Assert.Contains($"missing {entry}", LoadError(Tamper(CreateTestModel([1.0], 0.0), entry, _ => null)));

    [Fact]
    public void Load_TruncatedComponent_Throws()
    {
        var model = new Model(new TestTransform("a name"), new TestParameters { Weights = [1, 2, 3], Bias = 4 }, Contract: ByHand.Contract);
        for (int length = 0; length < 36; length++)
            Assert.Contains("components/1.bin ('test.parameters') is malformed",
                LoadError(Tamper(model, "components/1.bin", bytes =>
                {
                    Assert.Equal(36, bytes.Length);
                    return bytes[..length];
                })));
    }

    /// <summary>Whatever length an entry is cut to, the error is ours, never a stray one from inside a codec.</summary>
    [Fact]
    public void Load_TruncatedBuiltInComponents_Throw()
    {
        foreach (var model in new[] { Models.NeuralNetwork(), Models.Trees(LightGBM.TreeEnsembleScoringTransform.OutputMode.Regression, 1) })
        {
            using var archive = new ZipArchive(Save(model), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries.Where(e => e.FullName != "manifest.json"))
                for (int length = 0; length < entry.Length; length++)
                    Assert.Contains($"{entry.FullName} (", LoadError(Tamper(model, entry.FullName, bytes => bytes[..length])));
        }
    }

    [Fact]
    public void Load_TrailingData_Throws()
        => Assert.Contains("unread data",
            LoadError(Tamper(CreateTestModel([1.0], 0.0), "components/0.bin", bytes => [.. bytes, 0])));

    [Fact]
    public void Load_AnotherCodecVersion_Throws()
    {
        string message = LoadError(Tamper(CreateTestModel([1.0], 0.0), "manifest.json", Replace("\"version\": 1", "\"version\": 9")));
        Assert.Contains("version 9 of 'test.transform'", message);
        Assert.Contains("reads version 1", message);
    }

    [Fact]
    public void Load_UndefinedEnumValue_Throws()
    {
        var model = new Model(new TimeSeries.IidSpikeDetector("a"), new TestParameters(), Contract: ByHand.Contract);
        Assert.Contains("77 is not a value of", LoadError(Tamper(model, "components/0.bin", bytes => [.. bytes[..^8], 77, 0, 0, 0, .. bytes[^4..]])));
    }

    [Fact]
    public void Load_UnregisteredParameterType_Throws()
    {
        // Save with a codec, then load without it
        var stream = Save(CreateTestModel([1.0], 0.0), SaveContent.LearnedParameters);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            new ZipSerializer().LoadParameters(new ZipFormat(), stream));
        Assert.Contains("'test.parameters', which is not registered", ex.Message);
    }

    [Fact]
    public void Load_UnregisteredTransformType_Throws()
    {
        var stream = Save(CreateTestModel([1.0], 0.0));

        var ex = Assert.Throws<InvalidOperationException>(() => new ZipSerializer().Load(new ZipFormat(), stream));
        Assert.Contains("'test.transform', which is not registered", ex.Message);
    }

    [Fact]
    public void Load_CorruptedZip_Throws()
    {
        var serializer = CreateSerializer();
        using var stream = new MemoryStream([0x00, 0x01, 0x02, 0x03]);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            serializer.Load(new ZipFormat(), stream));
        Assert.Contains("not a ZIP archive", ex.Message);
    }

    [Fact]
    public void Load_TruncatedZip_Throws()
        => LoadError(new MemoryStream(Save(CreateTestModel([1.0], 0.0)).ToArray()[..^30]));

    // ── Weight arrays ───────────────────────────────────────

    [Fact]
    public void SaveAndLoad_EmptyWeights_RoundTrips()
    {
        var loaded = CreateSerializer().Load(new ZipFormat(), Save(CreateTestModel([], 0.0)));
        var loadedParams = Assert.IsType<TestParameters>(loaded.Parameters);
        Assert.Empty(loadedParams.Weights);
        Assert.Equal(0.0, loadedParams.Bias);
    }

    [Fact]
    public void SaveAndLoad_LargeWeightArray_RoundTrips()
    {
        var weights = new double[10_000];
        for (int i = 0; i < weights.Length; i++)
            weights[i] = i * 0.001;

        var loaded = CreateSerializer().Load(new ZipFormat(), Save(CreateTestModel(weights, -99.9)));
        var loadedParams = Assert.IsType<TestParameters>(loaded.Parameters);
        Assert.Equal(weights, loadedParams.Weights);
        Assert.Equal(-99.9, loadedParams.Bias);
    }

    // ── Registration ────────────────────────────────────────

    [Fact]
    public void Register_Twice_Throws()
    {
        var serializer = CreateSerializer();
        var ex = Assert.Throws<InvalidOperationException>(() => serializer.RegisterParameterCodec(new TestParameterCodec()));
        Assert.Contains("'test.parameters' is already registered", ex.Message);
        ex = Assert.Throws<InvalidOperationException>(() => serializer.RegisterTransformCodec(new TestTransformCodec()));
        Assert.Contains("'test.transform' is already registered", ex.Message);
    }

    [Fact]
    public void Register_BuiltInId_Throws()
        => Assert.Throws<InvalidOperationException>(() =>
            new ZipSerializer().RegisterParameterCodec(new TestParameterCodec("hpd.ml.linear-parameters")));

    // ── Composition ─────────────────────────────────────────

    [Fact]
    public void SaveAndLoad_ComposedTransform_KeepsOrderAndNesting()
    {
        // As a user composes it, not through the constructor
        var pipeline = TransformComposer.Compose(
            new TestTransform("1"),
            TransformComposer.Compose(new TestTransform("2"), new TestTransform("3")),
            new TestTransform("4"));

        var loaded = CreateSerializer().Load(new ZipFormat(), Save(new Model(pipeline, new TestParameters(), Contract: ByHand.Contract)));

        var outer = Assert.IsType<ComposedTransform>(loaded.Transform).Transforms;
        Assert.Equal(3, outer.Count);
        Assert.Equal("1", Assert.IsType<TestTransform>(outer[0]).Name);
        var inner = Assert.IsType<ComposedTransform>(outer[1]).Transforms;
        Assert.Equal(["2", "3"], inner.Select(t => Assert.IsType<TestTransform>(t).Name));
        Assert.Equal("4", Assert.IsType<TestTransform>(outer[2]).Name);
    }

    [Fact]
    public void SaveAndLoad_SharedParameters_AreStoredOnceAndStayShared()
    {
        var parameters = new LinearModelParameters([1, 2], 3);
        var model = new Model(
            TransformComposer.Compose(new LinearScoringTransform(parameters), new CalibratorTransform(-1, 0)), parameters, Contract: ByHand.Contract);

        var stream = Save(model);
        Assert.Single(ReadManifest(new MemoryStream(stream.ToArray())).Components!, c => c!.Kind == "parameters");

        var loaded = CreateSerializer().Load(new ZipFormat(), stream);
        var scoring = Assert.IsType<LinearScoringTransform>(Assert.IsType<ComposedTransform>(loaded.Transform).Transforms[0]);
        Assert.Same(loaded.Parameters, scoring.Parameters);
    }
}
