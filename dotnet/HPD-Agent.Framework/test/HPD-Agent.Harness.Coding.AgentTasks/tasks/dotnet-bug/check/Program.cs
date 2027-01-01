using Rates;

var desk = new ParcelDesk(new RateTable());
decimal[] prices = [.. new Parcel[]
{
    new("1", "DE", 1.2m, false), new("2", "DE", 1.8m, true), new("3", "DE", 1.1m, false), new("4", "FR", 3.0m, true),
    new("5", "FR", 3.0m, false), new("6", "FR", 0.4m, false), new("7", "FR", 0.4m, true), new("8", "DE", 2.0m, false),
}.Select(desk.Price)];
decimal[] right = [8m, 12m, 8m, 29.25m, 19.5m, 6.5m, 9.75m, 8m];
if (!prices.SequenceEqual(right) || desk.Total != right.Sum())
{
    Console.WriteLine($"wrong: {string.Join(" ", prices)}, total {desk.Total}");
    return 1;
}
return 0;
