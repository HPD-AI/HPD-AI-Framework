namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>Everything that is learned must be found, wherever a network keeps it.</summary>
public class LayerTests
{
    private const string Pass = "protected override Tensor Compute(Tensor x) => x;";
    private static string[] PartsOf(string body, string more = "") => Build.Good($"public partial class Net : Module {{ {body} {Pass} }} {more}").Create("Net").Parts();

    [Theory]
    [InlineData("readonly Dense a = new(1);", "a.weights a.bias")]
    [InlineData("readonly Weight w = new(); readonly State s = new();", "w s")]
    [InlineData("readonly Dense _a = new(1), B = new(1), @class = new(1);", "_a.weights _a.bias B.weights B.bias class.weights class.bias")]
    [InlineData("Dense A { get; } = new(1); Weight W { get; } = new();", "A.weights A.bias W")]
    [InlineData("Dense A => field ??= new(1);", "A.weights A.bias")]
    [InlineData("readonly Weight[] w = [new(), new()];", "w[0] w[1]")]
    [InlineData("readonly List<Embedding> a = [new(2, 2), new(2, 2)];", "a[0].table a[1].table")]
    [InlineData("readonly IReadOnlyList<Embedding> a = [new(2, 2)];", "a[0].table")]
    [InlineData("readonly System.Collections.Immutable.ImmutableArray<Embedding> a = [new(2, 2)];", "a[0].table")]
    [InlineData("readonly Embedding[][] a = [[new(2, 2)], [new(2, 2), new(2, 2)]];", "a[0][0].table a[1][0].table a[1][1].table")]
    [InlineData("readonly Dictionary<string, Embedding> a = new() { [\"z\"] = new(2, 2), [\"b\"] = new(2, 2) };", "a[b].table a[z].table")]
    [InlineData("readonly Dictionary<int, List<Weight>> a = new() { [3] = [new(), new()] };", "a[3][0] a[3][1]")]
    [InlineData("readonly (Weight Left, Weight, int) a = (new(), new(), 3);", "a.Left a.Item2")]
    [InlineData("readonly (Weight Up, Weight Down)[] a = [(new(), new())];", "a[0].Up a[0].Down")]
    [InlineData("readonly Module a = new Embedding(2, 2);", "a.table")]
    [InlineData("readonly object a = new Weight(); readonly dynamic b = new Dense(1); readonly object[] c = [3, new Embedding(2, 2)];", "a b.weights b.bias c[1].table")]
    [InlineData("readonly Dictionary<string, object> a = new() { [\"n\"] = 3, [\"w\"] = new Weight() };", "a[w]")]
    [InlineData("readonly Dictionary<string, object> a = new() { [\"n\"] = 3 }; readonly System.Collections.ArrayList b = []; readonly Array c = new int[2];", "")]
    [InlineData("readonly Dense? a = null; readonly Weight b = new();", "b")]
    [InlineData("readonly Dense?[] a = [null, new(1)];", "a[1].weights a[1].bias")]
    [InlineData("readonly Weight w = new(); readonly object gate = new(); int count = Math.Abs(1); readonly string text = 3.ToString(); readonly Func<Tensor, Tensor> f = Relu; readonly List<int> n = []; readonly Random r = new();", "w")]
    public void FindsPartsIn(string body, string parts) => Assert.Equal(parts, string.Join(" ", PartsOf(body)));

    [Fact]
    public void FindsALayerBehindAnInterface()
    {
        const string more = "public interface IBlock { } public partial class Block : Module, IBlock { readonly Weight w = new(); protected override Tensor Compute(Tensor x) => x; }";
        Assert.Equal(["a.w", "b[0].w"], PartsOf("readonly IBlock a = new Block(); readonly List<IBlock> b = [new Block()];", more));
        Assert.Equal(["(IHas).Kept.w"], Build.Good(
            $"public partial class Net : Module, IHas {{ Block IHas.Kept {{ get; }} = new(); {Pass} }} public interface IHas {{ Block Kept {{ get; }} }} {more}").Create("Net").Parts());
    }

    [Fact]
    public void FindsPartsOfAClassInSeveralFiles() => Assert.Equal(["a", "b"], Build.Good(
        "namespace Shop; public partial class Net : Module { readonly Weight a = new(); }",
        "namespace Shop { partial class Net { readonly Weight b = new(); protected override Tensor Compute(Tensor x) => x; } }").Create("Shop.Net").Parts());

    [Fact]
    public void FindsPartsOfBaseClasses()
    {
        var build = Build.Good("""
            public abstract partial class Common : Module { protected readonly Weight w = new(); readonly Dense hidden = new(3); protected Tensor Start(Tensor x) => Hidden(x); }
            public partial class Middle(int size) : Common { new readonly Weight w = new(); readonly Embedding table = new(size, size); protected override Tensor Compute(Tensor x) => Start(x); }
            public partial class Last(bool deep) : Middle(deep ? 8 : 4) { new readonly Weight w = new(); }
            """);
        // The same field name in base and derived class gives different names, so no weight takes the place of another.
        Assert.Equal(["w", "hidden.weights", "hidden.bias", "Middle/w", "Middle/table.table", "Last/w"], build.Create("Last", true).Again().Parts());
    }

    [Fact]
    public void PartsThatShareANameStayApart()
    {
        const string classes = """
            namespace First { public abstract partial class Net : Common { protected readonly Weight w = new(); } }
            namespace Second { public abstract partial class Net : First.Net { new protected readonly Weight w = new(); } }
            public abstract partial class Common : Module { protected readonly Embedding Head = new(2, 2); }
            public partial class Head : Common { readonly Weight table = new(); protected override Tensor Compute(Tensor x) => x; }
            public interface IOne { Weight W { get; } }
            public interface ITwo { Weight W { get; } }
            public partial class Net : Second.Net, IOne, ITwo
            {
                new readonly Weight w = new();
                Weight IOne.W { get; } = new();
                Weight ITwo.W { get; } = new();
                protected override Tensor Compute(Tensor x)
                {
                    foreach (var part in new[] { ((First.Net)this).First(), ((Second.Net)this).Second(), w, ((IOne)this).W, ((ITwo)this).W }) x = x * 2f + part.Of(1);
                    return Sum(x, 1);
                }
            }
            """;
        string open = classes.Replace("w = new(); }", "w = new(); public Weight WHERE() => w; }");
        string code = open[..open.IndexOf("namespace Second")].Replace("WHERE", "First") + open[open.IndexOf("namespace Second")..].Replace("WHERE", "Second");
        var build = Build.Good(code);
        Assert.Equal(["Head.table", "Net/w", "Second.Net/w", "global::Net/w", "global::Net/(IOne).W", "global::Net/(ITwo).W"], build.Create("Net").Parts());
        Assert.Equal(["Head.table", "Head/table"], build.Create("Head").Parts());
        Build.TrainsSavesAndLoads(code, "new Net()");
    }

    [Theory]
    [InlineData("double", "0.5, 1.5", "a[0.5] a[1.5]")]
    [InlineData("DateTime", "new(2026, 2, 1), new(2026, 11, 30)", "a[02/01/2026 00:00:00] a[11/30/2026 00:00:00]")]
    public void KeysAreTheSameInEveryLanguage(string type, string keys, string parts)
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
            Assert.Equal(parts, string.Join(" ", PartsOf($"readonly Dictionary<{type}, Weight> a = new {type}[] {{ {keys} }}.ToDictionary(k => k, _ => new Weight());")));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    /// <summary>The build does not refuse a field because its type could hold anything. Training and saving do, if there really is a layer in it.</summary>
    [Theory]
    [InlineData("readonly object any = new List<Dense> { new(1) }; Dense Lost => ((List<Dense>)any)[0];")]
    [InlineData("readonly Dictionary<string, object> any = new() { [\"a\"] = new[] { new Dense(1) } }; Dense Lost => ((Dense[])any[\"a\"])[0];")]
    [InlineData("readonly System.Collections.ArrayList any = [new Dense(1)]; Dense Lost => (Dense)any[0]!;")]
    [InlineData("readonly System.Collections.IEnumerable any = new[] { new Dense(1) }; Dense Lost => ((Dense[])any)[0];")]
    [InlineData("readonly Array any = new Dense[] { new(1) }; Dense Lost => ((Dense[])any)[0];")]
    [InlineData("readonly object any = new HashSet<Dense> { new(1) }; Dense Lost => ((HashSet<Dense>)any).First();")]
    [InlineData("readonly object any = new Dictionary<int, object[]> { [3] = [1, new Dense(1)] }; Dense Lost => (Dense)((Dictionary<int, object[]>)any)[3][1];")]
    [InlineData("readonly IEnumerable<object> any = [new Dense(1)]; Dense Lost => (Dense)any.First();")]
    public void ALayerThatOnlyTrainingFindsIsAnErrorThere(string body)
    {
        string place = "Lost" + Math.Abs(body.GetHashCode());
        var build = Build.Trainable(place, $"public partial class Net : Module {{ {body} protected override Tensor Compute(Tensor x) => x | Lost; }}", "new Net()");
        Assert.Contains("but its type does not say so, and they would not be saved",
            Assert.Throws<InvalidOperationException>(() => build.Shop("Train", place, "never written")).Message);
        var network = build.Create($"{place}.Net");
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Assert.StartsWith("'any", Assert.Throws<InvalidOperationException>(() => network.Save(path)).Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void FindsPartsOfABaseClassInAnotherProject()
    {
        var library = Build.Named("BaseLibrary", ["namespace Lib; public abstract partial class Common : Module { readonly Weight w = new(); } public partial class Full(int n) : Common { readonly Weight v = new(); protected override Tensor Compute(Tensor x) => x * n; }"]);
        var app = Build.Named("BaseApp", ["public partial class Net() : Lib.Full(3) { readonly Weight w = new(); }"], library);
        Assert.Empty(app.Messages);
        Assert.Equal(["w", "Full/v", "Net/w"], app.Create("Net").Again().Parts());
    }

    [Theory]
    [InlineData("class Pair { public Dense A = new(1); }", "readonly Pair [|pair|] = new();", "Pair")]
    [InlineData("class Pair { readonly Dense a = new(1); public override string ToString() => $\"{a}\"; }", "readonly List<Pair> [|pair|] = [new()];", "List<Pair>")]
    [InlineData("struct Pair() { public Weight A = new(); }", "readonly Pair [|pair|] = new();", "Pair")]
    [InlineData("record Pair(Dense A);", "readonly Pair [|pair|] = new(new(1));", "Pair")]
    [InlineData("class Blocks : List<Dense>;", "readonly Blocks [|blocks|] = [];", "Blocks")]
    [InlineData("", "readonly IEnumerable<Dense> [|made|] = Enumerable.Range(0, 3).Select(_ => new Dense(1));", "IEnumerable<Dense>")]
    [InlineData("", "readonly HashSet<Dense> [|set|] = [];", "HashSet<Dense>")]
    [InlineData("", "readonly Lazy<Dense> [|late|] = new(() => new(1));", "Lazy<Dense>")]
    [InlineData("", "readonly Func<Dense> [|make|] = () => new(1);", "Func<Dense>")]
    [InlineData("", "readonly Dictionary<Dense, int> [|keys|] = [];", "Dictionary<Dense, int>")]
    [InlineData("", "public Lazy<Dense> [|Late|] { get; } = new(() => new(1));", "Lazy<Dense>")]
    public void AFieldThatHidesALayerIsAnError(string more, string field, string type)
    {
        string name = System.Text.RegularExpressions.Regex.Match(field, @"\[\|(\w+)").Groups[1].Value;
        Assert.Equal($"The layers or weights in '{name}' would not be saved, because the build cannot find them inside {type}. Use a field of its own, an array, a List or a Dictionary, and make a class of yours that holds layers a 'partial class ... : Module'.",
            Build.Bad("HPDNN007", $"partial class Net : Module {{ {field} {Pass} }} {more}"));
    }

    [Theory]
    [InlineData("static readonly Dense [|shared|] = new(1);", "shared")]
    [InlineData("static Dense[] [|Shared|] { get; } = [new(1)];", "Shared")]
    public void AStaticLayerIsAnError(string field, string name) => Assert.Equal(
        $"'{name}' is static, so all networks would share it and it would not be saved. Remove 'static', or move it to another class if it is not a part of this network.",
        Build.Bad("HPDNN008", $"public partial class Net : Module {{ {field} {Pass} }}"));

    [Theory]
    [InlineData("protected override Tensor Compute(Tensor x) { var layer = [|new Dense(3)|]; return layer.Forward(x); }", "Dense")]
    [InlineData("protected override Tensor Compute(Tensor x) => x * [|new Weight()|].Of(1);", "Weight")]
    [InlineData("protected override Tensor Compute(Tensor x) => x | [|new Dense(3)|];", "Dense")]
    [InlineData("Dense? late; protected override Tensor Compute(Tensor x) => x | (late ??= [|new(3)|]);", "Dense")]
    [InlineData("protected override Tensor Compute(Tensor x) => Helper(x); static Tensor Helper(Tensor x) => x | [|new Dense(3)|];", "Dense")]
    [InlineData("readonly Func<Tensor, Tensor> f = x => x | [|new Dense(3)|]; protected override Tensor Compute(Tensor x) => f(x);", "Dense")]
    [InlineData("readonly Func<Tensor, Tensor> f = [|new Dense(3)|].Forward; protected override Tensor Compute(Tensor x) => f(x);", "Dense")]
    [InlineData("Dense Layer => [|new(3)|]; protected override Tensor Compute(Tensor x) => x | Layer;", "Dense")]
    public void ALayerThatIsCreatedWhileComputingIsAnError(string body, string type) => Assert.Equal(
        $"This {type} is created while the network computes, so its weights would be lost. Create it in a field, as in 'readonly {type} name = new(...);', and use the field here.",
        Build.Bad("HPDNN009", $"public partial class Net : Module {{ {body} }}"));

    [Fact]
    public void ALayerThatIsCreatedInsideAStepIsAnError()
        => Build.Bad("HPDNN009", "static class Loop { static Step Make() => new(x => [x[0] | [|new Dense(1)|]]); }");

    [Fact]
    public void LayersMayBeCreatedByConstructorsAndTheirHelpers() => Assert.Equal(["layers[0]", "layers[1]", "more[0]", "one"], Build.Good("""
        public partial class Net : Module
        {
            readonly Weight[] layers = [.. Enumerable.Range(0, 2).Select(_ => new Weight())];
            readonly List<Weight> more = [];
            readonly Weight one = Make();
            public Net() => Grow();
            void Grow() => more.Add(new Weight());
            static Weight Make() => new Weight();
            protected override Tensor Compute(Tensor x) => x;
        }
        """).Create("Net").Parts());
}
