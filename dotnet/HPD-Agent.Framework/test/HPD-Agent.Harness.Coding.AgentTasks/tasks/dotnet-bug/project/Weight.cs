namespace Rates;

public static class Weight
{
    /// <summary>The kilos that were begun: 1.2 are 2, and 3.0 are 3.</summary>
    public static int Begun(decimal kilos) => (int)decimal.Floor(kilos) + 1;
}
