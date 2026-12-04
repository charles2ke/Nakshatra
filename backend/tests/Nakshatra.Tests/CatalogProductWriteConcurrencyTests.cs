using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Nakshatra.Catalog.Service;
using Nakshatra.Shared;
using Nakshatra.Shared.Models;
using Nakshatra.Shared.Storage;

namespace Nakshatra.Tests;

public class CatalogProductWriteConcurrencyTests
{
    [Theory]
    [InlineData(60, "USD", false)]
    [InlineData(100, "EUR", false)]
    [InlineData(90, "USD", true)]
    public async Task Mongo_update_retries_price_or_currency_races_and_returns_the_actual_previous_values(
        int competingPrice, string competingCurrency, bool isPriceDrop)
    {
        var stored = new Product { Id = "price-race", Name = "Product", Price = 100, Currency = "USD", Stock = 4 }.ToBsonDocument();
        var attempts = 0;
        var reads = 0;
        var collection = Stub<IMongoCollection<Product>>((method, args) =>
        {
            if (method.Name == "FindAsync")
            {
                reads++;
                IAsyncCursor<Product> cursor = new SingleBatchCursor(BsonSerializer.Deserialize<Product>(stored));
                return Task.FromResult(cursor);
            }
            if (method.Name == "FindOneAndUpdateAsync")
            {
                Assert.Equal(ReturnDocument.After, ((FindOneAndUpdateOptions<Product, Product>)args[2]!).ReturnDocument);
                var filter = Render((FilterDefinition<Product>)args[0]!);
                if (++attempts == 1)
                {
                    // A second writer commits after our read, without changing stock or restock version.
                    stored["Price"] = new BsonDecimal128(competingPrice);
                    stored["Currency"] = competingCurrency;
                }
                Assert.True(attempts <= 2, "The second attempt must match the refreshed product.");
                if (!Matches(filter, stored)) return Task.FromResult<Product>(null!);
                var update = ((UpdateDefinition<Product>)args[1]!).Render(RenderArguments());
                foreach (var field in update["$set"].AsBsonDocument)
                    stored[field.Name] = field.Value;
                return Task.FromResult(BsonSerializer.Deserialize<Product>(stored));
            }
            throw new NotSupportedException(method.Name);
        });
        var database = Stub<IMongoDatabase>((method, _) =>
            method.Name == "GetCollection" ? collection : throw new NotSupportedException(method.Name));
        using var services = new ServiceCollection().AddSingleton(database).BuildServiceProvider();
        var products = new CatalogProductWrites(
            new MongoDocumentRepository<Product>(database, ServiceDefaults.CollectionNameFor(typeof(Product))),
            new PassThroughCache(), services);

        var result = await products.UpdateAsync("price-race",
            new Product { Name = "Updated", Price = 80, Currency = "USD", Stock = 4 });

        Assert.Equal(2, attempts);
        Assert.Equal(2, reads);
        Assert.False(result.Conflict);
        Assert.Equal((decimal)competingPrice, result.PreviousPrice);
        Assert.Equal(competingCurrency, result.PreviousCurrency);
        Assert.Equal(4, result.PreviousStock);
        Assert.NotNull(result.Product);
        Assert.Equal(80m, result.Product.Price);
        Assert.Equal("USD", result.Product.Currency);
        Assert.Equal("Updated", result.Product.Name);
        Assert.Equal(4, result.Product.Stock);

        var events = new CapturingPublisher();
        var publish = typeof(CatalogProductEndpoints).GetMethod("PublishPriceDropAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)publish.Invoke(null, [events, result])!;
        if (isPriceDrop)
        {
            var priceDrop = Assert.Single(events.Events);
            Assert.Equal(Nakshatra.Shared.Messaging.Topics.ProductsPriceDropped, priceDrop.Topic);
            Assert.Equal(90m, priceDrop.Payload.GetProperty("previousPrice").GetDecimal());
            Assert.Equal(80m, priceDrop.Payload.GetProperty("price").GetDecimal());
        }
        else
        {
            Assert.Empty(events.Events);
        }
    }

    private static RenderArgs<Product> RenderArguments() =>
        new(BsonSerializer.SerializerRegistry.GetSerializer<Product>(), BsonSerializer.SerializerRegistry);

    private static BsonDocument Render(FilterDefinition<Product> filter) => filter.Render(RenderArguments());

    private static bool Matches(BsonDocument filter, BsonDocument document) => filter.All(field =>
        field.Name switch
        {
            "$and" => field.Value.AsBsonArray.All(value => Matches(value.AsBsonDocument, document)),
            "$or" => field.Value.AsBsonArray.Any(value => Matches(value.AsBsonDocument, document)),
            _ when field.Value is BsonDocument condition && condition.Contains("$exists") =>
                document.Contains(field.Name) == condition["$exists"].AsBoolean,
            _ => document.TryGetValue(field.Name, out var actual) && actual.Equals(field.Value)
        });

    private static T Stub<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        var stub = DispatchProxy.Create<T, MongoProxy>();
        ((MongoProxy)(object)stub).Handler = invoke;
        return stub;
    }

    public class MongoProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args!);
    }

    private sealed class SingleBatchCursor(Product product) : IAsyncCursor<Product>
    {
        private bool moved;
        public IEnumerable<Product> Current => [product];
        public bool MoveNext(CancellationToken cancellationToken = default)
        {
            if (moved) return false;
            moved = true;
            return true;
        }
        public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) => Task.FromResult(MoveNext(cancellationToken));
        public void Dispose() { }
    }
}
