using Nakshatra.Analytics.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNakshatraInfrastructure(builder.Configuration);
builder.Services.AddHostedService<OrderCreatedConsumer>();
builder.Services.AddHostedService<OrderStatusConsumer>();
builder.Services.AddHostedService<CartActivityConsumer>();

var app = builder.Build();
app.UseNakshatraDefaults("analytics-service");

// Sales, conversion, top products and return rate for the whole shop or one vendor. Everything comes from
// this service's own copy of the event stream; no other service is called.
app.MapGet("/api/analytics/report", async (
    string? vendorId,
    DateOnly? from,
    DateOnly? to,
    IDocumentRepository<OrderFact> orders,
    IDocumentRepository<CartActivity> carts,
    CancellationToken ct) =>
{
    var last = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
    var first = from ?? DateOnly.FromDayNumber(Math.Max(0, last.DayNumber - AnalyticsReport.DefaultDays + 1));
    if (first > last || last.DayNumber - first.DayNumber >= AnalyticsReport.MaxDays)
    {
        return Results.BadRequest(new { error = $"Choose a period of 1 to {AnalyticsReport.MaxDays} days." });
    }

    var start = first.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    var end = last.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
    return Results.Ok(AnalyticsReport.Build(
        first,
        last,
        string.IsNullOrWhiteSpace(vendorId) ? null : vendorId,
        await orders.FindAsync(o => o.CreatedAt >= start && o.CreatedAt <= end, ct),
        await carts.FindAsync(c => c.Day >= start && c.Day <= end, ct)));
});

app.Run();

public partial class Program;
