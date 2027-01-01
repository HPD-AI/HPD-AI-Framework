namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using static HPD.ML.NeuralNetworks.Tensor;

public class StepTests
{
    private static Values Column(params float[] numbers) => new(numbers, numbers.Length, 1);

    [Fact]
    public void AfterAnUpdate_TheRestOfTheStep_SeesTheNewWeights()
    {
        var network = new Linear();
        var rule = new Plain();
        var step = new Step(x =>
        {
            var first = Sum(network.Forward(x[0]));
            rule.Update(Gradients.Of(first, network));
            var second = Sum(network.Forward(x[0]));
            rule.Update(Gradients.Of(second, network));
            return [first, second, Sum(network.Forward(x[0]))];
        });

        // For the input 2 every update takes 2 from the weight, and so 4 from the result.
        Assert.Equal([0, -4, -8], step.Run(Column(2)).Select(v => (float)v));
        Assert.Equal([-8, -12, -16], step.Run(Column(2)).Select(v => (float)v));
    }

    [Fact]
    public void AnUpdate_OnlyChangesTheNetworkItIsFor()
    {
        Linear mine = new(), other = new();
        var rule = new Plain();
        var step = new Step(x =>
        {
            var loss = Sum((x[0] | mine) + (x[0] | other));
            rule.Update(Gradients.Of(loss, mine));
            return [Sum(x[0] | mine), Sum(x[0] | other)];
        });
        Assert.Equal([-1, 0], step.Run(Column(1)).Select(v => (float)v));
    }

    [Fact]
    public void AnOptimizer_RemembersFromStepToStep_ForEachWeight()
    {
        var network = new Linear();
        var rule = new Momentum(rate: 1);
        var step = new Step(x =>
        {
            rule.Update(Gradients.Of(Sum(network.Forward(x[0]))));
            return [Sum(network.Forward(x[0]))];
        });

        // The speed is 1, and then 0.9 * 1 + 1.
        Assert.Equal(-1f, step.Run(Column(1))[0], 1e-5f);
        Assert.Equal(-2.9f, step.Run(Column(1))[0], 1e-5f);
        // Two rows have a gradient of 2: the speed becomes 0.9 * 1.9 + 2. A new shape does not start it again.
        Assert.Equal(2 * -(2.9f + 3.71f), step.Run(Column(1, 1))[0], 1e-4f);
    }

    [Fact]
    public void Adam_FollowsItsFormula()
    {
        var network = new Linear();
        var rule = new Adam(0.1f);
        var step = new Step(x =>
        {
            rule.Update(Gradients.Of(Sum(network.Forward(x[0]))));
            return [Sum(network.Forward(Constant([1], 1, 1)))];
        });

        double weight = 0, mean = 0, size = 0;
        foreach (var (before, gradient) in new[] { 1f, 3f, -2f, 0.5f }.Index())
        {
            mean = 0.9 * mean + 0.1 * gradient;
            size = 0.999 * size + 0.001 * gradient * gradient;
            weight -= 0.1 * (mean / (1 - Math.Pow(0.9, before + 1))) / (Math.Sqrt(size / (1 - Math.Pow(0.999, before + 1))) + 1e-8);
            Assert.Equal(weight, (float)step.Run(Column(gradient))[0], 1e-4);
        }
    }

    [Fact]
    public void Adam_CountsEveryUpdate_AlsoTwoInOneStep()
    {
        static float[] Weights(int perStep)
        {
            var network = new Linear();
            var rule = new Adam(0.1f);
            var step = new Step(x =>
            {
                for (int i = 0; i < perStep; i++)
                    rule.Update(Gradients.Of(Sum(network.Forward(x[0]) * network.Forward(x[0]) + network.Forward(x[0]))));
                return [];
            });
            for (int i = 0; i < 4 / perStep; i++)
                step.Run(Column(1));
            return network.Numbers()[0].Stored.Data!;
        }
        Assert.Equal(Weights(1), Weights(2));
    }

    [Fact]
    public void AConstant_IsACopy()
    {
        float[] numbers = [1, 2];
        var step = new Step(_ =>
        {
            var constant = Constant(numbers, 2);
            numbers[0] = 99;
            return [constant];
        });
        Assert.Equal([1, 2], step.Run()[0].Data);
        numbers[1] = 99;
        Assert.Equal([1, 2], step.Run()[0].Data);
    }

    [Fact]
    public async Task TwoThreads_MayBeTheFirstToUseANetwork()
    {
        // The first one fails, which takes back the shapes it decided. The second must not be using them by then.
        var network = new Dense(1);
        using ManualResetEventSlim first = new(), second = new(), failed = new();
        var failing = Task.Run(() =>
        {
            Assert.Throws<InvalidOperationException>(() => new Step(x =>
            {
                network.Forward(x[0]);
                first.Set();
                second.Wait(300);
                throw new InvalidOperationException("Mine.");
            }).Run(new Values([1, 2, 3], 1, 3)));
            failed.Set();
        });
        first.Wait();
        var result = new Step(x =>
        {
            var y = network.Forward(x[0]);
            second.Set();
            failed.Wait(3000);
            return [y];
        }).Run(new Values([1, 2], 1, 2))[0];
        await failing;
        Assert.Equal([1, 1], result.Shape);
    }

    [Fact]
    public void AStep_IsRecordedOnce_ForEveryInputShape()
    {
        int recorded = 0;
        var step = new Step(x =>
        {
            recorded++;
            return [Sum(x[0])];
        });
        step.Run(Column(1, 2));
        step.Run(Column(3, 4));
        Assert.Equal(1, recorded);
        step.Run(Column(1, 2, 3));
        step.Run(new Values([1, 2], 1, 2));
        Assert.Equal(3, recorded);
    }

    [Fact]
    public void RandomNumbers_ComeFromTheSeed_AndAreNewInEveryRun()
    {
        static float[] Draw(int seed, int runs)
        {
            var step = new Step(_ => [Tensor.Random([3]), RandomNormal([1000])], seed: seed);
            return [.. Enumerable.Range(0, runs).SelectMany(_ => step.Run()).SelectMany(v => v.Data)];
        }

        Assert.Equal(Draw(1, 2), Draw(1, 2));
        Assert.NotEqual(Draw(1, 1), Draw(2, 1));
        var twice = Draw(1, 2);
        Assert.NotEqual(twice[..3], twice[1003..1006]);
        Assert.All(twice[..3], v => Assert.InRange(v, 0, 1));
        Assert.Equal(0, twice[3..1003].Average(), 0.15f);
        Assert.Equal(1, twice[3..1003].Average(v => v * v), 0.2f);
    }

    [Fact]
    public void WhatAStepGives_AndWhatItKeeps_AreNotTheSameArray()
    {
        var state = new State();
        var step = new Step(x =>
        {
            state.Set(x[0]);
            return [x[0]];
        });
        var read = new Step(_ => [state.Of(2)], training: false);
        float[] input = [1, 2];

        var output = step.Run(new Values(input, 2))[0];
        input[0] = output.Data[0] = 99;
        read.Run()[0].Data[1] = 99;

        Assert.Equal([1, 2], read.Run()[0].Data);
    }

    [Fact]
    public void WhilePredicting_AState_KeepsWhatItHas()
    {
        var state = new State(Start.Ones);
        var step = new Step(_ =>
        {
            state.Set(state.Of() + 1f);
            return [state.Of()];
        }, training: false);
        step.Run();
        Assert.Equal(1f, (float)step.Run()[0]);
    }

    [Fact]
    public void Print_WritesTheNumbersOfEveryRun()
    {
        var console = Console.Out;
        var written = new StringWriter();
        try
        {
            Console.SetOut(written);
            var step = new Step(x => [Sum(Print(Relu(x[0]), "after Relu"))]);
            Assert.Equal(6f, (float)step.Run(new Values([-1, 2, -3, 4], 2, 2))[0]);
            step.Run(new Values([-1, 2, -3, 5], 2, 2));
        }
        finally
        {
            Console.SetOut(console);
        }
        Assert.Contains("after Relu [2, 2]: lowest 0, average 1.5, highest 4; 0 2 0 4", written.ToString());
        Assert.Contains("0 2 0 5", written.ToString());
    }

    // ── Loops ─────────────────────────────

    [Fact]
    public void ALoop_StopsByItself_OrAtMax()
    {
        Tensor[] Count(Tensor until, int max) => While([Constant([0], 1)], s => until - s[0], s => [s[0] + 1f], max);
        var step = new Step(x => [Count(x[0], 7)[0]]);
        Assert.Equal(3f, (float)step.Run(3f)[0]);
        Assert.Equal(7f, (float)step.Run(100f)[0]);
        Assert.Equal(0f, (float)step.Run(-1f)[0]);
        Assert.Contains("at least one round", Fails<ArgumentException>(x => Count(x, 0)[0]));
    }

    public static TheoryData<string> NotInALoop => ["Random", "RandomNormal", "Print", "Update", "State.Set"];

    [Theory]
    [MemberData(nameof(NotInALoop))]
    public void WhatALoopWouldDoOnlyOnce_IsAnError(string what)
    {
        var network = new Linear();
        var state = new State();
        Tensor Body(Tensor s)
        {
            switch (what)
            {
                case "Random": return s + Tensor.Random(s.Shape);
                case "RandomNormal": return s + RandomNormal(s.Shape);
                case "Print": return Print(s, "s");
                case "Update": new Plain().Update(Gradients.Of(Sum(network.Forward(s)), network)); return s;
                default: state.Set(s); return s;
            }
        }

        string error = Fails<InvalidOperationException>(x => While([x], _ => 1f, s => [Body(s[0])], max: 2)[0]);
        Assert.StartsWith(what + " cannot be used inside While", error);
        Assert.Contains("before or after the loop", error);

        // Once the loop is over, everything works again, also after such an error.
        new Step(x =>
        {
            try { While([x[0]], _ => 1f, s => [Body(s[0])], max: 2); } catch (InvalidOperationException) { }
            return [Body(While([x[0]], _ => 1f, s => [s[0] * 2f], max: 2)[0])];
        }).Run(new Values([1], 1, 1));
    }

    [Fact]
    public void ALoop_ThatChangesItsShape_IsAnError()
    {
        Assert.Contains("Every round must give the same shapes", Fails<ArgumentException>(x => While([x], _ => 1f, s => [Sum(s[0], 0, 1)[..]], max: 2)[0], 2));
        Assert.Contains("Use Max", Fails<ArgumentException>(x => While([x], s => s[0], s => s, max: 2)[0], 2));
    }

    // ── Mistakes ─────────────────────────────

    [Fact]
    public void AStepThatFailed_LeavesNothingBehind()
    {
        var network = new Dense(1);
        bool fail = true;
        var step = new Step(x =>
        {
            var y = network.Forward(x[0]);
            return fail ? throw new InvalidOperationException("Mine.") : [y];
        });
        Assert.Throws<InvalidOperationException>(() => step.Run(new Values(new float[3], 1, 3)));

        Assert.Null(Recording.Current);
        Assert.Contains("only works inside a network or a Step", Assert.Throws<InvalidOperationException>(() => Tensor.Random([1])).Message);

        // The wrong input did not decide how many weights there are.
        fail = false;
        Assert.Equal([2, 1], step.Run(new Values(new float[4], 2, 2))[0].Shape);
    }

    [Fact]
    public void AStepInsideAStep_GoesBackToTheOuterOne()
    {
        new Step(x =>
        {
            var outer = Recording.Current;
            Assert.Throws<ArgumentException>(() => new Step(_ => [Reshape(x[0], 5)], training: false).Run());
            Assert.Same(outer, Recording.Current);
            return [Tensor.Random([1])];
        }).Run(1f);
        Assert.Null(Recording.Current);
    }

    [Fact]
    public void Mistakes_SayWhatToDo()
    {
        var network = new Linear();
        var other = new Dense(1);
        var weight = new Weight();
        Assert.Contains("training: false", Assert.Throws<InvalidOperationException>(() => new Step(x =>
        {
            new Plain().Update(Gradients.Of(Sum(network.Forward(x[0]))));
            return [];
        }, training: false).Run(Column(1))).Message);
        Assert.Contains("any weight of Linear", Fails<InvalidOperationException>(x => { Gradients.Of(Sum(other.Forward(x)), network); return x; }));
        Assert.Contains("any weight.", Fails<InvalidOperationException>(x => { Gradients.Of(Sum(network.Forward(x) > 0f)); return x; }));
        Assert.Contains("Use Mean or Sum", Fails<ArgumentException>(x => { Gradients.Of(network.Forward(x)); return x; }, 2));
        Assert.Contains("does not change with this", Fails<ArgumentException>(x => Gradients.Of(Sum(StopGradient(x)), x)));
        Assert.Contains("must have the same shape", Fails<ArgumentException>(x => Gradients.Of(Sum(WithGradient(x, x, g => Sum(g))), x), 2));
        Assert.Contains("made in another step or loop", Fails<InvalidOperationException>(x => x + new Tensor(Op.Input, [1, 1])));
        Assert.Contains("the layer now asks for", Fails<InvalidOperationException>(x => { weight.Of(2); return weight.Of(3); }));

        Assert.Contains("Use Data", Assert.Throws<InvalidOperationException>(() => (float)Column(1, 2)).Message);
        Assert.Contains("do not fill [2, 2]", Assert.Throws<ArgumentException>(() => new Values([1, 2, 3], 2, 2)).Message);

        var embedding = new Embedding(4, 2);
        var look = new Step(x => [embedding.Forward(Transpose(Reshape(x[0], 1, -1)))]);
        look.Run(Column(0, 3));
        Assert.All([4f, -1f, 0.5f, float.NaN], id =>
            Assert.Contains("Input 0 has the number", Assert.Throws<ArgumentException>(() => look.Run(Column(0, id))).Message));
    }

    [Fact]
    public void StepsThatDoNotFitTheirRun_SaySo()
    {
        Assert.Contains("Run got 1 input(s)", Assert.Throws<ArgumentException>(() => new Step(x => [x[0] + x[1]]).Run(1f)).Message);
        foreach (var body in new Func<Tensor[], Tensor[]>[] { _ => null!, _ => [null!] })
            Assert.Contains("gives null", Assert.Throws<InvalidOperationException>(() => new Step(body).Run()).Message);

        Tensor? kept = null;
        new Step(x => [kept = x[0] * 2f]).Run(1f);
        Assert.Contains("pass it to Run", Assert.Throws<InvalidOperationException>(() => new Step(x => [x[0] + kept!]).Run(1f)).Message);
    }

    [Fact]
    public void ALayer_OutsideAStep_DoesNotDecideItsShape()
    {
        var layer = new Dense(1);
        Assert.Contains("inside a network or a Step", Assert.Throws<InvalidOperationException>(() => layer.Forward(Constant([1, 2], 1, 2))).Message);
        Assert.Equal([1, 1], new Step(x => [layer.Forward(x[0])]).Run(new Values([1, 2, 3], 1, 3))[0].Shape);
    }

    [Fact]
    public void Losses_RefuseATargetOfAnotherShape()
    {
        foreach (var loss in new Func<Tensor, Tensor, Tensor>[] { Losses.YesNo, Losses.Amount })
            Assert.Contains("prediction is [4, 1], but the target [4]", Fails<ArgumentException>(x => loss(x, Reshape(x, 4)), 4));
        // The classes are the numbers of the right ones now, one for each line of scores, and no longer 1s and 0s.
        Assert.Contains("without its last axis, for example with Reshape", Fails<ArgumentException>(x => Losses.Classes(x, x[.., ..1]), 4, 3));
        Assert.Contains("use Losses.Probabilities", Fails<ArgumentException>(x => Losses.Classes(x, x), 4, 3));
        Assert.Contains("use Losses.Classes", Fails<ArgumentException>(x => Losses.Probabilities(x, x[.., ..1]), 4, 3));
    }

    [Fact]
    public void SizesBelow1_AreErrors()
    {
        void Says(string text, Action use) => Assert.Contains(text, Assert.ThrowsAny<ArgumentException>(use).Message);

        Says("leave out a batch without rows", () => new Values([], 0, 3));
        Says("[-2, -3]", () => new Values(new float[6], -2, -3));
        Says("[-1, 3]", () => new Values(new float[6], -1, 3));
        Says("at least 1", () => Constant([], 0));
        Says("at least 1", () => Reshape(Constant([1, 2], 2), 0, -1));
        Says("at least 1", () => Reshape(Constant([1, 2], 2), -2, -1));
        Says("more numbers than fit", () => new Values([], 100_000, 100_000));
        Says("0", () => MaxPool(Constant([1], 1, 1, 1, 1), 0));

        void InStep(string text, Func<Tensor, Tensor> use) => Assert.Contains(text, Fails<ArgumentException>(use, 1, 1));
        InStep("at least 1", _ => Tensor.Random([0, 2]));
        InStep("at least 1", _ => RandomNormal([-1]));
        foreach (var layer in new Module[] { new Dense(0), new Embedding(0, 2), new Embedding(2, 0), new Conv2D(0), new Conv2D(1, size: 0), new Conv2D(1, size: -1), new Conv2D(1, stride: 0) })
            InStep("at least 1", x => layer.Forward(layer is Conv2D ? Reshape(x, 1, 1, 1, 1) : x));
    }

    [Fact]
    public void Loops_ThatAreTooLong_AreErrors()
    {
        Tensor Loop(Tensor x, int max) => While([x], _ => 0f, s => s, max)[0];
        Assert.Contains("up to 16777216", Fails<ArgumentException>(x => Loop(x, (1 << 24) + 1)));
        Loops(1 << 24);
        Assert.Contains("remembers every round", Fails<ArgumentException>(x => Gradients.Of(Sum(Loop(x, 1 << 24)), x), 200));

        void Loops(int max) => new Step(x => [Loop(x[0], max)]).Run(1f);
    }

    [Fact]
    public void NumbersThatCannotWork_AreErrors()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(-0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(slow: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(slow: -0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => Clamp(1f, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Clamp(1f, float.NaN));
        var (norm, dense) = (new BatchNorm(), new Dense(1));
        Assert.Contains("rows and channels, not [2]", Fails<ArgumentException>(x => norm.Forward(Reshape(x, 2)), 2));
        Assert.Contains("rows and columns, not [2]", Fails<ArgumentException>(x => dense.Forward(Reshape(x, 2)), 2));
        Assert.Contains("rows and columns, not []", Fails<ArgumentException>(x => dense.Forward(Reshape(Sum(x))), 2));
    }

    [Fact]
    public void ShapesThatDoNotFit_NameTheShapes()
    {
        void Says(string text, Func<Tensor, Tensor> use) => Assert.Contains(text, Fails<ArgumentException>(use, 2, 3));

        var conv = new Conv2D(2);

        Says("Cannot combine [2, 3] with [2]", x => x + Constant([1, 2], 2));
        Says("Cannot multiply [2, 3] by [2, 3]", x => MatMul(x, x));
        Says("Cannot reshape [2, 3] to [4, -1]", x => Reshape(x, 4, -1));
        Says("There is no axis 2 in [2, 3]", x => Sum(x, 2));
        Says("on axis 1 of [2, 3]", x => Slice(x, 1, 2, 2));
        Says("There is no part 0..10 on axis 1 of [2, 3]", x => x[.., ..10]);
        Says("There is no part 2..1", x => x[2..1]);
        Says("Use Slice", x => Pad(x, 0, -1, 0));
        Says("Name every axis", x => Permute(x, 0, 0));
        Says("All other sizes must be the same", x => Concat(0, x, Sum(x, 1)));
        Says("has only 2 axes", x => x[.., .., ..1]);
        Says("rows, channels, height and width", conv.Forward);
        Says("do not fit images of [2, 1, 1, 3]", x => MaxPool(Reshape(x, 2, 1, 1, 3), 2));
        Says("line 2 of a table that has only 2", x => Take(x, Tensor.Range(3)));
    }

    private static string Fails<T>(Func<Tensor, Tensor> body, params int[] shape) where T : Exception
    {
        shape = shape.Length switch { 0 => [1, 1], 1 => [shape[0], 1], _ => shape };
        return Assert.Throws<T>(() => new Step(x => [body(x[0])]).Run(new Values(new float[Count(shape)], shape))).Message;
    }

    // ── Whole networks with steps of their own ─────────────────────────────

    [Fact]
    public void TwoCompetingNetworks_LearnToDrawARing()
    {
        static Func<int, Values> Ring(int seed)
        {
            var random = new Random(seed);
            return count =>
            {
                var points = new float[count * 2];
                for (int i = 0; i < count; i++)
                {
                    float angle = random.NextSingle() * MathF.Tau;
                    points[2 * i] = 2 * MathF.Cos(angle);
                    points[2 * i + 1] = 2 * MathF.Sin(angle);
                }
                return new(points, count, 2);
            };
        }

        static double CloseToTheRing(Maker maker)
        {
            var draw = new Step(_ => [maker.Forward(RandomNormal([500, 2]))], training: false, seed: 7);
            return draw.Run()[0].Data.Chunk(2).Average(p => Math.Abs(Math.Sqrt(p[0] * p[0] + p[1] * p[1]) - 2) < 0.5 ? 1.0 : 0);
        }

        double before = CloseToTheRing(Competing.Train(Ring(1), 1));
        double after = CloseToTheRing(Competing.Train(Ring(1), 300));
        Assert.True(before < 0.3 && after > 0.5, $"{before:P0} of the points were close before, and {after:P0} after.");
    }

    [Fact]
    public void TrialAndError_WinsMoreGames()
    {
        var (before, after) = TrialAndError.Train(60);
        Assert.True(before < 0.75 && after > 0.9, $"{before:P0} won before, and {after:P0} after.");
    }
}
