namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>HPDNN019 and HPDNN020: the ways around Forward, which opens the call of a module around its Compute.</summary>
public class ScopeMessageTests
{
    private const string Pass = "protected override Tensor Compute(Tensor x) => x;";
    private const string Both = "public partial class Both : Module { public Tensor Compute(Tensor a, Tensor b) => a + b; }";

    private static string Called(string name) => $"'Compute' of '{name}' is called here directly, so what it computes would not belong to a call of that layer. Call 'Forward' instead.";

    [Theory]
    [InlineData("readonly Both both = new(); protected override Tensor Compute(Tensor x) => [|both.Compute(x, x)|];", "Both")]
    [InlineData("readonly Both both = new(); protected override Tensor Compute(Tensor x) { Func<Tensor, Tensor, Tensor> f = [|both.Compute|]; return f(x, x); }", "Both")]
    [InlineData("readonly Both both = new(); protected override Tensor Compute(Tensor x) => Help(both, x); static Tensor Help(Both b, Tensor x) => [|b.Compute(x, x)|];", "Both")]
    // Another network of the same class, which C# lets a class call.
    [InlineData("readonly Net? twin = null; protected override Tensor Compute(Tensor x) => twin is null ? x : [|twin.Compute(x)|];", "Net")]
    [InlineData("readonly Net? twin = null; protected override Tensor Compute(Tensor x) => twin is null ? x : x | [|twin.Compute|];", "Net")]
    // Its own, from where no call of the network is open.
    [InlineData(Pass + " protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer) => [|Compute(x)|];", "Net")]
    [InlineData(Pass + " protected override Tensor? Loss(Tensor predicted, Tensor target) => [|this.Compute(predicted)|];", "Net")]
    [InlineData(Pass + " public Tensor Look(Tensor x) => [|Compute(x)|];", "Net")]
    public void CallingComputeDirectlyIsAnError(string body, string name)
        => Assert.Equal(Called(name), Build.Bad("HPDNN019", $"public partial class Net : Module {{ {body} }}", Both));

    [Fact]
    public void CallingItFromOutsideEveryNetworkIsAnError()
        => Assert.Equal(Called("Both"), Build.Bad("HPDNN019", "static class Use { static Tensor Of(Both b, Tensor x) => [|b.Compute(x, x)|]; }", Both));

    [Fact]
    public void AModuleMayUseItsOwn() => Build.Good("""
        public abstract partial class Common : Module { protected override Tensor Compute(Tensor x) => x; }
        public partial class Net : Common
        {
            protected override Tensor Compute(Tensor x) => base.Compute(x) + Part(x) + this.Compute(x, x);
            private Tensor Part(Tensor x) => Compute(x, x);
            private Tensor Compute(Tensor a, Tensor b) => a + b;
        }
        """);

    [Theory]
    [InlineData("public Tensor [|Forward|](Tensor x, Tensor y) => x;")]
    [InlineData("internal Tensor [|Forward|](Tensor x, int y) => x;")]
    [InlineData("public new Tensor [|Forward|](Tensor x) => x;")]
    [InlineData("Tensor IPair.[|Forward|](Tensor x, Tensor y) => x;")]
    public void AForwardOfOnesOwnIsAnError(string forward) => Assert.Equal(
        "'Net' declares a 'Forward' of its own, which would skip the call of the module. Name it 'Compute': the build writes the 'Forward' that calls it.",
        Build.Bad("HPDNN020", $"public partial class Net : Module, IPair {{ {(forward.Contains("IPair.") ? "" : "Tensor IPair.Other() => 0f; ")}{Pass} {forward} }}",
            forward.Contains("IPair.") ? "interface IPair { Tensor Forward(Tensor x, Tensor y); }" : "interface IPair { Tensor Other(); }"));

    [Theory]
    [InlineData("public override Tensor Forward(Tensor x) => x;", "CS0506")]
    [InlineData("public Tensor Forward(Tensor x, Tensor y) => x;", null)]
    public void AForwardInTheOldWayIsToldToBeNamedCompute(string forward, string? also)
        => Assert.Equal(
            new[] { also, "HPDNN020" }.OfType<string>().Order(),
            Build.Of($"public partial class Net : Module {{ {forward} }}").Messages.Select(m => m.Id).Order());

    [Fact]
    public void APrivateForwardIsAHelperLikeAnyOther()
        => Build.Good($"public partial class Net : Module {{ {Pass} private Tensor Forward(Tensor x, int times) => x * times; }}");

    [Fact]
    public void AnInterfaceIsMetByTheForwardThatTheBuildWrites() => Build.Good("""
        public interface IPair { Tensor Forward(Tensor x, Tensor y); }
        public partial class Net : Module, IPair { private Tensor Compute(Tensor x, Tensor y) => x; }
        """);
}
