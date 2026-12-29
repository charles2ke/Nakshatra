using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Nakshatra.Shared;

namespace Nakshatra.Tests;

public sealed class ProductionConfigurationTests
{
    [Fact]
    public void ProductionStartupRejectsInProcessInfrastructureFallbacks()
    {
        using var app = CreateApp(Environments.Production, "", "", "");

        var exception = Assert.Throws<InvalidOperationException>(
            () => app.UseNakshatraDefaults("test"));

        Assert.Contains("cannot start with in-process fallbacks", exception.Message);
        Assert.Contains("MongoDB", exception.Message);
        Assert.Contains("Redis", exception.Message);
        Assert.Contains("Kafka", exception.Message);
    }

    [Theory]
    [InlineData("", "localhost:6379", "localhost:9092", "MongoDB")]
    [InlineData("mongodb://localhost:27017", "", "localhost:9092", "Redis")]
    [InlineData("mongodb://localhost:27017", "localhost:6379", " ", "Kafka")]
    public void ProductionStartupRejectsEachMissingInfrastructureSetting(
        string mongo, string redis, string kafka, string missing)
    {
        using var app = CreateApp(Environments.Production, mongo, redis, kafka);

        var exception = Assert.Throws<InvalidOperationException>(
            () => app.UseNakshatraDefaults("test"));

        Assert.Equal(
            $"Production service test cannot start with in-process fallbacks for {missing}. Configure shared infrastructure before starting the service.",
            exception.Message);
    }

    [Fact]
    public void ProductionStartupAcceptsConfiguredInfrastructure()
    {
        using var app = CreateApp(Environments.Production,
            "mongodb://localhost:27017", "localhost:6379", "localhost:9092");

        Assert.Same(app, app.UseNakshatraDefaults("test"));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    public void NonProductionStartupAcceptsInProcessFallbacks(string environment)
    {
        using var app = CreateApp(environment, "", "", "");

        Assert.Same(app, app.UseNakshatraDefaults("test"));
    }

    private static WebApplication CreateApp(string environment, string mongo, string redis, string kafka)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = environment;
        // Override process environment settings so each test controls all three inputs.
        builder.Configuration["Mongo:ConnectionString"] = mongo;
        builder.Configuration["Redis:ConnectionString"] = redis;
        builder.Configuration["Kafka:BootstrapServers"] = kafka;
        builder.Services.AddNakshatraInfrastructure(builder.Configuration);
        return builder.Build();
    }
}
