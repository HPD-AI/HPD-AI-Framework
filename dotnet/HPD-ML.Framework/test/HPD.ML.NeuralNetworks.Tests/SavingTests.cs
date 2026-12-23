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
        // What the build writes for the settings: how many bytes, their types and names, and the value.
        byte[] Settings(int size) => [.. Numbers(13), 8, .. "int size"u8, .. Numbers(size)];
        void Says(string expected, byte[] old, byte[] now) => Assert.Contains(expected, LoadError(model, Replace(old, now)));

        Says("which this program does not know. Reference the project", Text(type), Text("CustomerNet.LostNet"));
        Says("The settings after the class name of 'CustomerNet.ChurnNet' are not the ones", [.. Text(type), .. Settings(8)], [.. Text(type), .. Numbers(17), 8, .. "int size"u8, .. Numbers(8, 8)]);
        Says("The settings after the class name of 'CustomerNet.ChurnNet' are not the ones", [.. Text(type), .. Settings(8)], [.. Text(type), .. Numbers(0)]);
        Assert.DoesNotContain("malformed", LoadError(model, Replace([.. Text(type), .. Settings(8)], [.. Text(type), .. Numbers(0)])));
        Says("'hidden.weights' is [3, 9] now, but was saved as [3, 8]", [.. Text(type), .. Settings(8)], [.. Text(type), .. Settings(9)]);
        Says("was 'hiddex.weights', and now it is 'hidden.weights'", [.. Text("hidden.weights"), .. Numbers(2)], [.. Text("hiddex.weights"), .. Numbers(2)]);
        Says("must give [1, 2], but it gives [1, 1]", [.. Settings(8), .. Numbers(0, 1, 1)], [.. Settings(8), .. Numbers(0, 2, 1)]);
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
        int numbers = ((NetworkParameters)model.Parameters).Weights.Values.Sum(w => w.Length);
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
        byte[] bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^1]);
        Assert.Contains("ends too early", Assert.Throws<InvalidDataException>(() => Module.Load<PhotoNet>(path)).Message);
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
