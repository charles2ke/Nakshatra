using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Nakshatra.Shared;

namespace Nakshatra.Tests;

public sealed class ProductionConfigurationTests
{
    [Fact]
    public void ProductionStartupRejectsInProcessInfrastructureFallbacks()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        // CreateBuilder imports the process environment, so blank any settings a developer has exported.
        builder.Configuration["Mongo:ConnectionString"] = string.Empty;
        builder.Configuration["Redis:ConnectionString"] = string.Empty;
        builder.Configuration["Kafka:BootstrapServers"] = string.Empty;
        builder.Services.AddNakshatraInfrastructure(builder.Configuration);
        using var app = builder.Build();

        var exception = Assert.Throws<InvalidOperationException>(
            () => app.UseNakshatraDefaults("test"));

        Assert.Contains("cannot start with in-process fallbacks", exception.Message);
        Assert.Contains("MongoDB", exception.Message);
        Assert.Contains("Redis", exception.Message);
        Assert.Contains("Kafka", exception.Message);
    }
}
