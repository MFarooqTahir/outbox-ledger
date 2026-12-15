using System.Diagnostics;
using Ledger;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

public sealed class Services : IAsyncLifetime
{
    public readonly PostgreSqlContainer Sql = new PostgreSqlBuilder("postgres:18-alpine").Build();
    public readonly RabbitMqContainer Broker = new RabbitMqBuilder("rabbitmq:4-alpine").Build();
    public Task InitializeAsync() => Task.WhenAll(Sql.StartAsync(), Broker.StartAsync()).WaitAsync(TimeSpan.FromMinutes(3));
    public Task DisposeAsync() => Task.WhenAll(Sql.DisposeAsync().AsTask(), Broker.DisposeAsync().AsTask());
}

public partial class RecoveryTests(Services services) : IClassFixture<Services>
{
    string Database => services.Sql.GetConnectionString();
    string Uri => services.Broker.GetConnectionString();
    Runner Worker => new(Database);

    async Task<OutboxEvent> Seed()
    {
        await using var db = Worker.Open();
        await db.Database.MigrateAsync(db.Database.GetMigrations().First());
        await db.Database.ExecuteSqlRawAsync("TRUNCATE \"Payments\" CASCADE");
        // Exercise the original schema before the trace column exists.
        var id = Guid.CreateVersion7();
        var input = new Request(1250, "USD", "demo-A");
        var payload = System.Text.Json.JsonSerializer.Serialize(input, System.Text.Json.JsonSerializerOptions.Web);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Payments" ("Id","Key","AmountMinor","Currency","AccountId","State")
            VALUES ({id},'test',1250,'USD','demo-A','Requested')
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Events" ("Id","PaymentId","Kind","Version","Operation","CorrelationId","CreatedAt","Payload")
            VALUES ({Guid.CreateVersion7()},{id},'PaymentRequested',1,'Charge',{Guid.NewGuid()},{DateTimeOffset.UtcNow},{payload})
            """);
        await db.Database.MigrateAsync();
        var migrated = await db.Events.AsNoTracking().SingleAsync();
        Assert.Null(migrated.TraceParent);
        Assert.Equal(id, migrated.PaymentId);
        return migrated;
    }

    async Task StopAt(string stage, string mode = "success")
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            ArgumentList = { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Worker/bin",
                new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net11.0/Worker.dll")) },
            Environment = { ["ConnectionStrings__Ledger"] = Database, ["Broker"] = Uri,
                ["TestBarrier"] = stage, ["Simulator"] = mode }
        };
        using var process = Process.Start(info)!;
        try
        {
            Assert.Equal(stage, await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40)));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    async Task Check(OutboxEvent e)
    {
        await using var db = Worker.Open();
        Assert.Equal("Posted", (await db.Payments.SingleAsync()).State);
        Assert.Equal(new Gateway(e.PaymentId, "Charge", true), await db.Set<Gateway>().SingleAsync());
        var p = await db.Set<Posting>().SingleAsync();
        Assert.Equal(e.PaymentId, p.PaymentId);
        Assert.Equal("Charge", p.Operation);
        var entries = await db.Set<Entry>().ToArrayAsync();
        Assert.Equal(2, entries.Length);
        Assert.Contains(new Entry(p.Id, "Debit", "demo-A", 1250, "USD"), entries);
        Assert.Contains(new Entry(p.Id, "Credit", "settlement", 1250, "USD"), entries);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("confirmed")]
    [InlineData("gateway")]
    [InlineData("commit")]
    public async Task Restart(string stage)
    {
        var e = await Seed();
        await using var db = Worker.Open();
        await StopAt(stage);
        Assert.Equal(stage is "before" or "confirmed", (await db.Events.AsNoTracking().SingleAsync()).SentAt == null);
        Assert.Equal(stage is "gateway" or "commit" ? 1 : 0, await db.Set<Gateway>().CountAsync());
        Assert.Equal(stage == "commit" ? 2 : 0, await db.Set<Entry>().CountAsync());
        Assert.Equal(stage == "commit" ? 1 : 0, await db.Set<Inbox>().CountAsync());
        await StopAt("drained");
        Assert.NotNull((await db.Events.SingleAsync()).SentAt);
        Assert.Equal(e.Id, (await db.Set<Inbox>().SingleAsync()).EventId);
        Assert.Equal(stage == "before" ? 1 : 2, await db.Set<Ledger.Trace>().CountAsync(x => x.EventId == e.Id && x.Stage == "delivery"));
        Assert.Equal(stage == "gateway" ? 2 : 1, await db.Set<Ledger.Trace>().CountAsync(x => x.EventId == e.Id && x.Stage == "attempt"));
        await Check(e);
    }

    [Fact]
    public async Task Race()
    {
        var e = await Seed();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Worker.Consume(i < 5 ? e : e with { Id = Guid.NewGuid() }))).WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<InvalidDataException>(() => Worker.Consume(e with { Payload = "{}" }));
        await Check(e);
    }

    [Fact]
    public async Task Decline()
    {
        var e = await Seed();
        await new Runner(Database, "decline").Consume(e);
        await Worker.Consume(e);
        await using var db = Worker.Open();
        Assert.Equal("Declined", (await db.Payments.SingleAsync()).State);
        Assert.False((await db.Set<Gateway>().SingleAsync()).Success);
        Assert.Empty(await db.Set<Entry>().ToListAsync());
    }

    [Fact]
    public async Task Ambiguous()
    {
        var e = await Seed();
        var failure = await Assert.ThrowsAnyAsync<TimeoutException>(() => new Runner(Database, "timeout").Consume(e));
        Assert.Equal("ScheduledFailure", failure.GetType().Name);
        await using var db = Worker.Open();
        Assert.True((await db.Set<Gateway>().SingleAsync()).Success);
        Assert.Empty(await db.Set<Entry>().ToListAsync());
        await Worker.Consume(e);
        await Check(e);
    }

    [Fact]
    public async Task Unroutable()
    {
        await Seed();
        await using var connection = await new ConnectionFactory { Uri = new Uri(Uri) }.CreateConnectionAsync();
        await using var channel = await Runner.Channel(connection);
        await Assert.ThrowsAsync<PublishReturnException>(() => Worker.Publish(channel, "missing"));
        await using var db = Worker.Open();
        Assert.Null((await db.Events.SingleAsync()).SentAt);
    }
}