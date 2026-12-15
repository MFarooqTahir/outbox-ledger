using Microsoft.EntityFrameworkCore;

namespace Ledger;

public record Recovery(Guid EventId, int Cycle, int Attempts, string Status, string Reason,
    DateTimeOffset Due, bool Uncertain, DateTimeOffset Started);
public record Rejected(string Fingerprint, Guid? EventId, string Reason, DateTimeOffset At);

public record Observation(Guid PaymentId, string Currency, string State, Gateway[] Results,
    Entry[] Entries, Dictionary<string, decimal> Net, string Verdict);

public record Report(List<Observation> Payments, int Orphans)
{
    public int Errors => Orphans + Payments.Count(x => x.Verdict == "Mismatch");

    public static async Task<Report> Read(LedgerDb db, string? fixture = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        var payments = await db.Payments.ToListAsync();
        var events = await db.Events.ToListAsync();
        var results = await db.Set<Gateway>().ToListAsync();
        var postings = await db.Set<Posting>().ToListAsync();
        var entries = await db.Set<Entry>().ToListAsync();
        var inbox = await db.Set<Inbox>().ToListAsync();
        await tx.CommitAsync();

        // Mutate only detached report inputs. Never change database constraints.
        switch (fixture)
        {
            case "duplicate": entries.AddRange(entries.Where(x => x.PostingId == postings.First().Id).ToArray()); break;
            case "missing": entries.RemoveAt(0); break;
            case "amount": entries[0] = entries[0] with { Amount = 1 }; break;
            case "swap": entries = entries.Select(x => x with { Side = x.Side == "Credit" ? "Debit" : "Credit" }).ToList(); break;
            case "orphan": entries.Add(entries.First() with { PostingId = Guid.NewGuid() }); break;
        }

        var ids = payments.Select(p => p.Id).ToHashSet();
        var report = new Report([], results.Count(x => !ids.Contains(x.PaymentId)) +
            events.Count(x => !ids.Contains(x.PaymentId)) + inbox.Count(x => !ids.Contains(x.PaymentId)) +
            postings.Count(x => !ids.Contains(x.PaymentId)) + entries.Count(x => !postings.Any(p => p.Id == x.PostingId)));
        foreach (var p in payments)
        {
            var ops = events.Where(x => x.PaymentId == p.Id).ToArray();
            var gateway = results.Where(x => x.PaymentId == p.Id).ToArray();
            var posts = postings.Where(x => x.PaymentId == p.Id).ToArray();
            var rows = entries.Where(x => posts.Any(y => y.Id == x.PostingId)).ToArray();
            var net = rows.GroupBy(x => x.Account).ToDictionary(g => g.Key,
                g => g.Sum(x => x.Side == "Debit" ? -(decimal)x.Amount : x.Amount));
            bool pending = false;
            string expected = "Requested";
            bool valid = p.Currency == "USD" && p.AmountMinor > 0 &&
                ops.Count(x => x.Operation == "Charge") == 1 && ops.Length <= 2 &&
                ops.Select(x => x.Operation).Distinct().Count() == ops.Length &&
                ops.All(x => x.Operation is "Charge" or "Reverse") &&
                gateway.All(x => ops.Any(y => y.Operation == x.Operation)) &&
                posts.All(x => ops.Any(y => y.Operation == x.Operation)) &&
                inbox.Where(x => x.PaymentId == p.Id).All(x => ops.Any(y => y.Operation == x.Operation));
            foreach (var op in ops.OrderBy(x => x.Operation))
            {
                bool reverse = op.Operation == "Reverse";
                valid &= (!reverse || expected == "Posted") && op.Kind == (reverse ? "ReversalRequested" : "PaymentRequested");
                var g = gateway.Where(x => x.Operation == op.Operation).ToArray();
                var local = posts.Where(x => x.Operation == op.Operation).ToArray();
                bool done = inbox.Any(x => x.PaymentId == p.Id && x.Operation == op.Operation && x.Consumer == "payments");
                valid &= g.Length <= 1 && (!done || g.Length == 1);
                if (!done || g.Length != 1 || !g[0].Success)
                {
                    valid &= local.Length == 0;
                    if (!done) pending = true;
                    else if (!reverse) expected = "Declined";
                    continue;
                }
                expected = reverse ? "Reversed" : "Posted";
                if (local.Length != 1) { valid = false; continue; }
                var id = local[0].Id;
                valid &= rows.Count(x => x.PostingId == id) == 2 &&
                    rows.Contains(new Entry(id, "Debit", reverse ? "settlement" : p.AccountId, p.AmountMinor, p.Currency)) &&
                    rows.Contains(new Entry(id, "Credit", reverse ? p.AccountId : "settlement", p.AmountMinor, p.Currency));
            }
            decimal movement = expected == "Posted" ? p.AmountMinor : 0;
            valid &= expected == p.State && net.GetValueOrDefault(p.AccountId) == -movement &&
                net.GetValueOrDefault("settlement") == movement && net.Values.Sum() == 0;
            report.Payments.Add(new(p.Id, p.Currency, p.State, gateway, rows, net,
                !valid ? "Mismatch" : pending ? "Pending" : "OK"));
        }
        return report;
    }
}