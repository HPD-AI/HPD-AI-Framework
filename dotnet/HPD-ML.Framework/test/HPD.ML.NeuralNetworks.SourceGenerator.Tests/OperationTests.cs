namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>[Operation]: what the build writes, and HPDNN013 to 016, which it refuses instead.</summary>
public class OperationTests
{
    private const string Cpu = "private static void FCpu(ReadOnlySpan<float> a, Span<float> result) { }";

    [Fact]
    public void WhatIsWritten_BuildsWithoutAMessage_WhereverTheClassIs()
        => Build.Good("""
            namespace Shop.Math
            {
                internal partial class Outer
                {
                    public partial record Mine
                    {
                        [Operation("rk, kn -> rn", Adds = "k")]
                        internal static partial Tensor @base(Tensor @in, Tensor b);
                        private static void baseCpu(ReadOnlySpan<float> @in, ReadOnlySpan<float> b, Span<float> result, int n, int k) { }
                        private static (Tensor?, Tensor?) baseGradient(Tensor @in, Tensor b, Tensor output, Tensor gradient) => (null, null);
                    }
                }
            }
            """);

    [Theory]
    [InlineData("""[Operation("r, r")] private static partial Tensor F(Tensor a);""", "HPDNN013")]
    [InlineData("""[Operation("r -> r", Adds = "r")] private static partial Tensor F(Tensor a);""", "HPDNN013")]
    [InlineData("""[Operation("r, r -> r")] private static partial Tensor F(Tensor a);""", "HPDNN014")]
    [InlineData("""[Operation("r -> r", NoGradient = true)] private static partial Tensor F(Tensor a);""", "HPDNN015")]
    [InlineData("""
        [Operation("r -> r", NoGradient = true)] private static partial Tensor F(Tensor a);
        private static void FCpu(ReadOnlySpan<float> a, Span<float> result, int q) { }
        """, "HPDNN015")]
    [InlineData($$"""[Operation("r -> r")] private static partial Tensor F(Tensor a); {{Cpu}}""", "HPDNN016")]
    public void WhatCannotWork_DoesNotBuild(string members, string expected)
        => Assert.Contains(expected, Build.Of($"public static partial class Mine {{ {members} }}").Messages.Select(m => m.Id));
}
