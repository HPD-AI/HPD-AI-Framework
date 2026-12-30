namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>[Operation]: what the build writes, and HPDNN013 to 017, which it refuses instead.</summary>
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

    [Fact]
    public void GpuCode_IsPassedOn()
        => Assert.Contains("cuda: new(FCuda, \"r\") { Group = 64 }", Build.Good($$"""
            public static partial class Mine
            {
                [Operation("r -> r", NoGradient = true, Threads = "r", Group = 64)] public static partial Tensor F(Tensor a);
                {{Cpu}}
                private const string FCuda = "";
            }
            """).Generated);

    [Fact]
    public void MetalCode_IsPassedOn()
        => Assert.Contains("metal: new(FMetal, \"r\") { Group = 256 }", Build.Good($$"""
            public static partial class Mine
            {
                [Operation("r -> r", NoGradient = true, Threads = "r")] public static partial Tensor F(Tensor a);
                {{Cpu}}
                private const string FMetal = "";
            }
            """).Generated);

    private static string Translated(string body)
        => $$"""
            public static partial class Mine
            {
                [Operation("rk, rk -> r", Adds = "k", NoGradient = true, Gpu = true)] public static partial Tensor F(Tensor a, Tensor b);
                static void FCpu(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> result, int k)
                {
                    {{body}}
                }
            }
            """;

    [Fact]
    public void PlainCode_IsTranslatedForBothGpus()
    {
        string made = Build.Good(Translated("""
            const float scale = 2f;
            for (int r = 0; r < result.Length; r++)
            {
                float sum = 0;
                for (int i = r * k; i < (r + 1) * k; i++)
                    sum += a[i] * b[i];
                result[r] = MathF.Max(sum * scale, -1f);
            }
            """)).Generated;
        Assert.Contains("cuda: new(", made);
        Assert.Contains("metal: new(", made);
        Assert.Contains("thread_position_in_grid", made);
    }

    [Theory]
    [InlineData("for (int r = 0; r < result.Length; r++) result[0] = a[r];")]
    [InlineData("float all = 0; for (int r = 0; r < result.Length; r++) { all += a[r]; result[r] = all; }")]
    [InlineData("for (int r = 0; r < result.Length; r++) { if (a[r] > 0) break; result[r] = 1f; }")]
    [InlineData("for (int r = 0; r < result.Length; r++) result[r] = (float)(a[r] * 2.0);")]
    [InlineData("for (int r = 0; r < result.Length; r++) result[r] = float.Parse(\"1\");")]
    [InlineData("for (int r = 0; r < result.Length; r++) result[r] = result[r + 1];")]
    [InlineData("for (int r = 1; r < result.Length; r++) result[r] = 0f;")]
    [InlineData("result.Clear();")]
    public void WhatAThreadCannotDo_DoesNotBuild(string body)
        => Assert.Contains("HPDNN018", Build.Of(Translated(body)).Messages.Select(e => e.Id));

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
    [InlineData($$"""[Operation("r -> r", NoGradient = true)] private static partial Tensor F(Tensor a); {{Cpu}} const string FCuda = "";""", "HPDNN017")]
    [InlineData($$"""[Operation("r -> r", NoGradient = true, Threads = "q")] private static partial Tensor F(Tensor a); {{Cpu}} const string FCuda = "";""", "HPDNN017")]
    [InlineData($$"""[Operation("r -> r", NoGradient = true, Threads = "r")] private static partial Tensor F(Tensor a); {{Cpu}}""", "HPDNN017")]
    public void WhatCannotWork_DoesNotBuild(string members, string expected)
        => Assert.Contains(expected, Build.Of($"public static partial class Mine {{ {members} }}").Messages.Select(m => m.Id));
}
