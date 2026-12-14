using Ledger;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<LedgerDb>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("Ledger")
        ?? "Host=localhost;Port=55432;Database=ledger;Username=demo;Password=local-demo"));
var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<LedgerDb>().Database.MigrateAsync();
}

app.MapPost("/payments", async Task<IResult> (HttpRequest http, Request request, LedgerDb db, CancellationToken ct) =>
{
    var keys = http.Headers["Idempotency-Key"];
    var key = keys.Count == 1 ? keys[0]?.Trim() : null;
    if (key is not { Length: > 0 and <= 128 } || request.Normalize() is not { } input)
        return Results.BadRequest();

    var id = await db.Accept(key, input, ct);
    return id is null ? Results.Conflict() : Results.Accepted($"/payments/{id}", new { id });
});

app.MapGet("/payments/{id:guid}", async Task<IResult> (Guid id, LedgerDb db, CancellationToken ct) =>
{
    var payment = await db.Payments.Where(p => p.Id == id)
        .Select(p => new { p.Id, p.State, p.AmountMinor, p.Currency, p.AccountId }).SingleOrDefaultAsync(ct);
    return payment is null ? Results.NotFound() : Results.Ok(payment);
});

await app.RunAsync();

public partial class Program { }
