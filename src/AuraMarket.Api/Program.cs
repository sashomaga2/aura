using AuraMarket.Infrastructure;
using AuraMarket.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddAuraMarketInfrastructure(builder.Configuration);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
    await db.Database.MigrateAsync();
    await SeedData.SeedAsync(db);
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

app.Run();

public partial class Program
{
}
