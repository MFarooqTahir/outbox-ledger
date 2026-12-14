using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ledger;

public class LedgerDb(DbContextOptions<LedgerDb> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<OutboxEvent> Events => Set<OutboxEvent>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        Processing.Configure(model);
        model.Entity<Payment>().HasIndex(p => p.Key).IsUnique();
        model.Entity<OutboxEvent>().HasIndex(e => new { e.PaymentId, e.Kind }).IsUnique();
        model.Entity<OutboxEvent>().HasOne<Payment>().WithMany().HasForeignKey(e => e.PaymentId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    public async Task<Guid?> Accept(string key, Request input, CancellationToken ct)
    {
        await using var tx = await Database.BeginTransactionAsync(ct);
        var id = Guid.CreateVersion7();
        var inserted = await Database.ExecuteSqlAsync($"""
            INSERT INTO "Payments" ("Id","Key","AmountMinor","Currency","AccountId","State")
            VALUES ({id},{key},{input.AmountMinor},{input.Currency},{input.AccountId},'Requested')
            ON CONFLICT ("Key") DO NOTHING
            """, ct);

        if (inserted == 0)
        {
            // A new READ COMMITTED statement sees the winner after the unique index wait.
            var existing = await Payments.AsNoTracking().SingleAsync(p => p.Key == key, ct);
            await tx.CommitAsync(ct);
            return existing.Input == input ? existing.Id : null;
        }

        Events.Add(new OutboxEvent(Guid.CreateVersion7(), id, "PaymentRequested", 1, "Charge",
            Guid.NewGuid(), DateTimeOffset.UtcNow, JsonSerializer.Serialize(input, JsonSerializerOptions.Web), null));
        await SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }
}
