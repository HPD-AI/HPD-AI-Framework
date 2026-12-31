namespace Rates;

public sealed class ParcelDesk(RateTable rates)
{
    public decimal Total { get; private set; }

    public decimal Price(Parcel parcel)
    {
        var price = rates.Find(parcel);
        Total += price;
        return price;
    }
}
