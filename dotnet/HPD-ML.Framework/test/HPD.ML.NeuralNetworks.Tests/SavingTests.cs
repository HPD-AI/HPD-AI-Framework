namespace HPD.ML.NeuralNetworks.Tests;

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

public class SavingTests
{
    private static readonly NetworkOptions Short = new() { Epochs = 2, Seed = 1 };

    // ── A second program ─────────────────────────────

    [Theory]
    [InlineData("customers")] // a pipeline, a layer and an optimizer from another project
    [InlineData("photos")]    // running averages and dropout
    [InlineData("reviews")]   // texts, and settings in the constructor
    public void AnotherProgram_ThatNeverMentionsTheNetwork_PredictsTheSame(string name)
    {
        using var builtIn = Engine.Use(new CpuEngine()); // the other program has no engine package, so both predict with this one
        var (model, data) = name switch
        {
            "customers" => (Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(8), options: Short with { Optimizer = () => new Momentum(0.02f) }))
                .Fit(Made.Customers(60, 1)), Made.Customers(40, seed: 9)),
            "photos" => (Fits.Photos(Short).Fit(Made.Photos(40, 1)), Made.Photos(20, seed: 9)),
            _ => (Fits.Reviews(Short).Fit(Made.Reviews(40, 1)), (IDataHandle)Made.Reviews(40, seed: 9))
        };
        string path = Path.GetTempFileName();
        try
        {
            model.Save(path);
            Assert.Equal(Made.Bits(model.Apply(data)), RunSecondProgram(path, name));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string RunSecondProgram(params string[] arguments)
    {
        // bin/<configuration>/<framework>, in the project beside this one
        var here = new DirectoryInfo(AppContext.BaseDirectory);
        const string Name = "HPD.ML.NeuralNetworks.SecondProgram";
        string program = Path.Combine(here.Parent!.Parent!.Parent!.Parent!.FullName, Name, "bin", here.Parent.Name, here.Name, Name + ".dll");

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", [program, .. arguments])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors.Result);
        return output.Trim();
    }

    // ── A network that changed since ─────────────────────────────

    /// <summary>Changes the bytes of the network in a saved model, as if it had been saved by an older class.</summary>
    private static string LoadError(IModel model, Func<byte[], byte[]> change)
    {
        string path = Path.GetTempFileName();
        try
        {
            model.Save(path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                var changed = 0;
                foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".bin")).ToList())
                {
                    using var stream = entry.Open();
                    var bytes = new MemoryStream();
                    stream.CopyTo(bytes);
                    byte[] after;
                    try { after = change(bytes.ToArray()); } catch (KeyNotFoundException) { continue; }
                    stream.SetLength(0);
                    stream.Write(after);
                    changed++;
                }
                Assert.Equal(1, changed);
            }
            return Assert.ThrowsAny<Exception>(() => IModel.Load(path)).ToString();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Func<byte[], byte[]> Replace(byte[] old, byte[] now) => bytes =>
    {
        int at = bytes.AsSpan().IndexOf(old);
        return at < 0 ? throw new KeyNotFoundException() : [.. bytes[..at], .. now, .. bytes[(at + old.Length)..]];
    };

    /// <summary>Strings are saved as their length and UTF-16.</summary>
    private static byte[] Text(string text) => [.. BitConverter.GetBytes(text.Length), .. Encoding.Unicode.GetBytes(text)];

    private static byte[] Numbers(params int[] numbers) => [.. numbers.SelectMany(BitConverter.GetBytes)];

    [Fact]
    public void ANetworkThatHasChanged_IsAClearError()
    {
        var model = Fits.Amounts(Short).Fit(Made.Amounts(10, 1)); // ChurnNet(8), 3 features
        string type = "CustomerNet.ChurnNet";
        void Says(string expected, byte[] old, byte[] now) => Assert.Contains(expected, LoadError(model, Replace(old, now)));

        Says("which this program does not know. Reference the project", Text(type), Text("CustomerNet.LostNet"));
        byte[] bias = BitConverter.GetBytes(((NetworkParameters)model.Parameters).Weights["output.bias"][0]);
        byte[] settings = new ChurnNet(8).Options();
        byte[] Settings(byte[] saved) => [.. Text(type), .. Numbers(saved.Length), .. saved];
        Says("The settings after the class name of 'CustomerNet.ChurnNet' are not the ones", Settings(settings), Settings([.. settings, .. settings]));
        Says("The settings after the class name of 'CustomerNet.ChurnNet' are not the ones", Settings(settings), Settings([]));
        Assert.DoesNotContain("malformed", LoadError(model, Replace(Settings(settings), Settings([]))));
        Says("'hidden.weights' is [3, 9] now, but was saved as [3, 8]", Settings(settings), Settings(new ChurnNet(9).Options()));
        Says("'output.bias' was saved as [1], but with 2 numbers", [.. Text("output.bias"), .. Numbers(1), .. bias], [.. Text("output.bias"), .. Numbers(2), .. bias, .. bias]);
        // After the name comes the format of the numbers, and then the sizes of the shape.
        byte[] format = [(byte)ElementType.Float32];
        Says("was 'hiddex.weights', and now it is 'hidden.weights'", [.. Text("hidden.weights"), .. format, .. Numbers(2)], [.. Text("hiddex.weights"), .. format, .. Numbers(2)]);
        Says("is saved as Int8 numbers", [.. Text("hidden.weights"), .. format, .. Numbers(2)], [.. Text("hidden.weights"), (byte)ElementType.Int8, .. Numbers(2)]);

        // Five classes, of which this network knows four.
        model = ILearner.NeuralNetwork("Kind", () => new PhotoNet(4), 4, Short, features: "Photo").Fit(Made.Photos(5, 1));
        byte[] photo = Text("Photo");
        Says("must give [1, 5], but it gives [1, 4]", [.. Numbers((int)Answer.Class, 4, 1), .. photo], [.. Numbers((int)Answer.Class, 5, 1), .. photo]);
    }

    /// <summary>The same class with one layer more or less, or that uses one it did not use.</summary>
    [Fact]
    public void AClassWithOtherLayers_IsAClearError() => WithFile(path =>
    {
        var data = Made.Amounts(5, 1);
        void SaveAs(bool has, bool uses)
        {
            (CodeOfChanging.HasExtra, CodeOfChanging.UsesExtra) = (has, uses);
            ILearner.NeuralNetwork("Amount", () => new Changing(), options: Short).Fit(data).Save(path);
        }
        string LoadAs(bool has, bool uses)
        {
            (CodeOfChanging.HasExtra, CodeOfChanging.UsesExtra) = (has, uses);
            return Assert.ThrowsAny<Exception>(() => IModel.Load(path)).ToString();
        }

        try
        {
            SaveAs(has: true, uses: true);
            Assert.Contains("number 3 of its weights was 'extra.weights', and now it is missing", LoadAs(has: false, uses: false));
            SaveAs(has: false, uses: false);
            Assert.Contains("number 3 of its weights was missing, and now it is 'extra.weights'", LoadAs(has: true, uses: true));
            SaveAs(has: true, uses: false);
            Assert.Contains("it now uses 'extra.weights', which was not used and not saved", LoadAs(has: true, uses: true));

            new Changing().Save(path);
            (CodeOfChanging.HasExtra, CodeOfChanging.UsesExtra) = (false, false);
            Assert.Contains("number 3 of its weights is 'nothing' now, but was 'extra.weights'", Assert.Throws<InvalidDataException>(() => Module.Load<Changing>(path)).Message);
        }
        finally
        {
            (CodeOfChanging.HasExtra, CodeOfChanging.UsesExtra) = (false, false);
        }
    });

    [Fact]
    public void ALayerWithTwoNames_StaysOneLayer()
    {
        var data = Made.Amounts(30, 1);
        ILearner Learner() => ILearner.NeuralNetwork("Amount", () => new Tied(), options: Short);
        var model = Learner().Fit(data);
        var weights = ((NetworkParameters)model.Parameters).Weights;
        Assert.Equal(weights["first.weights"], weights["again.weights"]);

        var loaded = Fits.SaveAndLoad(model);
        Assert.Equal(Made.Bits(model.Apply(data)), Made.Bits(loaded.Apply(data)));
        Assert.Equal(Made.Bits(Learner().Fit(data, from: model).Apply(data)), Made.Bits(Learner().Fit(data, from: loaded).Apply(data)));
    }

    [Fact]
    public void TheWeightsOfAModel_CannotBeChanged()
    {
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        foreach (var weights in new[] { model, Fits.SaveAndLoad(model) }.Select(m => ((NetworkParameters)m.Parameters).Weights))
        {
            Assert.Throws<NotSupportedException>(() => ((IList<float>)weights["output.bias"])[0] = 5);
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, IReadOnlyList<float>>)weights)["output.bias"] = [5]);
        }
    }

    /// <summary>Two projects may each have a class of the same name, and their registrations run at start-up.</summary>
    [Fact]
    public void ANameThatTwoNetworksHave_IsAnError_OnlyWhenItIsLoaded()
    {
        ModuleTypes.Add("Shared.Net", _ => new Linear());
        ModuleTypes.Add("Shared.Net", _ => new SizeOfError());
        Assert.Contains("two projects of this program define a class of that name",
            Assert.Throws<InvalidOperationException>(() => ModuleTypes.Create("Shared.Net", [])).Message);

        // Registering the same one again is not a clash.
        Func<BinaryReader, Module> create = _ => new Linear();
        ModuleTypes.Add("Mine.Net", create);
        ModuleTypes.Add("Mine.Net", create);
        Assert.IsType<Linear>(ModuleTypes.Create("Mine.Net", []));
    }

    [Fact]
    public void WeightsAreStoredOnce()
    {
        var model = Fits.Photos(Short).Fit(Made.Photos(20, 1));
        int numbers = ((NetworkParameters)model.Parameters).Weights.Values.Sum(w => w.Count);
        string path = Path.GetTempFileName();
        try
        {
            model.Save(path);
            using var zip = ZipFile.OpenRead(path);
            Assert.InRange(zip.Entries.Sum(e => e.Length), numbers * 4, numbers * 4 + 3000);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ── A network without a pipeline ─────────────────────────────

    private static void WithFile(Action<string> use)
    {
        string path = Path.GetTempFileName();
        try
        {
            use(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ANetworkAlone_CanBeSavedAndLoaded_WithItsStates() => WithFile(path =>
    {
        var network = new PhotoNet(3);
        var photos = new Values([.. Made.Read<float[]>(Made.Photos(4, 1), "Photo").SelectMany(p => p)], 4, 1, 12, 12);
        new Step(x => [network.Forward(x[0])]).Run(photos);
        network.Save(path);
        var loaded = Module.Load<PhotoNet>(path);

        float[] Predict(PhotoNet n) => new Step(x => [n.Forward(x[0])], training: false).Run(photos)[0].Data;
        Assert.Equal(Predict(network), Predict(loaded));
        Assert.NotEqual(Predict(network), Predict(new PhotoNet(3)));

        Assert.Contains("holds a CustomerNet.PhotoNet, not a ChurnNet", Assert.Throws<InvalidDataException>(() => Module.Load<ChurnNet>(path)).Message);
    });

    [Fact]
    public void ADamagedFile_IsOneClearError() => WithFile(path =>
    {
        var network = new ReviewNet(12, 2);
        new Step(x => [network.Forward(x[0])]).Run(new Values([1, 2, 3, 0], 1, 4));
        network.Save(path);
        byte[] bytes = File.ReadAllBytes(path);
        int name = "hpd-ml-network-1".Length + 1; // another one there makes it a file of another kind

        void IsDamaged(byte[] changed)
        {
            File.WriteAllBytes(path, changed);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Contains("is damaged", Assert.Throws<InvalidDataException>(() => Module.Load<ReviewNet>(path)).Message);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        }

        for (int i = name; i < bytes.Length; i++)
        {
            byte[] changed = [.. bytes];
            changed[i] ^= 0x7F;
            IsDamaged(changed);
        }
        IsDamaged(bytes[..^1]);
        IsDamaged(bytes[..name]);
        IsDamaged([.. bytes, 0]);
    });

    [Fact]
    public void AFileOfAnotherKind_IsNotANetwork() => WithFile(path =>
    {
        Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Save(path);
        Assert.Contains("IModel.Load", Assert.Throws<InvalidDataException>(() => Module.Load<ChurnNet>(path)).Message);
        File.WriteAllBytes(path, []);
        Assert.Throws<InvalidDataException>(() => Module.Load<ChurnNet>(path));
    });
}
