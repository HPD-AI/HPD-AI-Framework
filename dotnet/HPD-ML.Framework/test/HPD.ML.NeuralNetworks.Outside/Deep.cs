using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;
namespace CustomerNet;

public partial class Maker : Module
{
    readonly Dense a = new(32), b = new(32), c = new(2);
    public override Tensor Forward(Tensor noise) => c.Forward(Relu(b.Forward(Relu(a.Forward(noise)))));
}
public partial class Judge : Module
{
    readonly Dense a = new(32), b = new(32), c = new(1);
    public override Tensor Forward(Tensor x) => c.Forward(Tanh(b.Forward(Tanh(a.Forward(x)))));
}
public static class Competing
{
    /// <summary>The judge learns to tell real points from made ones, and the maker learns to fool it.</summary>
    public static Maker Train(Func<int, Values> real, int steps)
    {
        var maker = new Maker(); var judge = new Judge();
        var makerRule = new Adam(0.002f, slow: 0f); var judgeRule = new Adam(0.004f, slow: 0f);
        var step = new Step(x =>
        {
            var made = maker.Forward(RandomNormal([x[0].Shape[0], 2]));

            var onReal = judge.Forward(x[0]);
            var slope = Gradients.Of(Sum(onReal), x[0]);                      // a gradient ...
            var judgeLoss = Mean(Softplus(-onReal)) + Mean(Softplus(judge.Forward(made))) + Mean(Sum(slope * slope, 1)) * 0.1f;
            judgeRule.Update(Gradients.Of(judgeLoss, judge));                 // ... inside another gradient

            var makerLoss = Mean(Softplus(-judge.Forward(made)));             // the judge as it is after its update
            makerRule.Update(Gradients.Of(makerLoss, maker));
            return [judgeLoss, makerLoss];
        });
        for (int i = 0; i < steps; i++) step.Run(real(128));
        return maker;
    }
}

/// <summary>Repeats one small step as many times as each row asks for.</summary>
public partial class Repeater : Module
{
    readonly Dense round = new(1);
    public override Tensor Forward(Tensor x)
    {
        Tensor start = Slice(x, 1, 0, 1), times = Slice(x, 1, 1, 1);
        var end = While([start, Fill0(times)],
            s => Max(times - s[1]),                                           // while any row still needs it
            s => [Where(times - s[1], round.Forward(s[0]), s[0]), s[1] + 1f], max: 50);
        return end[0];
    }
    static Tensor Fill0(Tensor like) => like * 0f;
}

/// <summary>An optimizer the library does not have.</summary>
public class Momentum(float rate) : Optimizer
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight - (memory["speed"] = memory["speed"] * 0.9f + gradient) * rate;
}

public partial class Walker : Module { readonly Dense a = new(16), b = new(2); public override Tensor Forward(Tensor x) => b.Forward(Tanh(a.Forward(x))); }
public static class TrialAndError
{
    /// <summary>Walk from place 3 of 0..6 and reach the target, which is at the left or the right end. No table, no right answers: only a reward at the end.</summary>
    public static (float Before, float After) Train(int rounds)
    {
        var walker = new Walker(); var rule = new Adam(0.02f); var random = new Random(1);
        var act = new Step(x => [Softmax(walker.Forward(x[0]))], training: false);
        var learn = new Step(x => { rule.Update(Gradients.Of(-Mean(Sum(LogSoftmax(walker.Forward(x[0])) * x[1], 1) * x[2]), walker)); return []; });
        float Play(bool teach)
        {
            float won = 0; var seen = new List<float>(); var did = new List<float>(); var reward = new List<float>();
            for (int game = 0; game < 16; game++)
            {
                int place = 3, target = random.Next(2) * 6, moves = 0;
                while (place is > 0 and < 6 && moves++ < 20)                  // real numbers here, so ordinary C#
                {
                    float[] now = [place / 6f, target / 6f]; float right = act.Run(new Values(now, 1, 2))[0].Data[1];
                    bool go = random.NextSingle() < right; seen.AddRange(now); did.AddRange(go ? [0, 1] : [1, 0]); place += go ? 1 : -1;
                }
                if (place == target) won++;
                reward.AddRange(Enumerable.Repeat(place == target ? 1f : -1f, moves <= 20 ? moves : 20));
            }
            if (teach) learn.Run(new Values([.. seen], reward.Count, 2), new Values([.. did], reward.Count, 2), new Values([.. reward], reward.Count, 1));
            return won / 16;
        }
        float before = Enumerable.Range(0, 10).Average(_ => Play(false));
        for (int i = 0; i < rounds; i++) Play(true);
        return (before, Enumerable.Range(0, 10).Average(_ => Play(false)));
    }
}
