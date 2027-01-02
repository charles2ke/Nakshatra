using System.Globalization;
using Nakshatra.Shared.Models;

public record TaxResult(string Country, string Region, IReadOnlyList<TaxLine> Lines)
{
    public decimal Total => Lines.Sum(l => l.Amount);
}

/// <summary>
/// Destination-based taxes added on top of catalog prices. Orders without a known destination keep the default
/// 8% on goods. The built-in rates are standard rates for illustration only: they leave out local US taxes,
/// reduced rates and exemptions. Override them with <c>Tax:Rates:&lt;COUNTRY&gt;</c> or
/// <c>Tax:Rates:&lt;COUNTRY&gt;-&lt;REGION&gt;</c> (fractions, e.g. 0.19).
/// </summary>
public class TaxCalculator(IConfiguration configuration)
{
    public const decimal DefaultRate = 0.08m;

    private static readonly Dictionary<string, decimal> UsStates = Table(
        "AL 4 AK 0 AZ 5.6 AR 6.5 CA 7.25 CO 2.9 CT 6.35 DC 6 DE 0 FL 6 GA 4 HI 4 ID 6 IL 6.25 IN 7 IA 6 KS 6.5 KY 6 LA 5 ME 5.5 MD 6 "
        + "MA 6.25 MI 6 MN 6.875 MS 7 MO 4.225 MT 0 NE 5.5 NV 6.85 NH 0 NJ 6.625 NM 4.875 NY 4 NC 4.75 ND 5 OH 5.75 OK 4.5 OR 0 PA 6 "
        + "RI 7 SC 6 SD 4.2 TN 7 TX 6.25 UT 6.1 VT 6 VA 5.3 WA 6.5 WV 6 WI 5 WY 4");

    private static readonly Dictionary<string, decimal> Vat = Table(
        "AT 20 BE 21 BG 20 HR 25 CY 19 CZ 21 DK 25 EE 24 FI 25.5 FR 20 DE 19 GR 24 HU 27 IE 23 IT 22 LV 21 LT 21 LU 17 MT 18 NL 21 "
        + "PL 23 PT 23 RO 21 SK 23 SI 22 ES 21 SE 25 GB 20");

    // Provinces where the harmonised tax replaces the federal GST, and those that add their own tax to it.
    private static readonly Dictionary<string, decimal> CanadaHst = Table("ON 13 NB 15 NL 15 NS 14 PE 15");
    private static readonly Dictionary<string, decimal> CanadaPst = Table("BC 7 MB 7 QC 9.975 SK 6");

    private static readonly Dictionary<string, string> CountryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USA"] = "US", ["U.S."] = "US", ["U.S.A."] = "US", ["United States"] = "US", ["United States of America"] = "US",
        ["UK"] = "GB", ["United Kingdom"] = "GB", ["Great Britain"] = "GB", ["England"] = "GB", ["Scotland"] = "GB", ["Wales"] = "GB",
        ["India"] = "IN", ["Canada"] = "CA", ["Austria"] = "AT", ["Belgium"] = "BE", ["Bulgaria"] = "BG", ["Croatia"] = "HR", ["Cyprus"] = "CY",
        ["Czechia"] = "CZ", ["Czech Republic"] = "CZ", ["Denmark"] = "DK", ["Estonia"] = "EE", ["Finland"] = "FI", ["France"] = "FR",
        ["Germany"] = "DE", ["Deutschland"] = "DE", ["Greece"] = "GR", ["Hungary"] = "HU", ["Ireland"] = "IE", ["Italy"] = "IT", ["Latvia"] = "LV",
        ["Lithuania"] = "LT", ["Luxembourg"] = "LU", ["Malta"] = "MT", ["Netherlands"] = "NL", ["Poland"] = "PL", ["Portugal"] = "PT",
        ["Romania"] = "RO", ["Slovakia"] = "SK", ["Slovenia"] = "SI", ["Spain"] = "ES", ["Sweden"] = "SE"
    };

    private static readonly Dictionary<string, string> RegionNames = Names(
        "US-AL Alabama|US-AK Alaska|US-AZ Arizona|US-AR Arkansas|US-CA California|US-CO Colorado|US-CT Connecticut|US-DC District of Columbia|US-DE Delaware|"
        + "US-FL Florida|US-GA Georgia|US-HI Hawaii|US-ID Idaho|US-IL Illinois|US-IN Indiana|US-IA Iowa|US-KS Kansas|US-KY Kentucky|US-LA Louisiana|"
        + "US-ME Maine|US-MD Maryland|US-MA Massachusetts|US-MI Michigan|US-MN Minnesota|US-MS Mississippi|US-MO Missouri|US-MT Montana|US-NE Nebraska|"
        + "US-NV Nevada|US-NH New Hampshire|US-NJ New Jersey|US-NM New Mexico|US-NY New York|US-NC North Carolina|US-ND North Dakota|US-OH Ohio|"
        + "US-OK Oklahoma|US-OR Oregon|US-PA Pennsylvania|US-RI Rhode Island|US-SC South Carolina|US-SD South Dakota|US-TN Tennessee|US-TX Texas|"
        + "US-UT Utah|US-VT Vermont|US-VA Virginia|US-WA Washington|US-WV West Virginia|US-WI Wisconsin|US-WY Wyoming|"
        + "CA-ON Ontario|CA-NB New Brunswick|CA-NL Newfoundland and Labrador|CA-NS Nova Scotia|CA-PE Prince Edward Island|CA-BC British Columbia|"
        + "CA-MB Manitoba|CA-QC Quebec|CA-SK Saskatchewan|CA-AB Alberta|"
        + "IN-KA Karnataka|IN-MH Maharashtra|IN-DL Delhi|IN-TN Tamil Nadu|IN-TS Telangana|IN-GJ Gujarat|IN-WB West Bengal|IN-UP Uttar Pradesh|IN-KL Kerala");

    /// <summary>State the Indian seller is registered in: sales within it are taxed as CGST + SGST, others as IGST.</summary>
    private readonly string _indiaSellerState = NormalizeRegion("IN", configuration["Tax:IndiaSellerState"] ?? "KA");
    private readonly Dictionary<string, decimal> _rates = ReadRates(configuration);

    private static Dictionary<string, decimal> ReadRates(IConfiguration configuration)
    {
        var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in configuration.GetSection("Tax:Rates").GetChildren())
        {
            if (!decimal.TryParse(setting.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate)
                || rate is < 0m or > 1m)
            {
                throw new InvalidOperationException($"{setting.Path} must be a fraction between 0 and 1 (for example, 0.19 for 19%).");
            }

            rates.Add(setting.Key, rate);
        }

        return rates;
    }

    public TaxResult Calculate(string? country, string? region, decimal goods, decimal services, int decimals)
    {
        var countryCode = NormalizeCountry(country);
        var regionCode = NormalizeRegion(countryCode, region);
        // Goods and the delivery and gift-wrap services around them are taxed together outside the US.
        var everything = goods + services;

        TaxResult Result(params TaxLine[] lines) => new(countryCode, regionCode, lines);
        TaxLine Line(string name, string jurisdiction, decimal rate, decimal taxable) => new()
        {
            Name = name,
            Jurisdiction = jurisdiction,
            Rate = rate,
            TaxableAmount = taxable,
            Amount = CurrencyConverter.Round(taxable * rate, decimals)
        };

        if (countryCode == "US")
        {
            var rate = Configured(countryCode, regionCode) ?? Configured(countryCode)
                ?? (UsStates.TryGetValue(regionCode, out var state) ? state : DefaultRate);
            return Result(Line("Sales tax", Place(countryCode, regionCode), rate, goods));
        }

        if (countryCode == "IN")
        {
            var rate = Configured(countryCode, regionCode) ?? Configured(countryCode) ?? 0.18m;
            return regionCode == _indiaSellerState
                ? Result(
                    Line("CGST", "IN", rate / 2, everything),
                    Line("SGST", Place(countryCode, regionCode), rate / 2, everything))
                : Result(Line("IGST", "IN", rate, everything));
        }

        if (countryCode == "CA")
        {
            if (CanadaHst.TryGetValue(regionCode, out var hst))
            {
                var rate = Configured(countryCode, regionCode) ?? Configured(countryCode) ?? hst;
                return Result(Line("HST", Place(countryCode, regionCode), rate, everything));
            }

            if (CanadaPst.TryGetValue(regionCode, out var pst))
            {
                return Result(
                    Line("GST", "CA", Configured(countryCode) ?? 0.05m, everything),
                    Line(regionCode == "QC" ? "QST" : "PST", Place(countryCode, regionCode), Configured(countryCode, regionCode) ?? pst, everything));
            }

            var gstRate = Configured(countryCode, regionCode) ?? Configured(countryCode) ?? 0.05m;
            return Result(Line("GST", "CA", gstRate, everything));
        }

        if (Vat.TryGetValue(countryCode, out var vat))
        {
            return Result(Line("VAT", countryCode, Configured(countryCode, regionCode) ?? Configured(countryCode) ?? vat, everything));
        }

        var regionalRate = Configured(countryCode, regionCode);
        return countryCode.Length > 0 && (regionalRate ?? Configured(countryCode)) is { } configured
            ? Result(Line("Tax", regionalRate.HasValue ? Place(countryCode, regionCode) : countryCode, configured, everything))
            // Destinations without a rate keep the default instead of silently charging no tax.
            : new TaxResult(string.Empty, string.Empty, new[] { DefaultLine(goods, decimals) });
    }

    /// <summary>The rate used before destinations existed. It keeps that rounding so those totals never change.</summary>
    private static TaxLine DefaultLine(decimal goods, int decimals) => new()
    {
        Name = "Tax",
        Rate = DefaultRate,
        TaxableAmount = goods,
        Amount = Math.Round(goods * DefaultRate, decimals)
    };

    private decimal? Configured(string country, string? region = null)
    {
        if (region is { Length: 0 })
        {
            return null;
        }

        var key = region is null ? country : $"{country}-{region}";
        return _rates.TryGetValue(key, out var rate) ? rate : null;
    }

    private static string Place(string country, string region) => region.Length > 0 ? $"{country}-{region}" : country;

    /// <summary>The address book stores countries as typed, so common names map to their ISO 3166 code.</summary>
    public static string NormalizeCountry(string? country)
    {
        var value = country?.Trim() ?? string.Empty;
        if (CountryNames.TryGetValue(value, out var code))
        {
            return code;
        }

        return value.Length == 2 && value.All(char.IsAsciiLetter) ? value.ToUpperInvariant() : string.Empty;
    }

    /// <summary>Region code within the country; anything that is neither a code nor a known name is dropped.</summary>
    public static string NormalizeRegion(string country, string? region)
    {
        var value = region?.Trim() ?? string.Empty;
        if (RegionNames.TryGetValue($"{country}-{value}", out var code))
        {
            return code;
        }

        return value.Length is 2 or 3 && value.All(char.IsAsciiLetter) ? value.ToUpperInvariant() : string.Empty;
    }

    /// <summary>Parses "CODE percent CODE percent …" into fractions.</summary>
    private static Dictionary<string, decimal> Table(string source)
    {
        var parts = source.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Enumerable.Range(0, parts.Length / 2).ToDictionary(
            i => parts[i * 2],
            i => decimal.Parse(parts[(i * 2) + 1], System.Globalization.CultureInfo.InvariantCulture) / 100m);
    }

    /// <summary>Parses "COUNTRY-CODE Name|…" into a lookup from "COUNTRY-Name" to the region code.</summary>
    private static Dictionary<string, string> Names(string source) => source.Split('|').ToDictionary(
        entry => entry[..3] + entry[(entry.IndexOf(' ') + 1)..],
        entry => entry[3..entry.IndexOf(' ')],
        StringComparer.OrdinalIgnoreCase);
}
