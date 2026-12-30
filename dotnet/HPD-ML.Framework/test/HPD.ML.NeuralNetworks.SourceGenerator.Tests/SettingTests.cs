using System.Reflection;

namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>A network is created again from the settings that were saved.</summary>
public class SettingTests
{
    private const string Pass = "protected override Tensor Compute(Tensor x) => x;";

    [Theory]
    [InlineData("int a, float b, double c, bool d, string e", 3, 0.5f, 0.25, true, "héllo \"x\"")]
    [InlineData("long a, short b, byte c, ulong d, uint e, ushort f, sbyte g", 1L << 40, (short)-3, (byte)4, ulong.MaxValue, 7u, (ushort)8, (sbyte)-1)]
    [InlineData("int @class, int @event = 4, int hidden = 5", 3, 4, 5)]
    public void EverySettingComesBack(string parameters, params object[] values)
    {
        string names = string.Join(", ", parameters.Split(", ").Select(p => p.Split(' ')[1]));
        var network = Build.Good($$"""
            public partial class Net({{parameters}}) : Module
            {
                readonly Dense hidden = new(1);
                public string Given { get; } = string.Join('|', new object[] { {{names}} });
                {{Pass}}
            }
            """).Create("Net", values);
        Assert.Equal(string.Join('|', values), Given(network));
        Assert.Equal(Given(network), Given(network.Again()));
    }

    private static object? Given(Module network) => network.GetType().GetProperty("Given")!.GetValue(network);

    [Fact]
    public void AMoneySettingComesBack()
        => Assert.Equal(1.10m, Given(Build.Good($"public partial class Net(decimal a) : Module {{ public decimal Given {{ get; }} = a; {Pass} }}").Create("Net", 1.10m).Again()));

    [Fact]
    public void AFieldWithTheNameOfItsSettingDoesNotReplaceIt() => Assert.Equal(6, Given(Build.Good(
        $"public partial class Net(int size) : Module {{ readonly int size = size * 2; public int Given => size; {Pass} }}").Create("Net", 3).Again()));

    [Fact]
    public void ASettingThatTheClassChangesIsSavedAsItWasGiven()
    {
        var network = Build.Good($"public partial class Net(int size) : Module {{ readonly int start = size + 0; public int Given => start; public void Grow() => size++; {Pass} }}").Create("Net", 3);
        network.GetType().GetMethod("Grow")!.Invoke(network, null);
        Assert.Equal(3, Given(network.Again()));
    }

    [Fact]
    public void ASecondConstructorPassesItsValuesOn() => Assert.Equal(20, Given(Build.Good(
        $"public partial class Net(int size) : Module {{ public Net(string text) : this(text.Length * 10) {{ }} public int Given {{ get; }} = size; {Pass} }}").Create("Net", "ab").Again()));

    [Fact]
    public void APrivateConstructorWithoutSettingsIsFine() => Assert.NotNull(((Module)Build.Good(
        $"public partial class Net : Module {{ private Net() {{ }} public static Net Create() => new(); {Pass} }}").Load().GetType("Net")!.GetMethod("Create", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, null)!).Again());

    [Theory]
    [InlineData("Dense [|layer|]", "layer", "Dense")]
    [InlineData("Func<Tensor, Tensor> [|then|]", "then", "Func<Tensor, Tensor>")]
    [InlineData("DayOfWeek [|day|]", "day", "DayOfWeek")]
    [InlineData("int size, int? [|more|] = null", "more", "int?")]
    [InlineData("string? [|name|] = null", "name", "string?")]
    [InlineData("params int[] [|sizes|]", "sizes", "int[]")]
    [InlineData("char [|letter|]", "letter", "char")]
    public void ASettingThatCannotBeSavedIsAnError(string parameters, string name, string type) => Assert.Equal(
        $"'Net' cannot be saved, because its parameter '{name}' is of type {type}. Use a number, text or true/false.",
        Build.Bad("HPDNN002", $"public partial class Net({parameters}) : Module {{ readonly Dense hidden = new(1); protected override Tensor Compute(Tensor x) => Hidden(x); }}"));

    [Theory]
    [InlineData("readonly Dense hidden; public [|Net|](int size, float rate) => hidden = new(size);", "int size, float rate")]
    [InlineData("readonly Dense hidden; public Net() : this(3) { } public [|Net|](int size) => hidden = new(size);", "int size")]
    [InlineData("readonly Dense hidden = new(3); public int [|Size|] { get; set; } = 3;", "int size")]
    [InlineData("readonly Dense hidden = new(3); public bool [|Deep|] { get; init; }", "bool deep")]
    [InlineData("readonly Dense hidden = new(3); internal float [|_rate|] = 1;", "float rate")]
    [InlineData("readonly Dense hidden = new(3); public required string [|Text|] { get; set; }", "string text")]
    public void SettingsInAnotherPlaceAreAnError(string body, string example) => Assert.Equal(
        $"Write the settings of 'Net' after its name, as in 'partial class Net({example}) : Module', so that they can be saved",
        Build.Bad("HPDNN003", $"public partial class Net : Module {{ {body} protected override Tensor Compute(Tensor x) => Hidden(x); }}"));

    [Theory]
    [InlineData("int calls; public int Calls => calls; public void Reset() => calls = 0;")]
    [InlineData("public int Size { get; } = 3; public int Rows { get; private set; }")]
    [InlineData("public const int Size = 3; public static int Total { get; set; }")]
    [InlineData("public Action? Done { get; set; }")]
    [InlineData("public float[] Scale { get; init; } = [1]; public string Text => $\"{Scale[0]}\";")]
    [InlineData("Tensor? last; public Tensor? Last { get => last; set => last = value; } protected override Tensor Loss(Tensor p, Tensor t) => p * Last!;")]
    [InlineData("int calls; protected override Tensor Loss(Tensor p, Tensor t) { calls++; return p * calls; }")]
    [InlineData("readonly int size; public Net() { size = 3; } protected override Tensor Loss(Tensor p, Tensor t) => p * size;")]
    [InlineData("int layers; readonly Weight[] all; public Net() { all = [Make(), Make()]; } Weight Make() { layers++; return new(); } protected override Tensor Loss(Tensor p, Tensor t) => p * layers;")]
    public void OtherMembersAreNotSettings(string body) => Build.Good($"public partial class Net : Module {{ {body} {Pass} }}");

    // ---- Values that a loaded model would not have

    [Theory]
    [InlineData("public float[] [|Scale|] { get; init; } = [1]; protected override Tensor Compute(Tensor x) => x * Scale[0];", "Scale")]
    [InlineData("public Func<Tensor, Tensor> [|Act|] { get; init; } = Relu; protected override Tensor Compute(Tensor x) => Act(x);", "Act")]
    [InlineData("internal DayOfWeek [|day|] = DayOfWeek.Monday; protected override Tensor Compute(Tensor x) => x * (int)day;", "day")]
    [InlineData("public int? [|More|] { get; set; } protected override Tensor Compute(Tensor x) => x * (More ?? 1);", "More")]
    [InlineData("public static float [|rate|] = 1; protected override Tensor Compute(Tensor x) => x * rate;", "rate")]
    // Read in the loss, in a lambda, or by a method or property that the network uses.
    [InlineData("public float[] [|Scale|] { get; set; } = [1]; protected override Tensor Compute(Tensor x) => x; protected override Tensor Loss(Tensor p, Tensor t) => p * Scale[0];", "Scale")]
    [InlineData("public float[] [|Scale|] { get; set; } = [1]; readonly Func<Tensor, Tensor> f; public Net() => f = x => x * Scale[0]; protected override Tensor Compute(Tensor x) => f(x);", "Scale")]
    [InlineData("public float[] [|Scale|] { get; set; } = [1]; float First() => Scale[0]; protected override Tensor Compute(Tensor x) => x * First();", "Scale")]
    [InlineData("public float[] [|Scale|] { get; set; } = [1]; float First => Scale[0]; protected override Tensor Compute(Tensor x) => x * First;", "Scale")]
    // Set by a method.
    [InlineData("float [|rate|] = 1; public Net With(float r) { rate = r; return this; } protected override Tensor Compute(Tensor x) => x * rate;", "rate")]
    [InlineData("float [|rate|] = 1; internal void Slower() => this.rate *= 0.9f; protected override Tensor Compute(Tensor x) => x * rate;", "rate")]
    [InlineData("bool [|deep|]; int [|size|]; public void Set(int s) => (deep, size) = (s > 3, 0); protected override Tensor Compute(Tensor x) => deep ? x : -x;", "deep")]
    [InlineData("public int [|Size|] { get; private set; } = 1; public void Grow() => Size++; protected override Tensor Compute(Tensor x) => x * Size;", "Size")]
    [InlineData("float [|rate|] = 1; public float Rate { get => rate; set => rate = value; } protected override Tensor Compute(Tensor x) => x * rate;", "rate")]
    // A new object cannot be created without it, so this one does not have to be read.
    [InlineData("public required Dense [|Inner|] { get; init; } protected override Tensor Compute(Tensor x) => x;", "Inner")]
    public void AValueThatALoadedModelWouldNotHaveIsAnError(string body, string name) => Assert.Equal(
        $"'{name}' can get another value after the network is created. A loaded model would not have it, and would answer differently. Make it 'readonly' or remove its 'set' or 'init', and let a number, text or true/false after the class name decide, as in 'partial class Net(int size) : Module'.",
        Build.Bad("HPDNN011", $"public partial class Net : Module {{ {body.Replace("[|size|]", "size")} }}"));

    [Fact]
    public void AValueOfABaseClassIsReportedToo() => Assert.Equal(["HPDNN011"], Build.Of(
        "public abstract partial class Common : Module { public float[] Scale { get; set; } = [1]; }",
        "public partial class Net : Common { protected override Tensor Compute(Tensor x) => x * Scale[0]; }").Messages.Select(m => m.Id));

    [Fact]
    public void TheAdviceForSuchAValueWorks() => Build.TrainsSavesAndLoads("""
        public partial class Net(float first, bool relu) : Module
        {
            readonly float[] scale = [first, 2];
            readonly Func<Tensor, Tensor> act = relu ? Relu : Tanh;
            readonly Dense output = new(1);
            protected override Tensor Compute(Tensor x) => x | act | output | (y => y * scale[0] + scale[1]);
        }
        """, "new Net(3, relu: false)");

    // ---- Settings that changed after a model was saved

    [Theory]
    [InlineData("int b, int a")]
    [InlineData("float a, int b")]
    [InlineData("int a")]
    [InlineData("int a, int b, int c")]
    [InlineData("int a, int renamed")]
    [InlineData("")]
    public void SettingsThatChangedAreNotLoaded(string now)
    {
        string place = "Changed" + Math.Abs(now.GetHashCode()), path = Path.GetTempFileName();
        string Net(string settings) => $"public partial class Net({settings}) : Module {{ readonly Dense output = new(1); protected override Tensor Compute(Tensor x) => x | output; }}";
        try
        {
            Build.Trainable(place, Net("int a, int b"), "new Net(3, 4)").Shop("Train", place, path);
            Inside.Forget(place + ".Net");
            var later = Build.Trainable(place, Net(now), $"new Net({string.Join(", ", now.Split(',').Where(s => s != "").Select(_ => "1"))})");
            Assert.Contains($"The settings of '{place}.Net' were (int a, int b) when this was saved, and are ({now}) now. Change them back, or train the network again.",
                Assert.Throws<InvalidOperationException>(() => later.Shop("Load", place, path)).Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AFieldNamedLikeASavedSettingIsFine() => Assert.Equal(3, Given(Build.Good(
        $"public partial class Net(int size) : Module {{ readonly int __size = 9; public int Other => __size; public int Given {{ get; }} = size; {Pass} }}").Create("Net", 3).Again()));
}
