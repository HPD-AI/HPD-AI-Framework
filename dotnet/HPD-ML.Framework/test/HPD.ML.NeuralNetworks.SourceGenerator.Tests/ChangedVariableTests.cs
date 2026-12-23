namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>HPDNN006: recorded code sees only the first value of an ordinary variable.</summary>
public class ChangedVariableTests
{
    private const string Setup = "var network = new Dense(1); var rule = new Adam(); Values rows = new(new float[4], 4, 1); ";
    private static string InMethod(string body, string members = "") => $$"""
        public class Training
        {
            {{members}}
            public void Run(float start)
            {
                {{Setup}}
                {{body}}
            }
        }
        """;

    [Theory]
    // The learning rate that a loop lowers.
    [InlineData("float rate = 0.1f; var step = new Step(x => [Mean(x[0]) * [|rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; }")]
    [InlineData("float rate = 0.1f; var step = new Step(x => [Mean(x[0]) * [|rate|] * rate]); while (rate > 0.01f) { rate = rate / 2; step.Run(rows); }")]
    [InlineData("float rate = 0.1f; var step = new Step(x => [Mean(x[0]) * [|rate|]]); for (int i = 0; i < 9; i++) { if (i == 5) rate = 0.01f; step.Run(rows); }")]
    [InlineData("float rate = 0.1f; var step = new Step(x => [Mean(x[0]) * [|rate|]]); step.Run(rows); rate = 0.01f; step.Run(rows);")]
    [InlineData("float rate = 0.1f; var step = new Step(x => [Mean(x[0]) * [|rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); rate = i > 3 ? 0.01f : 0.1f; }")]
    // The counter of the loop itself. The step is only created once.
    [InlineData("Step? step = null; for (int i = 0; i < 9; i++) { step ??= new Step(x => [x[0] * [|i|]]); step.Run(rows); }")]
    // Text and objects have the same trap.
    [InlineData("string name = \"a\"; var step = new Step(x => [Print(x[0], [|name|])]); foreach (string n in new[] { \"b\", \"c\" }) { name = n; step.Run(rows); }")]
    [InlineData("var step = new Step(x => [x[0] | [|network|]]); for (int i = 0; i < 9; i++) { step.Run(rows); network = new Dense(1); }")]
    // Other ways to write the change.
    [InlineData("float rate = 0.1f; int n = 0; var step = new Step(x => [x[0] * [|rate|]]); while (n < 9) { step.Run(rows); (rate, n) = (rate / 2, n + 1); }")]
    [InlineData("float rate = 0.1f; var step = new Step(x => [x[0] * [|rate|]]); while (rate > 0) { step.Run(rows); Next(out rate); } static void Next(out float r) => r = 0;")]
    [InlineData("var step = new Step(x => [x[0] * [|start|]]); for (int i = 0; i < 9; i++) { step.Run(rows); start -= 0.1f; }")]
    // Other ways to write the step.
    [InlineData("float rate = 0.1f; Func<Tensor[], Tensor[]> body = x => [x[0] * [|rate|]]; var step = new Step(body); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; }")]
    [InlineData("float rate = 0.1f; var step = new Step(Body); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; } Tensor[] Body(Tensor[] x) => [x[0] * [|rate|]];")]
    [InlineData("float rate = 0.1f; var step = new Step(x => { Tensor Slow(Tensor y) => y * [|rate|]; return [Slow(x[0])]; }); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; }")]
    [InlineData("float rate = 0.1f; var step = new Step(x => [Slow(x[0])]); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; } Tensor Slow(Tensor y) => y * [|rate|];")]
    // The change or the use is inside another function.
    [InlineData("float rate = 0.1f; var step = new Step(x => [x[0] * [|rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); Slower(); } void Slower() => rate *= 0.9f;")]
    [InlineData("float rate = 0.1f; var step = new Step(x => [x[0] * [|rate|]]); float Play() => step.Run(rows)[0]; for (int i = 0; i < 9; i++) { Play(); rate *= 0.9f; }")]
    [InlineData("float rate = 0.1f; Action slower = () => rate *= 0.9f; var step = new Step(x => [x[0] * [|rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); slower(); }")]
    [InlineData("Action all = () => { float rate = 0.1f; var step = new Step(x => [x[0] * [|rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; } }; all();")]
    public void AVariableThatChangesBetweenUsesIsReported(string body) => Assert.EndsWith(
        "' changes while this step is in use, but the step keeps using its first value, because its code is recorded once. Give it to Run as one more input, and read it inside the step from there.",
        Build.Bad("HPDNN006", InMethod(body)));

    [Theory]
    [InlineData("float rate = 0.1f; var step = new Step(x => { var loss = Mean(network.Forward(x[0])) * rate; rule.Update(Gradients.Of(loss, network)); return [loss]; }); for (int i = 0; i < 9; i++) step.Run(rows);")]
    // The way that the message asks for.
    [InlineData("float rate = 0.1f; var step = new Step(x => [Mean(x[0]) * x[1]]); for (int i = 0; i < 9; i++) { step.Run(rows, rate); rate *= 0.9f; }")]
    // Changed before the first use only.
    [InlineData("float rate; if (start > 1) rate = 0.1f; else rate = 0.2f; var step = new Step(x => [x[0] * rate]); for (int i = 0; i < 9; i++) step.Run(rows);")]
    [InlineData("float rate = 0; for (int i = 0; i < 9; i++) rate += 0.1f; var step = new Step(x => [x[0] * rate]); step.Run(rows); step.Run(rows);")]
    [InlineData("float rate = 0; var step = new Step(x => [x[0] * rate]); rate = 0.1f; for (int i = 0; i < 9; i++) step.Run(rows);")]
    // Changed after the last use only.
    [InlineData("float rate = 0.1f; var step = new Step(x => [x[0] * rate]); for (int i = 0; i < 9; i++) step.Run(rows); rate = 0; Console.WriteLine(rate);")]
    // A new step for every value.
    [InlineData("for (int i = 0; i < 9; i++) { var step = new Step(x => [x[0] * i]); step.Run(rows); step.Run(rows); }")]
    [InlineData("float rate = 0.1f; Step step; while (rate > 0) { step = new Step(x => [x[0] * rate]); step.Run(rows); rate -= 0.1f; }")]
    [InlineData("float rate = 0.1f; Step step; while (rate > 0) { step = new Step(x => [x[0] * rate]); for (int i = 0; i < 9; i++) step.Run(rows); rate -= 0.1f; }")]
    [InlineData("float rate = 0.1f; while (rate > 0) { new Step(x => [x[0] * rate]).Run(rows); rate -= 0.1f; }")]
    [InlineData("foreach (float rate in new[] { 0.1f, 0.2f }) { var step = new Step(x => [x[0] * rate]); step.Run(rows); step.Run(rows); }")]
    [InlineData("for (int i = 0; i < 9; i++) { float rate = i; var step = new Step(x => [x[0] * rate]); step.Run(rows); step.Run(rows); }")]
    // Used by the step, but not as a value.
    [InlineData("int recorded = 0; var step = new Step(x => { recorded++; return [x[0]]; }); for (int i = 0; i < 9; i++) { step.Run(rows); recorded = 0; } Console.WriteLine(recorded);")]
    [InlineData("float rate = 1; var step = new Step(x => [Print(x[0], nameof(rate))]); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 2; } Console.WriteLine(rate);")]
    [InlineData("const float rate = 0.1f; var step = new Step(x => [x[0] * rate]); step.Run(rows); step.Run(rows);")]
    [InlineData("var step = new Step(x => { float sum = 0; for (int i = 0; i < 3; i++) sum += i; return [x[0] * sum]; }); step.Run(rows); step.Run(rows);")]
    // Something else changes.
    [InlineData("float rate = 0.1f, total = 0; var step = new Step(x => [Mean(x[0]) * rate]); for (int i = 0; i < 9; i++) total += step.Run(rows)[0]; Console.WriteLine(total);")]
    [InlineData("var settings = new Random(1); var step = new Step(x => [x[0] | network]); for (int i = 0; i < 9; i++) { settings.Next(); step.Run(rows); }")]
    public void CorrectCodeIsNotReported(string body) => Build.Good(InMethod(body));

    [Theory]
    [InlineData("float rate = 0.1f; readonly Dense network = new(1); void Slower() => rate *= 0.9f;", "step", "rate")]
    [InlineData("float Rate { get; set; } = 0.1f; void Slower() { Rate = Rate / 2; }", "step", "Rate")]
    [InlineData("static int round; static void Next() => round++;", "step", "round")]
    public void AFieldThatAnotherMethodChangesIsReported(string members, string step, string name) => Build.Bad("HPDNN006",
        InMethod($"var {step} = new Step(x => [x[0] * [|{name}|]]); {step}.Run(rows);", "#pragma warning disable CS0169, IDE0051\n" + members));

    [Fact]
    public void AStepInAFieldIsUsedAgainLater() => Build.Bad("HPDNN006",
        InMethod("step ??= new Step(x => [x[0] * [|rate|]]); step.Run(rows); rate = 0.5f;", "Step? step; float rate = 0.1f;"));

    [Theory]
    [InlineData("var step = new Step(x => [x[0] * rate]); step.Run(rows);", "float rate = 0.1f; public void Use(float r) => rate = r;")]
    [InlineData("var step = new Step(x => [x[0] * rate]); step.Run(rows);", "readonly float rate = 0.1f; public Training() => rate *= 2;")]
    [InlineData("rate *= 2; var step = new Step(x => [x[0] * rate]); step.Run(rows);", "float rate = 0.1f;")]
    [InlineData("var step = new Step(x => [x[0] * other.Rate]); step.Run(rows);", "readonly Other other = new(); class Other { public float Rate; public void Slower() => Rate *= 2; }")]
    public void AFieldThatIsOnlySetIsNotReported(string body, string members) => Build.Good(InMethod(body, members));

    [Fact]
    public async Task AProgramWithoutAMainMethodIsReadToo()
    {
        var compilation = Build.Compile("TopLevel", ["float rate = 0.1f; var step = new Step(x => [x[0] * rate]); while (rate > 0) { step.Run(1f); rate -= 0.1f; }"])
            .WithOptions(new(Microsoft.CodeAnalysis.OutputKind.ConsoleApplication));
        var messages = await Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzerExtensions.WithAnalyzers(compilation, [new ChangedVariableAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        Assert.Equal("HPDNN006", Assert.Single(messages).Id);
    }

    [Theory]
    [InlineData("int calls; public override Tensor Forward(Tensor x) { calls++; return x * [|calls|]; }", "calls", "Forward")]
    [InlineData("float rate = 1; public void Slower() => rate *= 0.9f; public override Tensor Forward(Tensor x) => x * [|rate|];", "rate", "Forward")]
    [InlineData("float rate = 1; public void Slower() => rate *= 0.9f; public override Tensor Forward(Tensor x) => x; protected override Tensor Loss(Tensor p, Tensor t) => p * [|rate|];", "rate", "Loss")]
    [InlineData("float limit = 1; public override Tensor Forward(Tensor x) => x; protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer) { var loss = trainer.LossOf(this, Forward(x), target); trainer.Update(Gradients.Of(loss).Clip([|limit|])); limit *= 0.9f; return loss; }", "limit", "TrainStep")]
    public void ANetworkThatCountsIsReported(string body, string variable, string method) => Assert.Equal(
        $"'{variable}' changes, but '{method}' keeps using its first value, because its code is recorded once. Keep the number in a 'State' field, and change it with Set.",
        Build.Bad("HPDNN006", $"public partial class Net : Module {{ {body} }}"));

    [Theory]
    [InlineData("public class Mine(float rate) : Optimizer { protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) { rate *= 0.9f; return weight - gradient * [|rate|]; } }", "rate")]
    [InlineData("public class Mine : Optimizer { int count; protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight - gradient * (1f / ([|count|] + 1)) * ++count; }", "count")]
    public void AnOptimizerThatCountsIsReported(string code, string variable) => Assert.Equal(
        $"'{variable}' changes, but 'Next' keeps using its first value, because its code is recorded once. Keep the number in memory[\"{variable}\"], or use memory.Count to count updates.",
        Build.Bad("HPDNN006", code));

    [Theory]
    [InlineData("public partial class Net(float rate) : Module { readonly State seen = new(); Tensor? last; public override Tensor Forward(Tensor x) { seen.Set(seen.Of() + 1f); return last = x * rate; } protected override Tensor Loss(Tensor p, Tensor t) => p * last!; }")]
    [InlineData("public class Mine(float rate) : Optimizer { protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight - (memory[\"speed\"] = memory[\"speed\"] * 0.9f + gradient) * rate; }")]
    [InlineData("public partial class Net : Module { int calls; public int Count() => calls++; public override Tensor Forward(Tensor x) { int n = 0; for (int i = 0; i < 3; i++) n += i; return x * n; } }")]
    public void ANetworkThatOnlyReadsItsSettingsIsNotReported(string code) => Build.Good(code);
}
