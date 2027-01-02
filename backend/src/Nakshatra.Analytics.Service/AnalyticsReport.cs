namespace Nakshatra.Analytics.Service;

public record DailySales(DateOnly Date, decimal Amount);

/// <summary>Sales in one currency: item prices before discounts, delivery and tax. Currencies are never added together.</summary>
public record CurrencySales(
    string Currency, int Orders, decimal Gross, decimal Refunded, decimal Net, decimal AverageOrderValue, IReadOnlyList<DailySales> Daily);

public record ProductSales(string ProductId, string Name, string Currency, int Units, decimal Amount);

/// <param name="Shoppers">People who added something to the cart or placed an order.</param>
/// <param name="Buyers">Those of them who paid for an order.</param>
/// <param name="ConversionRate">Buyers as a fraction of shoppers.</param>
/// <param name="ReturnRate">Orders with a return as a fraction of delivered orders.</param>
public record AnalyticsReport(
    DateOnly From,
    DateOnly To,
    string? VendorId,
    int Orders,
    int PaidOrders,
    int Shoppers,
    int Buyers,
    decimal ConversionRate,
    int DeliveredOrders,
    int ReturnedOrders,
    decimal ReturnRate,
    IReadOnlyList<CurrencySales> Sales,
    IReadOnlyList<ProductSales> TopProducts)
{
    public const int DefaultDays = 30;
    public const int MaxDays = 366;
    private const int TopProductCount = 10;

    public static AnalyticsReport Build(
        DateOnly from, DateOnly to, string? vendorId, IReadOnlyList<OrderFact> orderFacts, IReadOnlyList<CartActivity> cartActivity)
    {
        // A vendor only sees its own lines of an order that several vendors share.
        var orders = orderFacts
            .Select(o => (Fact: o, Lines: o.Lines.Where(l => vendorId is null || l.VendorId == vendorId).ToList()))
            .Where(o => o.Lines.Count > 0)
            .ToList();
        var paid = orders.Where(o => o.Fact.Paid).ToList();
        var delivered = orders.Count(o => o.Fact.Delivered);
        var returned = orders.Count(o => o.Fact.Returned);

        var buyers = paid.Select(o => o.Fact.UserId).Distinct().Count();
        var shoppers = cartActivity
            .Where(c => vendorId is null || c.VendorId == vendorId)
            .Select(c => c.UserId)
            .Union(orders.Select(o => o.Fact.UserId))
            .Count();

        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays).ToList();
        var sales = paid
            .GroupBy(o => o.Fact.Currency)
            .Select(group =>
            {
                var gross = group.Sum(o => o.Lines.Sum(l => l.Amount));
                var refunded = group.Where(o => o.Fact.Refunded).Sum(o => o.Lines.Sum(l => l.Amount));
                var byDay = group
                    .GroupBy(o => DateOnly.FromDateTime(o.Fact.CreatedAt))
                    .ToDictionary(d => d.Key, d => d.Sum(o => o.Lines.Sum(l => l.Amount)));
                return new CurrencySales(
                    group.Key, group.Count(), gross, refunded, gross - refunded, Math.Round(gross / group.Count(), 2),
                    days.Select(day => new DailySales(day, byDay.GetValueOrDefault(day))).ToList());
            })
            .OrderByDescending(s => s.Orders).ThenBy(s => s.Currency, StringComparer.Ordinal)
            .ToList();

        var topProducts = paid
            .Where(o => !o.Fact.Refunded)
            .SelectMany(o => o.Lines.Select(l => (o.Fact.Currency, Line: l)))
            .GroupBy(l => (l.Line.ProductId, l.Currency))
            .Select(g => new ProductSales(
                g.Key.ProductId, g.Last().Line.Name, g.Key.Currency, g.Sum(l => l.Line.Quantity), g.Sum(l => l.Line.Amount)))
            .OrderByDescending(p => p.Units).ThenBy(p => p.Name, StringComparer.Ordinal)
            .Take(TopProductCount)
            .ToList();

        return new AnalyticsReport(
            from, to, vendorId, orders.Count, paid.Count, shoppers, buyers, Ratio(buyers, shoppers),
            delivered, returned, Ratio(returned, delivered), sales, topProducts);
    }

    private static decimal Ratio(int part, int whole) => whole == 0 ? 0 : Math.Round((decimal)part / whole, 4);
}
