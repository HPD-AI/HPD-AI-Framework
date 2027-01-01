namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>Where and how a network class can be written.</summary>
public class ShapeOfClassTests
{
    private const string Pass = "protected override Tensor Compute(Tensor x) => x;";

    [Theory]
    [InlineData("public partial class Net : Module { ... }", "Net")]
    [InlineData("namespace Shop; internal partial class Net : Module { ... }", "Shop.Net")]
    [InlineData("namespace A { namespace @event { sealed partial class @class : Module { ... } } }", "A.event.class")]
    [InlineData("namespace HPD.Generated; public partial class Networks : Module { ... }", "HPD.Generated.Networks")]
    [InlineData("public partial class @required : Module { ... }", "required")]
    [InlineData("public partial class @file : Module { ... }", "file")]
    [InlineData("public partial class @scoped : Module { ... }", "scoped")]
    [InlineData("public partial class @extension : Module { ... }", "extension")]
    [InlineData("public partial class @record : Module { ... }", "record")]
    [InlineData("namespace Größe; public partial class Überblick : Module { ... }", "Größe.Überblick")]
    public void AnOrdinaryClassWorks(string code, string name)
        => Assert.Equal(name, Build.Good(code.Replace("...", "readonly Weight w = new(); " + Pass)).Create(name).Again().GetType().FullName);

    [Theory]
    [InlineData("public class [|Net|] : Module { ... }")]
    [InlineData("public class [|Net|] : Dense2 { ... } public partial class Dense2 : Module { ... }")]
    [InlineData("public abstract class [|Net|] : Module { ... }")]
    public void AClassThatIsNotPartialIsAnError(string code) => Assert.Equal(
        "Write 'partial class Net', so that the build can find its layers and save it", Build.Bad("HPDNN001", code.Replace("...", Pass)));

    [Theory]
    [InlineData("public partial class [|Net|]<T> : Module { ... }")]
    [InlineData("public partial class Outer { public partial class [|Net|] : Module { ... } }")]
    [InlineData("public class Outer { public class [|Net|] : Module { ... } }")]
    [InlineData("file partial class [|Net|] : Module { ... }")]
    public void AClassThatCannotBeCreatedByNameIsAnError(string code) => Assert.Equal(
        "'Net' must be an ordinary class, so that a saved model can create it: not generic, not inside another class and not 'file'", Build.Bad("HPDNN004", code.Replace("...", Pass)));

    [Theory]
    [InlineData("readonly Dense hidden = new(3);")]
    [InlineData("static int Twice(int x) => 2 * x;")]
    public void ANetworkWithoutForwardIsAnError(string body) => Assert.Equal(
        "'Net' needs 'protected override Tensor Compute(Tensor x)', or 'private Tensor Compute(Tensor photo, Tensor facts)' to read several columns",
        Build.Bad("HPDNN005", $"public partial class [|Net|] : Module {{ {body} }}"));

    [Fact]
    public void AForwardWithoutOverrideIsAnError()
        => Assert.Equal(["HPDNN005", "CS0114"], Build.Of("public partial class Net : Module { private Tensor Compute(Tensor x) => x; }").Messages.Select(m => m.Id));

    [Fact]
    public void AnAbstractClassNeedsNoForward() => Build.Good("public abstract partial class Common : Module { protected readonly Dense hidden = new(3); }");

    [Fact]
    public void EveryMistakeIsReportedOnItsOwn() => Assert.Equal(["HPDNN002", "HPDNN002", "HPDNN008"], Build.Of(
        $"public partial class Net(Action a, Dense b) : Module {{ static readonly Dense c = new(1); {Pass} }}").Messages.Select(m => m.Id));

    [Fact]
    public void AProjectWithoutTheLibraryGetsNothing()
    {
        var plain = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Plain", [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("class Module; class Net : Module;")]);
        Assert.Empty(Build.Driver().RunGenerators(plain).GetRunResult().GeneratedTrees);
    }
}
