using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;

namespace Ledger;

public sealed partial class Runner(string database, string mode = "success", string? barrier = null, TimeProvider? clock = null)
{
    public LedgerDb Open() => new(new DbContextOptionsBuilder<LedgerDb>().UseNpgsql(database).Options);

    static async Task<int> Main(string[] args)
    {
        var worker = new Runner(Environment.GetEnvironmentVariable("ConnectionStrings__Ledger")!,
            Environment.GetEnvironmentVariable("Simulator") ?? "success", Environment.GetEnvironmentVariable("TestBarrier"));
        if (args.Length != 0) return await worker.Command(args);
        using var telemetry = ServiceTelemetry.Start("payments-worker");
        ServiceTelemetry.Retries.Add(0);
        ServiceTelemetry.Quarantined.Add(0);
        while (true)
        {
            try
            {
                await worker.Run(Environment.GetEnvironmentVariable("Broker")!);
            }
            catch (Exception ex)
            {
                if (Environment.GetEnvironmentVariable("TestBarrier") != null)
                    Console.WriteLine(ex.GetType().Name);
                Console.Error.WriteLine(ex.GetType().Name);
                await Task.Delay(2000);
            }
        }
    }

    async Task Pause(string stage)
    {
        if (barrier != stage) return;
        Console.WriteLine(stage);
        await Task.Delay(Timeout.Infinite);
    }

    public const string Route = "payments";

    public static async Task<IChannel> Channel(IConnection connection)
    {
        var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        await channel.ExchangeDeclareAsync(Route, ExchangeType.Direct, true);
        await channel.QueueDeclareAsync(Route, true, false, false);
        await channel.QueueBindAsync(Route, Route, Route);
        return channel;
    }

    async Task Run(string uri)
    {
        await using var schema = Open();
        if ((await schema.Database.GetPendingMigrationsAsync()).Any())
            throw new InvalidOperationException("Start API first");
        await using var connection = await new ConnectionFactory { Uri = new Uri(uri), AutomaticRecoveryEnabled = false }.CreateConnectionAsync();
        await using var channel = await Channel(connection);
        while (true)
        {
            await RetryDue();
            await Publish(channel);
            var item = await channel.BasicGetAsync(Route, false);
            if (item == null)
            {
                await Task.Delay(100);
                continue;
            }
            var parent = item.BasicProperties.Headers?.TryGetValue("traceparent", out var value) == true && value is byte[] bytes
                ? System.Text.Encoding.ASCII.GetString(bytes) : null;
            await Deliver(item.Body, parent);
            await Pause("commit");
            await channel.BasicAckAsync(item.DeliveryTag, false);
            if (barrier == "drained" && await channel.MessageCountAsync(Route) == 0)
                await Pause("drained");
        }
    }

    public async Task Publish(IChannel channel, string route = Route)
    {
        await using var db = Open();
        var e = await db.Events.Where(x => x.SentAt == null).OrderBy(x => x.Id).FirstOrDefaultAsync();
        if (ServiceTelemetry.Pending.Enabled)
        {
            ServiceTelemetry.Pending.Record(e == null ? 0 : await db.Events.CountAsync(x => x.SentAt == null));
            var oldest = e == null ? Now : await db.Events.Where(x => x.SentAt == null).MinAsync(x => x.CreatedAt);
            ServiceTelemetry.Age.Record(Math.Max(0, (Now - oldest).TotalSeconds));
        }
        if (e == null) return;
        using var dispatch = Begin("outbox.publish", e, e.TraceParent, System.Diagnostics.ActivityKind.Producer);
        await Pause("before");
        await channel.BasicPublishAsync(Route, route, true, new BasicProperties
        {
            Persistent = true,
            Headers = dispatch?.Id is string parent ? new Dictionary<string, object?> { ["traceparent"] = parent } : null,
            MessageId = e.Id.ToString(),
            CorrelationId = e.CorrelationId.ToString()
        }, JsonSerializer.SerializeToUtf8Bytes(e));
        await Pause("confirmed");
        await db.Events.Where(x => x.Id == e.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SentAt, DateTimeOffset.UtcNow));
    }

    static async Task Log(LedgerDb db, Guid id, string stage)
    {
        db.Add(new Trace(Guid.NewGuid(), id, stage));
        await db.SaveChangesAsync();
    }

    static System.Diagnostics.Activity? Begin(string name, OutboxEvent e, string? parent, System.Diagnostics.ActivityKind kind)
    {
        System.Diagnostics.ActivityContext.TryParse(parent, null, true, out var context);
        var span = ServiceTelemetry.Source.StartActivity(name, kind, context);
        if (span != null)
        {
            span.SetTag("event.id", e.Id).SetTag("payment.id", e.PaymentId).SetTag("correlation.id", e.CorrelationId);
            Console.WriteLine(JsonSerializer.Serialize(new { name, e.Id, e.PaymentId, e.CorrelationId, trace = span.TraceId.ToString(), span = span.SpanId.ToString() }));
        }
        return span;
    }

    public async Task Consume(OutboxEvent e, bool scheduled = false, string? parent = null)
    {
        using var span = Begin("payments.consume", e, parent ?? e.TraceParent, System.Diagnostics.ActivityKind.Consumer);
        try { await Process(e, scheduled); }
        catch
        {
            span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            throw;
        }
    }

    async Task Process(OutboxEvent e, bool scheduled)
    {
        await using var db = Open();
        await Log(db, e.Id, "delivery");
        bool reverse = e.Operation == "Reverse";
        var original = await db.Events.SingleOrDefaultAsync(x => x.PaymentId == e.PaymentId && x.Kind == e.Kind);
        var payment = await db.Payments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == e.PaymentId);
        if (payment == null || original == null || e.Id == Guid.Empty || e.Version != 1 ||
            e.Kind != (reverse ? "ReversalRequested" : "PaymentRequested") || (!reverse && e.Operation != "Charge") ||
            e != (original with { Id = e.Id, SentAt = null }) ||
            e.Payload != JsonSerializer.Serialize(payment.Input, JsonSerializerOptions.Web) ||
            await db.Events.AnyAsync(x => x.Id == e.Id && x.Id != original.Id))
            throw new InvalidDataException();

        if (await Duplicate(db, e)) return;
        var cycle = await Latest(db, original.Id);
        if (cycle != null && !scheduled && cycle.Status != "Done" &&
            !await db.Set<Gateway>().AnyAsync(x => x.PaymentId == e.PaymentId && x.Operation == e.Operation)) return;
        if (reverse && payment.State is not ("Posted" or "Reversed")) throw new InvalidDataException();
        var result = await Simulate(e, original.Id, cycle);
        ServiceTelemetry.Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", result.Success ? "success" : "decline"));
        await Pause("gateway");

        using var postingSpan = ServiceTelemetry.Source.StartActivity("ledger.post");
        await using var tx = await db.Database.BeginTransactionAsync();
        var current = await db.Payments.FromSql($"SELECT * FROM \"Payments\" WHERE \"Id\"={e.PaymentId} FOR UPDATE").SingleAsync();
        if (await Duplicate(db, e)) return;
        db.Add(new Inbox(Route, e.Id, e.PaymentId, e.Operation));
        if (!await db.Set<Inbox>().AnyAsync(x => x.PaymentId == e.PaymentId && x.Operation == e.Operation))
        {
            if (current.State != (reverse ? "Posted" : "Requested") || current.Input != payment.Input) throw new InvalidDataException();
            if (result.Success)
            {
                var posting = new Posting(Guid.NewGuid(), e.PaymentId, e.Operation);
                db.Add(posting);
                db.Add(new Entry(posting.Id, "Debit", reverse ? "settlement" : current.AccountId, current.AmountMinor, current.Currency));
                db.Add(new Entry(posting.Id, "Credit", reverse ? current.AccountId : "settlement", current.AmountMinor, current.Currency));
            }
            string state = reverse ? (result.Success ? "Reversed" : "Posted") : (result.Success ? "Posted" : "Declined");
            await db.Payments.Where(x => x.Id == e.PaymentId).ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state));
        }
        await db.SaveChangesAsync();
        if (cycle != null)
            await Complete(db, cycle);
        await tx.CommitAsync();
        ServiceTelemetry.Payments.Add(1);
    }

    static async Task<bool> Duplicate(LedgerDb db, OutboxEvent e)
    {
        var record = await db.Set<Inbox>().FindAsync(Route, e.Id);
        if (record == null) return false;
        if (record.PaymentId != e.PaymentId || record.Operation != e.Operation) throw new InvalidDataException();
        return true;
    }

    async Task<Gateway> Simulate(OutboxEvent e, Guid canonical, Recovery? cycle)
    {
        using var operation = ServiceTelemetry.Source.StartActivity("gateway.simulate");
        await using var gateway = Open();
        await Log(gateway, e.Id, cycle?.Uncertain == true ? "lookup" : "attempt");
        var existing = await gateway.Set<Gateway>().FindAsync(e.PaymentId, e.Operation);
        if (existing != null) return existing;
        if (cycle?.Uncertain == true)
        {
            // An ambiguous result is lookup-only until the simulator can prove the outcome.
            await gateway.Set<Recovery>().Where(x => x.EventId == canonical && x.Cycle == cycle.Cycle)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Unresolved"));
            throw new ScheduledFailure();
        }
        if (mode == "transient") await Schedule(gateway, canonical, cycle, false);
        var inserted = await gateway.Database.ExecuteSqlAsync($"""
            INSERT INTO "Gateway" ("PaymentId","Operation","Success")
            VALUES ({e.PaymentId},{e.Operation},{mode != "decline"}) ON CONFLICT DO NOTHING
            """);
        if (inserted == 1 && mode == "timeout") await Schedule(gateway, canonical, cycle, true);
        return (await gateway.Set<Gateway>().FindAsync(e.PaymentId, e.Operation))!;
    }
}