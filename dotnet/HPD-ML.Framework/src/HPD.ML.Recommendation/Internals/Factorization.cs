namespace HPD.ML.Recommendation;

/// <summary>What both ways to factorize share.</summary>
internal static class Factorization
{
    /// <summary>Solves one side while the other is held still, and returns the loss with the penalty of the solved side.</summary>
    public delegate double Solver(Side side, Side still, CancellationToken ct);

    /// <summary>Lets users and items take turns until a round no longer makes a difference.</summary>
    /// <param name="after">Gets the round from 0, the loss, and how much of it is the penalty. It gives false to stop.</param>
    public static void Run(
        Side users, Side items, int rounds, double tolerance, Random random, Solver solve, CancellationToken ct,
        Func<int, double, double, bool> after)
    {
        items.Start(random);
        double before = double.PositiveInfinity;
        for (int round = 0; round < rounds; round++)
        {
            solve(users, items, ct);
            double loss = solve(items, users, ct), penalty = users.Penalty();
            loss += penalty;
            penalty += items.Penalty();

            bool goOn = after(round, loss, penalty);
            if (!goOn || (tolerance > 0 && loss >= before * (1 - tolerance)))
                break;
            before = loss;
        }
    }

    public static void CheckOptions(int factors, int iterations, double l2, double tolerance)
    {
        if (factors < 1)
            throw Impossible("Factors", factors, "must be at least 1. 8 to 64 is usual.");
        if (iterations < 1)
            throw Impossible("Iterations", iterations, "must be at least 1. 10 to 30 is usual.");
        if (!(l2 > 0 && double.IsFinite(l2)))
            throw Impossible("L2Regularization", l2,
                "must be above 0, because nothing else holds back a user with fewer ratings than factors. 1 is usual.");
        if (!(tolerance >= 0 && double.IsFinite(tolerance)))
            throw Impossible("ConvergenceTolerance", tolerance, "must be 0 or above. 0.0001 is usual, and 0 never stops early.");
    }

    public static ArgumentOutOfRangeException Impossible(string option, object value, string rule)
        => new("options", value, $"{option} {rule}");
}
