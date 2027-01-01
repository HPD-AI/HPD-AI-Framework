using Rates;

var desk = new ParcelDesk(new RateTable());
foreach (var parcel in new Parcel[]
{
    new("A1", "DE", 1.2m, Express: false),
    new("A2", "FR", 0.4m, Express: false),
    new("A3", "DE", 1.8m, Express: true),
    new("A4", "FR", 3.0m, Express: true),
    new("A5", "DE", 1.1m, Express: false),
})
    Console.WriteLine($"{parcel.Id} {desk.Price(parcel):0.00}");
Console.WriteLine($"Total {desk.Total:0.00}");
