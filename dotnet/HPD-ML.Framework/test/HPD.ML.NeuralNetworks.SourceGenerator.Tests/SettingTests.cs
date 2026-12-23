using System.Reflection;

namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>A network is created again from the settings that were saved.</summary>
public class SettingTests
{
    private const string Pass = "public override Tensor Forward(Tensor x) => x;";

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
        Build.Bad("HPDNN002", $"public partial class Net({parameters}) : Module {{ readonly Dense hidden = new(1); public override Tensor Forward(Tensor x) => Hidden(x); }}"));

    [Theory]
    [InlineData("readonly Dense hidden; public [|Net|](int size, float rate) => hidden = new(size);", "int size, float rate")]
    [InlineData("readonly Dense hidden; public Net() : this(3) { } public [|Net|](int size) => hidden = new(size);", "int size")]
    [InlineData("readonly Dense hidden = new(3); public int [|Size|] { get; set; } = 3;", "int size")]
    [InlineData("readonly Dense hidden = new(3); public bool [|Deep|] { get; init; }", "bool deep")]
    [InlineData("readonly Dense hidden = new(3); internal float [|_rate|] = 1;", "float rate")]
    [InlineData("readonly Dense hidden = new(3); public required string [|Text|] { get; set; }", "string text")]
    public void SettingsInAnotherPlaceAreAnError(string body, string example) => Assert.Equal(
        $"Write the settings of 'Net' after its name, as in 'partial class Net({example}) : Module', so that they can be saved",
        Build.Bad("HPDNN003", $"public partial class Net : Module {{ {body} public override Tensor Forward(Tensor x) => Hidden(x); }}"));

    [Theory]
    [InlineData("int calls; public int Calls => calls; public void Reset() => calls = 0;")]
    [InlineData("public int Size { get; } = 3; public int Rows { get; private set; }")]
    [InlineData("public const int Size = 3; public static int Total { get; set; }")]
    [InlineData("public Action? Done { get; set; }")]
    public void OtherMembersAreNotSettings(string body) => Build.Good($"public partial class Net : Module {{ {body} {Pass} }}");
}
