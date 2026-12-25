namespace HPD.ML.Recommendation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The expected numbers come from alternating least squares written in numpy (numpy.linalg.solve, 4000 rounds, in
/// double). There are as many factors as items, so there is only one minimum, and two seeds agreed to 2e-15. The penalty is
/// lambda * sqrt(sum of the weights of the squared errors), and ratings are standardized.
/// </summary>
public class ReferenceTests
{
    // The first pair is also the last one, with another rating.
    private static readonly int[] Users = [8, 1, 1, 6, 0, 5, 6, 1, 7, 7, 7, 5, 8, 3, 0, 3, 8, 1, 3, 2, 4, 8, 2, 4, 4, 0, 4, 8, 1, 7, 3, 1, 2, 7, 0, 0, 0, 8];
    private static readonly int[] Items = [4, 5, 2, 5, 0, 1, 2, 0, 0, 4, 1, 4, 3, 2, 1, 5, 0, 4, 4, 6, 0, 1, 5, 6, 3, 3, 2, 2, 6, 2, 1, 3, 2, 6, 6, 4, 5, 4];
    private static readonly float[] Stars = [3f, 2f, 1f, 3f, 4f, 3f, 3f, 2.5f, 4f, 3.5f, 2.5f, 2.5f, 3.5f, 4f, 2f, 3.5f, 4f, 1f, 2.5f, 5f, 4.5f, 2.5f, 3.5f, 5f, 1f, 1f, 1f, 4.5f, 1f, 3f, 2.5f, 2.5f, 1.5f, 5f, 5f, 5f, 3.5f, 1.5f];
    private static readonly float[] Amounts = [0.9f, 2.3f, 1.3f, 5.9f, 2.2f, 4.0f, 0.4f, 0.9f, 0.5f, 4.6f, 2.0f, 0.8f, 0.7f, 1.7f, 0.6f, 0.5f, 1.7f, 11.8f, 0.9f, 0.7f, 0.4f, 0.4f, 1.8f, 2.4f, 1.1f, 1.5f, 1.2f, 1.2f, 0.3f, 0.7f, 1.2f, 0.6f, 0.7f, 0.5f, 0.8f, 2.4f, 0.8f, 1.0f];

    private static readonly IDataHandle Table = TestHelper.Data(("User", Users), ("Item", Items), ("Stars", Stars), ("Amount", Amounts));

    /// <summary>Every user with every item.</summary>
    private static readonly IDataHandle All = TestHelper.Data(
        ("User", Enumerable.Range(0, 9 * 7).Select(i => i / 7).ToArray()), ("Item", Enumerable.Range(0, 9 * 7).Select(i => i % 7).ToArray()));

    private static void AssertScores(ILearner learner, params double[] expected)
    {
        var scores = learner.Fit(Table).Scores(All);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], scores[i], 2e-6);
    }

    [Fact]
    public void Ratings() => AssertScores(
        ILearner.MatrixFactorization("User", "Item", "Stars",
            new() { Factors = 7, L2Regularization = 0.3, Iterations = 2000, ConvergenceTolerance = 0, Seed = 1 }),
        4.1016954, 2.2273256, 1.7921842, 1.3074699, 4.3041288, 3.4358478, 5.0443147,
        2.4899356, 1.6226894, 1.4691510, 2.2275756, 1.1308322, 1.9933473, 1.4937022,
        4.0877122, 2.3751743, 1.8086571, 1.6465121, 4.0786506, 3.4303548, 4.6899277,
        3.8019859, 2.6444743, 3.6976980, 3.2023068, 2.6054638, 3.3930274, 3.5749593,
        4.0509092, 2.2300852, 1.3635706, 1.2553063, 4.2699474, 3.3467853, 4.8175269,
        3.8266418, 2.7481841, 3.1851914, 3.2312216, 2.6500246, 3.3633605, 3.3431442,
        3.5826098, 2.3433497, 2.9092206, 2.6358994, 2.6165164, 3.1107147, 3.4370767,
        4.1007441, 2.5569653, 2.9629613, 2.3657192, 3.6234841, 3.5697561, 4.5292435,
        3.7779958, 2.7138572, 4.0272777, 3.4843729, 2.3844495, 3.4095236, 3.4094557);

    private static readonly ImplicitMatrixFactorizationOptions Choices = new()
    {
        Factors = 7, L2Regularization = 0.15, ConfidenceWeight = 3, Iterations = 2000, ConvergenceTolerance = 0, Seed = 1
    };

    [Fact]
    public void ChoicesWithoutAmounts() => AssertScores(
        ILearner.ImplicitMatrixFactorization("User", "Item", options: Choices),
        0.9435190, 0.9085828, 0.3488693, 0.9383360, 1.0068236, 0.9052078, 0.9436661,
        0.9523759, 0.4209010, 0.9777186, 0.9574897, 0.8711669, 0.9445014, 0.9707746,
        0.2249041, -0.0065573, 0.9393054, 0.0579244, 0.1123627, 0.9544804, 0.9033377,
        0.1769524, 0.9348333, 0.9348184, 0.0701633, 0.9526269, 0.9396606, 0.1322480,
        0.9809921, 0.0313633, 0.9298914, 0.9163261, 0.1883830, 0.1688927, 0.9358298,
        0.2221857, 0.9516143, 0.0571073, -0.0037671, 0.9057635, 0.1031867, -0.0476645,
        -0.0511742, 0.0249132, 0.9290770, 0.0696664, 0.1315772, 0.9200244, 0.1702554,
        0.9069549, 0.9482863, 0.9496632, 0.3574265, 0.9600845, 0.1817317, 0.9310799,
        0.9539280, 0.9352063, 0.9238896, 0.9146233, 0.9856993, 0.1511769, 0.2628084);

    [Fact]
    public void ChoicesWithAmounts() => AssertScores(
        ILearner.ImplicitMatrixFactorization("User", "Item", "Amount", Choices),
        0.9526952, 0.8367088, 0.3286768, 0.9390897, 1.0027135, 0.8507729, 0.9237344,
        0.9437491, 0.4385672, 0.9710940, 0.9176059, 0.9682079, 0.9517650, 0.9171353,
        0.1757473, -0.0192720, 0.9140595, 0.0563196, 0.1304992, 0.9523252, 0.8592534,
        0.1800908, 0.9210468, 0.9451111, 0.0434662, 0.9293247, 0.8947692, 0.1136830,
        0.9593240, 0.0021714, 0.9160956, 0.8968882, 0.2174817, 0.1621287, 0.9537947,
        0.2262816, 0.9667348, 0.0685194, -0.0115038, 0.8486548, 0.0919893, -0.0303566,
        -0.0543468, 0.0097922, 0.8488568, 0.0723876, 0.1615008, 0.9636528, 0.1683858,
        0.8344208, 0.9544956, 0.9152247, 0.3394193, 0.9768607, 0.1832250, 0.8666058,
        0.9520417, 0.8800636, 0.9182899, 0.8821681, 0.9767147, 0.1351147, 0.2504187);
}
