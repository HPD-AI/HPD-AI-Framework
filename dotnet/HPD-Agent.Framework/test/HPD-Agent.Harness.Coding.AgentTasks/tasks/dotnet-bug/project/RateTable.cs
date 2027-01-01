namespace Rates;

/// <summary>What a parcel costs: 4.00 for each kilo begun in Germany and 6.50 elsewhere, and half as much again by express.</summary>
public sealed class RateTable
{
    private readonly Memo<(string, int), decimal> _memo = new();

    public decimal Find(Parcel parcel)
    {
        var kilos = Weight.Begun(parcel.Kilos);
        return _memo.Get((parcel.Country, kilos), () => Compute(parcel.Country, kilos, parcel.Express));
    }

    private static decimal Compute(string country, int kilos, bool express)
    {
        var price = kilos * (country == "DE" ? 4.00m : 6.50m);
        return express ? price * 1.5m : price;
    }
}
