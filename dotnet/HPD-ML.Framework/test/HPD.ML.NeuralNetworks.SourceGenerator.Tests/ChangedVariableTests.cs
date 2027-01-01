namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>HPDNN006: a loop changes what a step reads, but the step was recorded with the first value.</summary>
public class ChangedVariableTests
{
    private const string Setup = "var network = new Dense(1); var rule = new Adam(); Values rows = new(new float[4], 4, 1); ";
    private const string Members = "float field = 0.1f; Step? kept; void Change() { field *= 2; kept?.Run(field); kept = null; } class Options { public float Rate = 0.1f; }";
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
    [InlineData("float rate = 0.1f; var step = new Step(x => [Mean(x[0]) * [|rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); rate = i > 3 ? 0.01f : 0.1f; }")]
    // Text and objects have the same trap.
    [InlineData("string name = \"a\"; var step = new Step(x => [Print(x[0], [|name|])]); foreach (string n in new[] { \"b\", \"c\" }) { name = n; step.Run(rows); }")]
    [InlineData("var step = new Step(x => [x[0] | [|network|]]); for (int i = 0; i < 9; i++) { step.Run(rows); network = new Dense(1); }")]
    // Other ways to write the change.
    [InlineData("float rate = 0.1f; int n = 0; var step = new Step(x => [x[0] * [|rate|]]); while (n < 9) { step.Run(rows); (rate, n) = (rate / 2, n + 1); }")]
    [InlineData("var step = new Step(x => [x[0] * [|start|]]); for (int i = 0; i < 9; i++) { step.Run(rows); start -= 0.1f; }")]
    // Other ways to write the step.
    [InlineData("float rate = 0.1f; Func<Tensor[], Tensor[]> body = x => [x[0] * [|rate|]]; var step = new Step(body); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; }")]
    [InlineData("float rate = 0.1f; var step = new Step(x => { Tensor Slow(Tensor y) => y * [|rate|]; return [Slow(x[0])]; }); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; }")]
    // Inside another function.
    // Something reached from a variable.
    [InlineData("var options = new Options(); var step = new Step(x => [x[0] * [|options.Rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); options.Rate *= 0.9f; }")]
    [InlineData("float[] rate = [0.1f]; var step = new Step(x => [x[0] * [|rate[0]|]]); for (int i = 0; i < 9; i++) { step.Run(rows); rate[0] *= 0.9f; }")]
    [InlineData("var options = new Options(); var step = new Step(x => [x[0] * [|options|].Rate]); for (int i = 0; i < 9; i++) { step.Run(rows); options = new Options(); }")]
    // Fields, and a step in one.
    [InlineData("var step = new Step(x => [x[0] * [|field|]]); for (int i = 0; i < 9; i++) { step.Run(rows); field *= 0.9f; }")]
    [InlineData("kept ??= new Step(x => [x[0] * [|field|]]); for (int i = 0; i < 9; i++) { this.kept.Run(rows); this.field *= 0.9f; }")]
    [InlineData("Action all = () => { float rate = 0.1f; var step = new Step(x => [x[0] * [|rate|]]); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; } }; all();")]
    public void AVariableThatTheLoopChangesIsReported(string body) => Assert.EndsWith(
        "' changes in the loop, but the step keeps using its first value, because its code is recorded once. Give it to Run as one more input, and read it inside the step from there.",
        Build.Bad("HPDNN006", InMethod(body, Members)));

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
    [InlineData("float rate = 0.1f; var step = new Step(x => { rate = 0.2f; return [x[0] * rate]; }); for (int i = 0; i < 9; i++) { step.Run(rows); rate = i; }")]
    // The step is assigned in the loop too.
    [InlineData("float rate = 0.1f; var step = new Step(x => [x[0] * rate]); for (int i = 0; i < 9; i++) { step.Run(rows); rate *= 0.9f; step = new Step(x => [x[0] * rate]); }")]
    // What other methods do is not looked at.
    [InlineData("var step = new Step(x => [x[0] * field]); step.Run(rows); Change();")]
    [InlineData("kept ??= new Step(x => [x[0] * field]); kept.Run(rows); field = 0.5f; kept = null;")]
    // Something else changes.
    [InlineData("Options a = new(), b = new(); var step = new Step(x => [x[0] * a.Rate]); for (int i = 0; i < 9; i++) { step.Run(rows); b.Rate *= 0.9f; }")]
    [InlineData("var one = new Step(x => [x[0] * field]); var two = new Step(x => [x[0]]); one.Run(rows); for (int i = 0; i < 9; i++) { two.Run(rows); field *= 0.9f; }")]
    [InlineData("float rate = 0.1f, total = 0; var step = new Step(x => [Mean(x[0]) * rate]); for (int i = 0; i < 9; i++) total += step.Run(rows)[0]; Console.WriteLine(total);")]
    [InlineData("var settings = new Random(1); var step = new Step(x => [x[0] | network]); for (int i = 0; i < 9; i++) { settings.Next(); step.Run(rows); }")]
    public void CorrectCodeIsNotReported(string body) => Build.Good(InMethod(body, Members));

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
    [InlineData("public partial class Net : Module { int layers; readonly Dense a; public Net() { for (int i = 0; i < 3; i++) layers++; a = new(layers); } protected override Tensor Compute(Tensor x) => x * layers | a; }")]
    [InlineData("public partial class Mine(float rate) : Optimizer(rate) { protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight - (memory[\"speed\"] = memory[\"speed\"] * 0.9f + gradient) * rate; }")]
    [InlineData("public partial class Net : Module { int calls; public int Count() => calls++; protected override Tensor Compute(Tensor x) { int n = 0; for (int i = 0; i < 3; i++) n += i; return x * n; } }")]
    public void ANetworkIsNotReported(string code) => Build.Good(code);
}
