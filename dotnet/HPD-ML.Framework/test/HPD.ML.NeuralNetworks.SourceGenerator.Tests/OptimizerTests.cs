namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>What is recorded about an optimizer of a user, and HPDNN021 to HPDNN023.</summary>
public class OptimizerTests
{
    private const string Step = "protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight - gradient * memory.Rate;";

    private static string Record(Build build, string type, params object?[] settings)
    {
        var loaded = build.Load().GetType(type, throwOnError: true)!;
        if (loaded.ContainsGenericParameters)
            loaded = loaded.MakeGenericType([.. loaded.GetGenericArguments().Select(_ => typeof(int))]);
        return Activator.CreateInstance(loaded, settings)!.ToString()!;
    }

    [Fact]
    public void EverySettingIsRecorded_AlsoThoseOfABaseClass_AndNotWhatTheClassCallsByTheSameName()
    {
        var build = Build.Good($$"""
            public enum Kind { Slow, Fast }
            public partial class Mine(float rate, float keep, int? warm = null, string name = "a", bool on = true, Kind kind = Kind.Fast, Rate? second = null)
                : Optimizer(rate)
            {
                private readonly float keep = keep * 2;
                protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight * keep + (warm ?? 0) + name.Length + (on ? 1 : (int)kind) + (second ?? 1).Peak;
            }
            public partial class More(int size) : Mine(0.5f, size);
            public partial class Same() : More(3);
            public partial class Usual() : Mine(0.25f, 0.5f);
            """);

        Assert.Equal("Usual with rate 0.25, keep 0.5, warm none, name \"a\", on True, kind Fast, second none", Record(build, "Usual"));
        Assert.Equal("More with rate 0.5, keep 4, warm none, name \"a\", on True, kind Fast, second none, size 4", Record(build, "More", 4));
        Assert.Equal("Same with rate 0.5, keep 3, warm none, name \"a\", on True, kind Fast, second none, size 3", Record(build, "Same"));
    }

    [Fact]
    public void AnOptimizerInAnotherClass_AGenericOne_AndOneWithoutSettings()
    {
        var build = Build.Good($$"""
            namespace Deep
            {
                public partial class Outer<T>
                {
                    public partial record Holder
                    {
                        public partial class Mine<U>(Rate rate, float @event) : Optimizer(rate)
                        {
                            {{Step}}
                            public float Event => @event;
                        }
                    }
                }
                public partial class Plain() : Optimizer(1)
                {
                    {{Step}}
                }
            }
            """);

        var mine = build.Load().GetType("Deep.Outer`1+Holder+Mine`1", throwOnError: true)!.MakeGenericType(typeof(int), typeof(int));
        Assert.EndsWith(" with rate 2, event 3", Activator.CreateInstance(mine, (Rate)2f, 3f)!.ToString());
        Assert.Equal("Deep.Plain with rate 1", Record(build, "Deep.Plain"));
    }

    [Theory]
    [InlineData("public class [|Mine|](float rate) : Optimizer(rate) { " + Step + " }")]
    [InlineData("public class [|Outer|] { public partial class Mine(float rate) : Optimizer(rate) { " + Step + " } }")]
    [InlineData("file partial class [|Mine|](float rate) : Optimizer(rate) { " + Step + " }")]
    public void AnOptimizerThatIsNotPartial_IsReported(string code)
        => Assert.StartsWith("Write 'partial class ", Build.Bad("HPDNN021", code));

    [Fact]
    public void ASettingThatCannotBeRecorded_IsReported()
        => Assert.Equal(
            "The settings of 'Mine' cannot be recorded, because its parameter 'rates' is of type float[]. Use a number, text, true/false, an enum, a Rate or an Optimizer.",
            Build.Bad("HPDNN022", "public partial class Mine(float[] [|rates|]) : Optimizer(rates[0]) { " + Step + " }"));

    [Theory]
    [InlineData("public partial class Mine : Optimizer { private readonly float keep; public [|Mine|](float keep) : base(1) => this.keep = keep; " + Step + " float Use => keep; }")]
    [InlineData("public partial class Mine() : Optimizer(1) { public float [|Keep|] { get; init; } " + Step + " }")]
    [InlineData("public partial class Mine() : Optimizer(1) { public Rate? [|Second|]; " + Step + " }")]
    public void ASettingThatIsNotAfterTheClassName_IsReported(string code)
        => Assert.StartsWith("Write the settings of 'Mine' after its name", Build.Bad("HPDNN023", code));
}
