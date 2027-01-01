using System.Reflection;

namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>Hidden(x) for a layer field named 'hidden', and columns for the parameters of Forward.</summary>
public class CallTests
{
    private static Build Net(string body, string more = "") => Build.Good($"public partial class Net : Module {{ {body} }} {more}");

    [Theory]
    [InlineData("readonly Dense hidden = new(3); protected override Tensor Compute(Tensor x) => Hidden(x);")]
    [InlineData("readonly Dense _hidden = new(3); protected override Tensor Compute(Tensor x) => Hidden(x);")]
    [InlineData("readonly Dense hidden = new(3), _hidden = new(2); protected override Tensor Compute(Tensor x) => Hidden(x) + _hidden.Forward(x);")]
    [InlineData("readonly Module hidden = new Dense(3); protected override Tensor Compute(Tensor x) => Hidden(x);")]
    [InlineData("readonly Dense? hidden = new(3); protected override Tensor Compute(Tensor x) => Hidden(x);")]
    [InlineData("readonly Dense Hidden = new(3); protected override Tensor Compute(Tensor x) => x | Hidden;")]
    [InlineData("readonly Dense net = new(3), forward = new(3), training = new(2), describe = new(3); protected override Tensor Compute(Tensor x) => x | net | forward | training | describe;")]
    [InlineData("readonly Dense hidden = new(3); Tensor Hidden(Tensor x) => Relu(hidden.Forward(x)); protected override Tensor Compute(Tensor x) => Hidden(x);")]
    [InlineData("readonly Dense hidden = new(3); int Hidden { get; } = 3; protected override Tensor Compute(Tensor x) => hidden.Forward(x) * Hidden;")]
    [InlineData("readonly Dense hidden = new(3); int Hidden(int x) => x; protected override Tensor Compute(Tensor x) => hidden.Forward(x) * Hidden(2);")]
    public void AnyNameBuilds(string body) => Net(body);

    [Theory]
    [InlineData("private Tensor Compute(Tensor x, Tensor? mask = null) => x", "Inner(x) + Inner(x, x)")]
    [InlineData("private Tensor Compute(Tensor x, int @in, float rate = 0.5f, string text = \"a\\\"b\", DayOfWeek day = DayOfWeek.Friday, DayOfWeek? other = DayOfWeek.Monday) => x", "Inner(x, 3) + Inner(x, 3, 0.25f)")]
    [InlineData("private Tensor Compute(Tensor x, double a = double.NaN, float b = float.NegativeInfinity, bool c = true, char d = '\\'', decimal e = 1.5m, int? f = 3, long g = long.MinValue) => x", "Inner(x)")]
    [InlineData("private (Tensor Out, Tensor State) Compute(Tensor x, Tensor state) => (x, state)", "Inner(x, x).Out + Inner(x, x).State")]
    [InlineData("private Tensor Compute(Tensor x, params Tensor[] more) => x", "Inner(x) + Inner(x, x, x)")]
    [InlineData("private Tensor Compute(Tensor x, in int a, out int b) { b = a; return x; }", "Inner(x, 3, out _)")]
    [InlineData("protected override Tensor Compute(Columns columns) => columns[\"A\"]", "Inner(new Dictionary<string, Tensor> { [\"A\"] = x })")]
    [InlineData("private Tensor Compute<T>(Tensor x, T how) where T : struct, IComparable<T> => x", "inner.Forward(x, 2)")]
    [InlineData("private ref Tensor Compute(Tensor x, ref Tensor kept) => ref kept", "inner.Forward(x, ref x)")]
    [InlineData("private Tensor Compute(Tensor x, Mode mode) => x; private enum Mode { One }", "x")]
    [InlineData("internal Tensor Compute(Tensor x, Tensor y) => x + y", "Inner(x, x)")]
    public void EveryKindOfForwardCanBeCalled(string forward, string use) => Net($"readonly Inner inner = new(); protected override Tensor Compute(Tensor x) => {use};",
        $"public partial class Inner : Module {{ {forward}{(forward.EndsWith('}') ? "" : ";")} }}");

    [Fact]
    public void AnOverrideOfAForwardIsCalledOnce() => Net("readonly Inner inner = new(); protected override Tensor Compute(Tensor x) => Inner(x) + Inner(x, x);", """
        public abstract partial class Common : Module { protected abstract Tensor Compute(Tensor x, Tensor y); protected override Tensor Compute(Tensor x) => x; }
        public partial class Inner : Common { protected override Tensor Compute(Tensor x, Tensor y) => x + y; private Tensor Compute(Tensor x, int y) => x * y; }
        """);

    [Fact]
    public void ADerivedNetworkCanCallTheLayersItSees() => Build.Good("""
        public abstract partial class Common : Module { protected readonly Dense hidden = new(3); }
        public partial class Net : Common { protected override Tensor Compute(Tensor x) => Hidden(x); }
        """);

    [Fact]
    public void ALayerNamedLikeAFunctionIsAnErrorWhereItIsUnclear() => Assert.Equal(
        "'Mean(...)' could be the layer 'mean' or the math function. Write 'mean.Forward(...)' for the layer, or 'Tensor.Mean(...)' for the function.",
        Build.Bad("HPDNN010", "public partial class Net : Module { readonly Dense mean = new(3); protected override Tensor Compute(Tensor x) => [|Mean|](x); }"));

    [Fact]
    public void ALayerOfABaseClassNamedLikeAFunctionIsAnErrorToo()
    {
        const string common = "public abstract partial class Common : Module { protected readonly Dense exp = new(1); }";
        Assert.Contains("'exp.Forward(...)'", Build.Bad("HPDNN010", common, "public partial class Net : Common { protected override Tensor Compute(Tensor x) => [|Exp|](x); }"));
        // A private one cannot be meant.
        Build.Good(common.Replace("protected ", ""), "public partial class Net : Common { protected override Tensor Compute(Tensor x) => Exp(x); }");
        Build.TrainsSavesAndLoads(common + " public partial class Net : Common { protected override Tensor Compute(Tensor x) => Tensor.Exp(exp.Forward(x)) - 1f; }", "new Net()");
    }

    [Theory]
    [InlineData("readonly Dense math = new(3); protected override Tensor Compute(Tensor x) => math.Forward(x) * (float)Math.Sqrt(2);")]
    [InlineData("readonly Dense head = new(3); protected override Tensor Compute(Tensor x) => Kind == Head.One ? head.Forward(x) : x; Head Kind { get; } = Head.One;")]
    [InlineData("readonly Dense text = new(3); readonly object a = Text.Of(); protected override Tensor Compute(Tensor x) => text.Forward(x);")]
    [InlineData("readonly Dense shop = new(3); readonly Shop.Thing? a = null; protected override Tensor Compute(Tensor x) => a is null ? shop.Forward(x) : x;")]
    public void AMethodDoesNotHideATypeThatTheClassUses(string body)
        => Net(body, "public enum Head { One, Two } public static class Text { public static object Of() => 3; } namespace Shop { public class Thing; }");

    [Fact]
    public void ABaseAndADerivedNetworkCanBothHaveHidden() => Build.Good("""
        public abstract partial class Common : Module { protected readonly Dense hidden = new(3); protected Tensor Start(Tensor x) => Hidden(x); }
        public partial class Net : Common { Tensor Hidden(Tensor x) => Relu(hidden.Forward(x)); protected override Tensor Compute(Tensor x) => Hidden(Start(x)); }
        """);

    [Fact]
    public void ALayerNamedLikeAFunctionIsFineOtherwise()
        => Net("readonly Dense mean = new(3); protected override Tensor Compute(Tensor x) => mean.Forward(x) + Tensor.Mean(x);");

    [Theory]
    [InlineData("private Tensor Compute(Tensor photo, Tensor facts) => photo;", "Photo, Facts")]
    [InlineData("private Tensor Compute(Tensor @class, Tensor b) => b;", "Class, B")]
    public void ParametersOfForwardAreColumns(string body, string names)
    {
        var network = Net(body).Create("Net");
        // Asking for a column that is missing names it, so this shows which one each parameter reads.
        var columns = names.Split(", ");
        var none = new Dictionary<string, Tensor>();
        var error = Assert.Throws<ArgumentException>(() => network.Forward((Columns)none));
        Assert.Contains($"'{columns[0]}'", error.Message);
        none[columns[0]] = 1f;
        Assert.Contains($"'{columns[1]}'", Assert.Throws<ArgumentException>(() => network.Forward((Columns)none)).Message);
        none[columns[1]] = 2f;
        Assert.NotNull(network.Forward((Columns)none));
    }

    [Theory]
    [InlineData("private Tensor Compute(Tensor a, Tensor b) => a; protected override Tensor Compute(Columns x) => x[\"Other\"];")]
    [InlineData("private Tensor Compute(Tensor a, Tensor b) => a; protected override Tensor Compute(Tensor x) => x;")]
    [InlineData("private Tensor Compute(Tensor a, Tensor b) => a; private Tensor Compute(Tensor a, Tensor b, Tensor c) => a;")]
    [InlineData("private Tensor Compute(Tensor a, int b) => a;")]
    public void ColumnsAreOnlyMatchedWhenThatIsClear(string body)
        => Assert.DoesNotContain("columns[", Net(body).Generated);

    [Fact]
    public void ADerivedNetworkKeepsTheColumnsOfItsBase()
    {
        var network = Build.Good("""
            public abstract partial class Common : Module { protected abstract Tensor Compute(Tensor photo, Tensor facts); }
            public partial class Net : Common { protected override Tensor Compute(Tensor photo, Tensor facts) => facts; }
            """).Create("Net");
        Tensor facts = 1f;
        Assert.Same(facts, network.Forward((Columns)new Dictionary<string, Tensor> { ["Photo"] = 2f, ["Facts"] = facts }));
    }
}
