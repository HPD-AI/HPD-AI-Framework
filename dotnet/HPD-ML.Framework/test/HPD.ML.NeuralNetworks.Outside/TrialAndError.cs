using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>Chooses between a step to the left and a step to the right.</summary>
public partial class Walker : Module
{
    readonly Dense hidden = new(16), output = new(2);

    protected override Tensor Compute(Tensor x) => x | hidden | Tanh | output;
}

/// <summary>
/// Learning without a table and without right answers. A walker starts at place 3 of 0 to 6, and must reach the target at the left or
/// the right end. Only at the end of a game does it hear whether it won.
/// </summary>
public static class TrialAndError
{
    private const int Games = 16, MostMoves = 20;

    /// <returns>The part of the games that it wins, before and after learning.</returns>
    public static (float Before, float After) Train(int rounds)
    {
        var walker = new Walker();
        var rule = new Adam(0.02f);
        var random = new Random(1);

        var act = new Step(x => [Softmax(x[0] | walker)], training: false);
        var learn = new Step(x =>
        {
            Tensor seen = x[0], did = x[1], reward = x[2];
            // Make the moves of a won game more likely, and those of a lost game less likely.
            var loss = -Mean(Sum(LogSoftmax(seen | walker) * did, 1) * reward);
            rule.Update(Gradients.Of(loss, walker));
            return [loss];
        });

        float before = Average();
        for (int i = 0; i < rounds; i++) Play(teach: true);
        return (before, Average());

        float Average() => Enumerable.Range(0, 10).Average(_ => Play(teach: false));

        float Play(bool teach)
        {
            int won = 0;
            List<float> seen = [], did = [], reward = [];
            for (int game = 0; game < Games; game++)
            {
                int place = 3, target = random.Next(2) * 6, moves = 0;
                // These are real numbers, not tensors, so this is ordinary C#.
                while (place is > 0 and < 6 && moves < MostMoves)
                {
                    float[] now = [place / 6f, target / 6f];
                    bool right = random.NextSingle() < act.Run(new Values(now, 1, 2))[0].Data[1];
                    seen.AddRange(now);
                    did.AddRange(right ? [0, 1] : [1, 0]);
                    place += right ? 1 : -1;
                    moves++;
                }
                if (place == target) won++;
                reward.AddRange(Enumerable.Repeat(place == target ? 1f : -1f, moves));
            }
            int rows = reward.Count;
            if (teach) learn.Run(new Values([.. seen], rows, 2), new Values([.. did], rows, 2), new Values([.. reward], rows, 1));
            return won / (float)Games;
        }
    }
}
