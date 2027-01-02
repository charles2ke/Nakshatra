using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Nakshatra.Shared;
using Nakshatra.Shared.Http;
using Nakshatra.Shared.Models;
using BillingService = Nakshatra.Billing.Service.ServiceMarker;
using CatalogService = Nakshatra.Catalog.Service.ServiceMarker;
using OrderEntity = Nakshatra.Shared.Models.Order;
using OrderService = Nakshatra.Order.Service.ServiceMarker;

namespace Nakshatra.Tests;

/// <summary>Paying for mixed-currency carts in one currency, and itemised taxes per destination.</summary>
public partial class OrderLifecycleTests
{
    [Fact]
    public void Checkout_money_rounds_base_amounts_even_when_the_rate_is_one()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Currency:Rates:JPY"] = "1" })
            .Build();
        var converter = new CurrencyConverter(configuration);

        Assert.Equal(0, CheckoutMoney.Unconverted("jpy").Decimals);
        Assert.Equal(4m, CheckoutMoney.Unconverted("jpy").FromBase(3.99m));
        Assert.Equal(4m, converter.MoneyFor("JPY").FromBase(3.99m));
        Assert.Equal(1.01m, CheckoutMoney.Unconverted("USD").FromBase(1.005m));
        Assert.Equal(4.99m, CheckoutMoney.Unconverted("USD").FromBase(4.99m));
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("1.01")]
    [InlineData("19")]
    [InlineData("invalid")]
    public void Invalid_tax_rates_are_rejected(string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tax:Rates:DE"] = value })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => new TaxCalculator(configuration));
        Assert.Contains("Tax:Rates:DE", error.Message);
    }

    [Fact]
    public void Invalid_tax_rate_prevents_order_service_startup()
    {
        using var host = TestHosts.Create<OrderService>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Tax:Rates:DE"] = "19" })));

        var error = Assert.Throws<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("Tax:Rates:DE", error.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("0.19")]
    public void Valid_tax_rate_fractions_are_applied(string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tax:Rates:DE"] = value })
            .Build();

        var line = Assert.Single(new TaxCalculator(configuration).Calculate("DE", null, 100m, 0m, 2).Lines);
        Assert.Equal(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), line.Rate);
    }

    [Fact]
    public void Tax_rate_configuration_rejects_invalid_fractional_values()
    {
        foreach (var value in new[] { "-0.01", "1.01", "19", "not-a-rate" })
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Tax:Rates:US"] = value })
                .Build();
            Assert.Throws<InvalidOperationException>(() => new TaxCalculator(configuration));
        }
    }

    [Fact]
    public void Regional_tax_override_is_used_for_country_without_built_in_rates()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tax:Rates:XX-YY"] = "0.15", ["Tax:Rates:XX"] = "0.10" })
            .Build();

        var tax = new TaxCalculator(configuration).Calculate("XX", "YY", goods: 100m, services: 10m, decimals: 2);

        var line = Assert.Single(tax.Lines);
        Assert.Equal(("XX", "YY"), (tax.Country, tax.Region));
        Assert.Equal("XX-YY", line.Jurisdiction);
        Assert.Equal(0.15m, line.Rate);
        Assert.Equal(16.50m, line.Amount);
        var fallback = Assert.Single(new TaxCalculator(configuration).Calculate("XX", "ZZ", goods: 100m, services: 10m, decimals: 2).Lines);
        Assert.Equal("XX", fallback.Jurisdiction);
        Assert.Equal(0.10m, fallback.Rate);
    }

    [Fact]
    public void Canadian_regional_override_is_used_in_a_province_without_provincial_tax()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tax:Rates:CA"] = "0.06",
                ["Tax:Rates:CA-AB"] = "0.075"
            })
            .Build();
        var calculator = new TaxCalculator(configuration);

        var regional = Assert.Single(calculator.Calculate("CA", "AB", goods: 100m, services: 10m, decimals: 2).Lines);
        Assert.Equal(("GST", "CA", 0.075m, 8.25m), (regional.Name, regional.Jurisdiction, regional.Rate, regional.Amount));

        var countryOnlyConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tax:Rates:CA"] = "0.06" })
            .Build();
        var countryOnly = Assert.Single(new TaxCalculator(countryOnlyConfiguration)
            .Calculate("CA", "Alberta", goods: 100m, services: 10m, decimals: 2).Lines);
        Assert.Equal(("GST", "CA", 0.06m, 6.60m), (countryOnly.Name, countryOnly.Jurisdiction, countryOnly.Rate, countryOnly.Amount));
    }

    [Fact]
    public void Canadian_hst_override_falls_back_to_country_rate_after_regional_rate()
    {
        var regionalConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tax:Rates:CA"] = "0.06",
                ["Tax:Rates:CA-ON"] = "0.17"
            })
            .Build();
        var regional = Assert.Single(new TaxCalculator(regionalConfiguration)
            .Calculate("CA", "ON", goods: 100m, services: 10m, decimals: 2).Lines);
        Assert.Equal(("HST", "CA-ON", 0.17m, 18.70m), (regional.Name, regional.Jurisdiction, regional.Rate, regional.Amount));

        var countryConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tax:Rates:CA"] = "0.06" })
            .Build();
        var countryFallback = Assert.Single(new TaxCalculator(countryConfiguration)
            .Calculate("CA", "ON", goods: 100m, services: 10m, decimals: 2).Lines);
        Assert.Equal(
            ("HST", "CA-ON", 0.06m, 6.60m),
            (countryFallback.Name, countryFallback.Jurisdiction, countryFallback.Rate, countryFallback.Amount));
    }

    [Fact]
    public void Canadian_pst_regional_override_does_not_replace_country_gst_rate()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tax:Rates:CA"] = "0.06",
                ["Tax:Rates:CA-BC"] = "0.08"
            })
            .Build();

        var lines = new TaxCalculator(configuration).Calculate("CA", "BC", goods: 100m, services: 10m, decimals: 2).Lines;

        Assert.Collection(
            lines,
            line => Assert.Equal(("GST", "CA", 0.06m, 6.60m), (line.Name, line.Jurisdiction, line.Rate, line.Amount)),
            line => Assert.Equal(("PST", "CA-BC", 0.08m, 8.80m), (line.Name, line.Jurisdiction, line.Rate, line.Amount)));
    }

    [Fact]
    public async Task Mixed_currency_carts_are_quoted_and_ordered_in_the_chosen_currency()
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var catalogClient = catalog.CreateClient();
        using var client = orders.CreateClient();
        var dollars = await CreateProductAsync(catalogClient, stock: 5);
        var rupees = await CreateProductAsync(catalogClient, stock: 5, currency: "INR");
        var checkout = new
        {
            userId = $"user-{Guid.NewGuid():N}",
            items = new[] { new { productId = dollars.Id, quantity = 1 }, new { productId = rupees.Id, quantity = 2 } },
            currency = "eur",
            couponCode = "SAVE5",
            giftWrap = true,
            deliverySpeed = "Expedited"
        };

        var quoteResponse = await client.PostAsJsonAsync("/api/orders/quote", checkout);
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<JsonElement>();
        // 100 USD = 92 EUR; 100 INR = 1.0952… = 1.10 EUR, twice.
        Assert.Equal("EUR", quote.GetProperty("currency").GetString());
        Assert.Equal(94.20m, quote.GetProperty("subtotal").GetDecimal());
        Assert.Equal(4.60m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal(9.19m, quote.GetProperty("shippingFee").GetDecimal());
        Assert.Equal(3.67m, quote.GetProperty("giftWrapFee").GetDecimal());

        var response = await client.PostAsJsonAsync("/api/orders", checkout);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var order = (await response.Content.ReadFromJsonAsync<OrderEntity>(ServiceDefaults.JsonOptions))!;
        Assert.Equal(quote.GetProperty("total").GetDecimal(), order.Total);
        Assert.Equal(order.Subtotal - order.Discount + order.ShippingFee + order.GiftWrapFee + order.Tax, order.Total);
        Assert.All(order.Items, i => Assert.Equal("EUR", i.Currency));
        Assert.Equal((100m, "INR"), (order.Items[1].OriginalPrice, order.Items[1].OriginalCurrency));
    }

    [Fact]
    public async Task Yen_totals_have_no_decimals_and_unknown_currencies_are_refused()
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var catalogClient = catalog.CreateClient();
        using var client = orders.CreateClient();
        var product = await CreateProductAsync(catalogClient, stock: 5);

        async Task<HttpResponseMessage> Quote(string currency) => await client.PostAsJsonAsync("/api/orders/quote", new
        {
            items = new[] { new { productId = product.Id, quantity = 1 } },
            currency,
            giftWrap = true,
            country = "JP"
        });

        var yen = await (await Quote("JPY")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(15000m, yen.GetProperty("subtotal").GetDecimal());
        Assert.Equal(599m, yen.GetProperty("giftWrapFee").GetDecimal());
        Assert.Equal(decimal.Truncate(yen.GetProperty("total").GetDecimal()), yen.GetProperty("total").GetDecimal());

        var unknown = await Quote("XYZ");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("XYZ", await unknown.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("jpy")]
    public async Task Unconverted_yen_checkout_rounds_fees_discounts_and_tax(string? currency)
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var catalogClient = catalog.CreateClient();
        using var client = orders.CreateClient();
        var product = await CreateProductAsync(catalogClient, stock: 5, currency: "JPY");
        var checkout = new
        {
            userId = $"user-{Guid.NewGuid():N}",
            items = new[] { new { productId = product.Id, quantity = 1 } },
            currency,
            couponCode = "WELCOME10",
            deliverySpeed = "Expedited",
            giftWrap = true
        };

        var quoteResponse = await client.PostAsJsonAsync("/api/orders/quote", checkout);
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(10m, quote.GetProperty("discount").GetDecimal());
        Assert.Equal(10m, quote.GetProperty("shippingFee").GetDecimal());
        Assert.Equal(4m, quote.GetProperty("giftWrapFee").GetDecimal());
        Assert.Equal(7m, quote.GetProperty("tax").GetDecimal());
        Assert.Equal(111m, quote.GetProperty("total").GetDecimal());

        var response = await client.PostAsJsonAsync("/api/orders", checkout);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var order = (await response.Content.ReadFromJsonAsync<OrderEntity>(ServiceDefaults.JsonOptions))!;
        Assert.Equal(111m, order.Total);
        Assert.Equal(quote.GetProperty("total").GetDecimal(), order.Total);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("JPY", false)]
    [InlineData("USD", false)]
    [InlineData("USD", true)]
    [InlineData("JPY", true)]
    public async Task Fractional_zero_decimal_catalog_prices_are_rejected_before_quote_or_order(string? currency, bool mixed)
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var catalogClient = catalog.CreateClient();
        using var client = orders.CreateClient();
        var productResponse = await catalogClient.PostAsJsonAsync("/api/products", new Product
        {
            Name = "Fractional yen", Category = "Electronics", Price = 10.5m,
            Currency = "JPY", Stock = 5, VendorId = SeedData.VendorAuroraId
        }, ServiceDefaults.JsonOptions);
        productResponse.EnsureSuccessStatusCode();
        var product = (await productResponse.Content.ReadFromJsonAsync<Product>(ServiceDefaults.JsonOptions))!;
        var lines = new List<object> { new { productId = product.Id, quantity = 1 } };
        Product? dollars = null;
        if (mixed)
        {
            dollars = await CreateProductAsync(catalogClient, stock: 5);
            lines.Insert(0, new { productId = dollars.Id, quantity = 1 });
        }

        var checkout = new { userId = $"user-{Guid.NewGuid():N}", items = lines, currency };
        foreach (var endpoint in new[] { "/api/orders/quote", "/api/orders" })
        {
            var response = await client.PostAsJsonAsync(endpoint, checkout);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains(product.Id, body);
            Assert.Contains("JPY", body);
        }

        Assert.Equal(5, (await GetProductAsync(catalogClient, product.Id)).Stock);
        if (dollars is not null) Assert.Equal(5, (await GetProductAsync(catalogClient, dollars.Id)).Stock);
    }

    [Fact]
    public async Task Fractional_two_decimal_catalog_price_can_be_converted_to_yen()
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var catalogClient = catalog.CreateClient();
        using var client = orders.CreateClient();
        var productResponse = await catalogClient.PostAsJsonAsync("/api/products", new Product
        {
            Name = "Fractional dollars", Category = "Electronics", Price = 10.5m,
            Currency = "USD", Stock = 5, VendorId = SeedData.VendorAuroraId
        }, ServiceDefaults.JsonOptions);
        productResponse.EnsureSuccessStatusCode();
        var product = (await productResponse.Content.ReadFromJsonAsync<Product>(ServiceDefaults.JsonOptions))!;
        var checkout = new { userId = $"user-{Guid.NewGuid():N}", items = new[] { new { productId = product.Id, quantity = 1 } }, currency = "JPY" };

        var quoteResponse = await client.PostAsJsonAsync("/api/orders/quote", checkout);
        Assert.Equal(HttpStatusCode.OK, quoteResponse.StatusCode);
        var quote = await quoteResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1575m, quote.GetProperty("subtotal").GetDecimal());
        var orderResponse = await client.PostAsJsonAsync("/api/orders", checkout);
        Assert.Equal(HttpStatusCode.Created, orderResponse.StatusCode);
        var order = (await orderResponse.Content.ReadFromJsonAsync<OrderEntity>(ServiceDefaults.JsonOptions))!;
        Assert.Equal(quote.GetProperty("total").GetDecimal(), order.Total);
        Assert.Equal(10.5m, Assert.Single(order.Items).OriginalPrice);
    }

    [Theory]
    // Expedited delivery (9.99) is taxed everywhere but in the US.
    [InlineData("USA", "California", "Sales tax US-CA 7.25")]
    [InlineData("US", "OR", "Sales tax US-OR 0.00")]
    [InlineData("Germany", "", "VAT DE 20.90")]
    [InlineData("IN", "Karnataka", "CGST IN 9.90|SGST IN-KA 9.90")]
    [InlineData("IN", "MH", "IGST IN 19.80")]
    [InlineData("Canada", "Quebec", "GST CA 5.50|QST CA-QC 10.97")]
    [InlineData("CA", "ON", "HST CA-ON 14.30")]
    [InlineData("Atlantis", "", "Tax  8.00")]
    public async Task Checkout_itemises_the_taxes_of_the_destination(string country, string region, string expected)
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var catalogClient = catalog.CreateClient();
        using var client = orders.CreateClient();
        var product = await CreateProductAsync(catalogClient, stock: 5);

        var response = await client.PostAsJsonAsync("/api/orders", new
        {
            userId = $"user-{Guid.NewGuid():N}",
            items = new[] { new { productId = product.Id, quantity = 1 } },
            deliverySpeed = "Expedited",
            country,
            region
        });

        var order = (await response.Content.ReadFromJsonAsync<OrderEntity>(ServiceDefaults.JsonOptions))!;
        Assert.Equal(expected, string.Join('|', order.TaxLines.Select(l => FormattableString.Invariant($"{l.Name} {l.Jurisdiction} {l.Amount:0.00}"))));
        Assert.Equal(order.TaxLines.Sum(l => l.Amount), order.Tax);
        Assert.Equal(109.99m + order.Tax, order.Total);
    }

    [Theory]
    [InlineData("DE", "", "VAT 19% (DE)")]
    [InlineData("IN", "KA", "CGST 9% (IN)|SGST 9% (IN-KA)")]
    public async Task Invoices_itemise_taxes_and_conversions_and_add_up_to_the_total(string country, string region, string taxes)
    {
        using var catalog = TestHosts.Create<CatalogService>();
        using var orders = OrderServiceUsing(catalog);
        using var billing = TestHosts.Create<BillingService>(s => s.Route<OrderClient>(() => orders.Server.CreateHandler()));
        using var catalogClient = catalog.CreateClient();
        using var client = orders.CreateClient();
        using var billingClient = billing.CreateClient();
        var dollars = await CreateProductAsync(catalogClient, stock: 5);
        var rupees = await CreateProductAsync(catalogClient, stock: 5, currency: "INR");

        var response = await client.PostAsJsonAsync("/api/orders", new
        {
            userId = $"user-{Guid.NewGuid():N}",
            items = new[] { new { productId = dollars.Id, quantity = 1 }, new { productId = rupees.Id, quantity = 1 } },
            currency = "USD",
            couponCode = "WELCOME10",
            country,
            region
        });
        var order = (await response.Content.ReadFromJsonAsync<OrderEntity>(ServiceDefaults.JsonOptions))!;

        var invoice = (await billingClient.GetFromJsonAsync<Invoice>($"/api/billing/invoices/{order.Id}", ServiceDefaults.JsonOptions))!;
        Assert.Equal(order.Total, invoice.Total);
        Assert.Equal(invoice.Total, invoice.Lines.Sum(l => l.Amount));
        Assert.Equal(taxes, string.Join('|', invoice.Lines.TakeLast(order.TaxLines.Count).Select(l => l.Description)));
        Assert.Contains(invoice.Lines, l => l.Description.Contains("100.00 INR each at 0.011905"));
    }
}
