using Microsoft.EntityFrameworkCore;

namespace Ledger;

public record Gateway(Guid PaymentId, string Operation, bool Success);
public record Inbox(string Consumer, Guid EventId, Guid PaymentId, string Operation);
public record Posting(Guid Id, Guid PaymentId, string Operation);
public record Entry(Guid PostingId, string Side, string Account, long Amount, string Currency);
public record Trace(Guid Id, Guid EventId, string Stage);

public static class Processing
{
    public static void Configure(ModelBuilder m)
    {
        m.Entity<Gateway>().HasKey(x => new { x.PaymentId, x.Operation });
        m.Entity<Inbox>().HasKey(x => new { x.Consumer, x.EventId });
        m.Entity<Posting>().HasIndex(x => new { x.PaymentId, x.Operation }).IsUnique();
        m.Entity<Entry>().HasKey(x => new { x.PostingId, x.Side });
        m.Entity<Entry>().HasIndex(x => new { x.PostingId, x.Account }).IsUnique();
        m.Entity<Entry>().HasOne<Posting>().WithMany().HasForeignKey(x => x.PostingId);
        m.Entity<Entry>().ToTable(t => t.HasCheckConstraint("valid_entry",
            """ "Side" IN ('Debit','Credit') AND "Amount">0 AND "Currency"='USD' """));
        foreach (var type in new[] { typeof(Gateway), typeof(Inbox), typeof(Posting) })
            m.Entity(type).HasOne(typeof(Payment)).WithMany().HasForeignKey("PaymentId");
        m.Entity<Trace>();
        m.Entity<Recovery>().HasKey(x => new { x.EventId, x.Cycle });
        m.Entity<Rejected>().HasKey(x => x.Fingerprint);
    }
}