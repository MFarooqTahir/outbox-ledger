using Ledger;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
using var telemetry = Ledger.ServiceTelemetry.Start("payments-api");
builder.Services.AddDbContext<LedgerDb>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("Ledger")
        ?? "Host=localhost;Port=55432;Database=ledger;Username=demo;Password=local-demo"));
var app = builder.Build();
if (telemetry != null)
{
    app.Use(async (context, next) =>
    {
        using var span = Ledger.ServiceTelemetry.Source.StartActivity("HTTP request", System.Diagnostics.ActivityKind.Server);
        try
        {
            await next(context);
            span?.SetTag("http.response.status_code", context.Response.StatusCode);
            if (context.Response.StatusCode >= 500)
                span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
        }
        catch
        {
            span?.SetTag("http.response.status_code", 500);
            span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            throw;
        }
    });
}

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

app.MapPost("/payments/{id:guid}/reversals", async Task<IResult> (Guid id, HttpRequest request, LedgerDb db, CancellationToken ct) =>
{
    if (request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding")) return Results.BadRequest();
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var payment = await db.Payments.FromSql($"SELECT * FROM \"Payments\" WHERE \"Id\"={id} FOR UPDATE").SingleOrDefaultAsync(ct);
    if (payment == null) return Results.NotFound();
    var reversal = await db.Events.SingleOrDefaultAsync(x => x.PaymentId == id && x.Kind == "ReversalRequested", ct);
    if (reversal == null)
    {
        if (payment.State != "Posted") return Results.Conflict();
        var original = await db.Events.SingleAsync(x => x.PaymentId == id && x.Kind == "PaymentRequested", ct);
        reversal = new OutboxEvent(Guid.CreateVersion7(), id, "ReversalRequested", 1, "Reverse",
            Guid.NewGuid(), DateTimeOffset.UtcNow, original.Payload, null);
        db.Add(reversal);
        await db.SaveChangesAsync(ct);
    }
    await tx.CommitAsync(ct);
    return Results.Accepted($"/payments/{id}", new { operationId = reversal.Id });
});

await app.RunAsync();

public partial class Program { }
