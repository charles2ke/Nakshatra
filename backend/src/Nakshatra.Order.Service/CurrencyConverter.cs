using Nakshatra.Shared.Models;

/// <summary>
/// The money rules of one checkout. Fees and coupon amounts are configured as plain numbers: an order whose
/// lines already share its currency uses them as they are, while an order with converted lines treats them as
/// US dollars and converts them too.
/// </summary>
public record CheckoutMoney(string Currency, decimal BaseRate, int Decimals)
{
    public static CheckoutMoney Unconverted(string currency) => new(currency, 1m, CurrencyConverter.DecimalsOf(currency));

    public decimal FromBase(decimal amount) => CurrencyConverter.Round(amount * BaseRate, Decimals);
}

/// <summary>
/// Converts prices with configured exchange rates, expressed as units per US dollar. The built-in rates are
/// illustrative; deployments set <c>Currency:Rates:&lt;CODE&gt;</c> (and can add currencies the same way).
/// </summary>
public class CurrencyConverter
{
    public const string BaseCurrency = "USD";

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase) { "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF" };

    private readonly SortedDictionary<string, decimal> _rates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AUD"] = 1.52m,
        ["CAD"] = 1.37m,
        ["CNY"] = 7.15m,
        ["EUR"] = 0.92m,
        ["GBP"] = 0.78m,
        ["INR"] = 84m,
        ["JPY"] = 150m
    };

    public CurrencyConverter(IConfiguration configuration)
    {
        foreach (var entry in configuration.GetSection("Currency:Rates").GetChildren())
        {
            var rate = entry.Get<decimal>();
            if (rate <= 0)
            {
                throw new InvalidOperationException($"The exchange rate '{entry.Path}' must be greater than zero.");
            }

            _rates[entry.Key.ToUpperInvariant()] = rate;
        }

        _rates[BaseCurrency] = 1m;
    }

    public IReadOnlyDictionary<string, decimal> Rates => _rates;

    public bool Supports(string currency) => _rates.ContainsKey(currency);

    public CheckoutMoney MoneyFor(string currency) => new(currency, _rates[currency], DecimalsOf(currency));

    public static int DecimalsOf(string currency) => ZeroDecimalCurrencies.Contains(currency) ? 0 : 2;

    public static decimal Round(decimal amount, int decimals) => Math.Round(amount, decimals, MidpointRounding.AwayFromZero);

    /// <summary>Reprices a line in another currency, keeping the catalog price and the rate for the invoice.</summary>
    public void Convert(CartItem item, string currency)
    {
        var from = item.Currency!;
        if (string.Equals(from, currency, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var rate = _rates[currency] / _rates[from];
        item.OriginalPrice = item.Price;
        item.OriginalCurrency = from;
        item.ExchangeRate = Math.Round(rate, 6);
        item.Price = Round(item.Price * rate, DecimalsOf(currency));
        item.Currency = currency;
    }
}
