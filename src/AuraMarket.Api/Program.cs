using System.Text.Json.Serialization;
using AuraMarket.Api.Endpoints;
using AuraMarket.Api.Middleware;
using AuraMarket.Infrastructure;
using AuraMarket.Infrastructure.Persistence;
using AuraMarket.Ingestion.Abstractions;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.Configure<RouteHandlerOptions>(options =>
{
    options.ThrowOnBadRequest = true;
});
builder.Services.AddOpenApi();
builder.Services.AddAuraMarketInfrastructure(builder.Configuration);

var app = builder.Build();

app.UseMiddleware<ExceptionMappingMiddleware>();
app.UseMiddleware<ActorContextMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

if (app.Environment.IsDevelopment() ||
    app.Configuration.GetValue("Database:AutoMigrateAndSeed", false))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
    var embeddingProvider = scope.ServiceProvider.GetRequiredService<IEmbeddingProvider>();
    await db.Database.MigrateAsync();
    await SeedData.SeedAsync(db, embeddingProvider);
}

app.MapGet("/health", async (AuraMarketDbContext db, CancellationToken ct) =>
{
    var canConnect = await db.Database.CanConnectAsync(ct);
    if (!canConnect)
    {
        return Results.Problem(
            title: "Database unavailable",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    await db.Database.ExecuteSqlRawAsync("SELECT 1;", ct);
    return Results.Ok(new { status = "ok", database = "connected" });
});

app.MapGovernanceEndpoints();
app.MapQueryEndpoints();

app.Run();

public partial class Program
{
}
