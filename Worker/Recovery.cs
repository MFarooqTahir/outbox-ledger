using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ledger;

public sealed partial class Runner
{
    DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    static Task<Recovery?> Latest(LedgerDb db, Guid id) => db.Set<Recovery>().AsNoTracking()
        .Where(x => x.EventId == id).OrderByDescending(x => x.Cycle).FirstOrDefaultAsync();

    static Task<int> Complete(LedgerDb db, Recovery r) => db.Set<Recovery>()
        .Where(x => x.EventId == r.EventId && x.Cycle == r.Cycle && x.Status != "Done")
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Done")
            .SetProperty(x => x.Attempts, x => x.Uncertain ? x.Attempts : x.Attempts + 1)
            .SetProperty(x => x.Uncertain, false));

    async Task Schedule(LedgerDb db, Guid id, Recovery? previous, bool uncertain)
    {
        int n = (previous?.Attempts ?? 0) + 1;
        var due = Now.AddMilliseconds(1000 * (1 << (n - 1)) + Random.Shared.Next(250));
        var next = new Recovery(id, previous?.Cycle ?? 0, n, n >= 3 && !uncertain ? "Exhausted" : "Waiting",
            uncertain ? "Timeout" : "Transient", due, uncertain, previous?.Started ?? Now);
        if (previous == null) db.Add(next);
        else db.Update(next);
        await db.SaveChangesAsync();
        ServiceTelemetry.Retries.Add(1);
        ServiceTelemetry.Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", uncertain ? "timeout" : "transient"));
        System.Diagnostics.Activity.Current?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
        throw new ScheduledFailure();
    }

    sealed class ScheduledFailure : TimeoutException;

    public async Task Deliver(ReadOnlyMemory<byte> body, string? parent = null)
    {
        OutboxEvent? e = null;
        try
        {
            e = JsonSerializer.Deserialize<OutboxEvent>(body.Span) ?? throw new JsonException();
            await Consume(e, parent: parent);
        }
        catch (ScheduledFailure) { await Pause("scheduled"); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            var key = Convert.ToHexString(SHA256.HashData(body.Span));
            await using var db = Open();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Rejected" ("Fingerprint","EventId","Reason","At")
                VALUES ({key},{e?.Id},{ex.GetType().Name},{Now}) ON CONFLICT DO NOTHING
                """);
            ServiceTelemetry.Quarantined.Add(1);
            Console.Error.WriteLine($"Quarantined {key}");
        }
    }

    public async Task RetryDue()
    {
        await using var db = Open();
        var now = Now;
        var r = await db.Set<Recovery>().Where(x => x.Status == "Waiting" && x.Due <= now)
            .OrderBy(x => x.Due).FirstOrDefaultAsync();
        if (r == null) return;
        var e = await db.Events.SingleAsync(x => x.Id == r.EventId);
        try
        {
            await Consume(e with { SentAt = null }, true);
            await Complete(db, r);
        }
        catch (ScheduledFailure) { await Pause("scheduled"); }
    }

    public async Task<bool> Replay(Guid id)
    {
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync();
        var e = await db.Events.FromSql($"SELECT * FROM \"Events\" WHERE \"Id\"={id} FOR UPDATE").SingleOrDefaultAsync();
        var last = await Latest(db, id);
        if (e == null || last is not { Status: "Exhausted" } ||
            await db.Set<Inbox>().AnyAsync(x => x.PaymentId == e.PaymentId && x.Operation == e.Operation)) return false;
        db.Add(new Recovery(id, last.Cycle + 1, 0, "Waiting", "Replay", Now, last.Uncertain, Now));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return true;
    }

    public async Task<int> Command(string[] args)
    {
        try
        {
            if (args is ["replay", "--event-id", var raw] && Guid.TryParse(raw, out var id))
            {
                Console.WriteLine(await Replay(id) ? "Scheduled" : "No change");
                return 0;
            }
            if (args is not (["reconcile"] or ["reconcile", "--fixture", "duplicate"])) return 2;
            await using var db = Open();
            var report = await Report.Read(db, args.Length == 3 ? "duplicate" : null);
            Console.WriteLine(JsonSerializer.Serialize(report));
            Console.Error.WriteLine($"{report.Payments.Count} payments, {report.Payments.Count(x => x.Verdict == "Pending")} pending, {report.Errors} mismatches");
            return report.Errors == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().Name);
            return 2;
        }
    }
}