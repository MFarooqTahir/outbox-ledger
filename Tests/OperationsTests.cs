using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

public partial class RecoveryTests
{
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Time = DateTimeOffset.UtcNow.AddMinutes(1);
        public override DateTimeOffset GetUtcNow() => Time;
    }

    [Fact]
    public async Task BudgetSurvivesRestartAndReplay()
    {
        var e = await Seed();
        await StopAt("scheduled", "transient");
        await using var db = Worker.Open();
        var first = await db.Set<Recovery>().AsNoTracking().SingleAsync();
        Assert.Equal(1, first.Attempts);
        Assert.InRange((first.Due - first.Started).TotalMilliseconds, 950, 1250);
        var clock = new Clock { Time = first.Due.AddSeconds(-1) };
        var retry = new Runner(Database, "transient", clock: clock);
        await retry.RetryDue();
        Assert.Equal(first, await db.Set<Recovery>().AsNoTracking().SingleAsync());
        clock.Time = first.Due;
        await retry.RetryDue();
        var second = await db.Set<Recovery>().AsNoTracking().SingleAsync();
        Assert.InRange((second.Due - first.Due).TotalMilliseconds, 2000, 2250);
        clock.Time = second.Due;
        await new Runner(Database, "transient", clock: clock).RetryDue();
        await StopAt("drained");
        Assert.Equal("Exhausted", (await db.Set<Recovery>().AsNoTracking().SingleAsync()).Status);
        Assert.Equal(3, await db.Set<Ledger.Trace>().CountAsync(x => x.EventId == e.Id && x.Stage == "attempt"));
        Assert.Empty(await db.Set<Inbox>().ToListAsync());
        Assert.True(await Worker.Replay(e.Id));
        Assert.False(await Worker.Replay(e.Id));
        await Worker.RetryDue();
        Assert.False(await Worker.Replay(e.Id));
        Assert.Equal(2, await db.Set<Recovery>().CountAsync());
        await Check(e);
    }

    [Fact]
    public async Task LastAttemptTimeoutOnlyLooksUpTheCommittedResult()
    {
        var e = await Seed();
        var clock = new Clock();
        var worker = new Runner(Database, "transient", clock: clock);
        await worker.Deliver(JsonSerializer.SerializeToUtf8Bytes(e));
        clock.Time = clock.Time.AddSeconds(5);
        await worker.RetryDue();
        clock.Time = clock.Time.AddSeconds(5);
        await new Runner(Database, "timeout", clock: clock).RetryDue();
        await using var db = Worker.Open();
        Assert.True((await db.Set<Recovery>().AsNoTracking().SingleAsync()).Uncertain);
        clock.Time = clock.Time.AddSeconds(5);
        await worker.RetryDue();
        var final = await db.Set<Recovery>().SingleAsync();
        Assert.Equal(3, final.Attempts);
        Assert.Equal("Done", final.Status);
        Assert.False(final.Uncertain);
        Assert.Equal(3, await db.Set<Ledger.Trace>().CountAsync(x => x.EventId == e.Id && x.Stage == "attempt"));
        await Check(e);
    }

    [Fact]
    public async Task InvalidMessagesStayQuarantined()
    {
        var e = await Seed();
        await Worker.Deliver("{"u8.ToArray());
        await Worker.Deliver("{"u8.ToArray());
        await Worker.Deliver(JsonSerializer.SerializeToUtf8Bytes(e with { Version = 9 }));
        await Worker.Deliver(JsonSerializer.SerializeToUtf8Bytes(e with { Id = Guid.Empty }));
        await using var db = Worker.Open();
        Assert.Equal(3, await db.Set<Rejected>().CountAsync());
        Assert.Empty(await db.Set<Gateway>().ToListAsync());
        Assert.False(await Worker.Replay(e.Id));
    }

    [Fact]
    public async Task ReversalRaceAndRestart()
    {
        var e = await Seed();
        await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Ledger", Database));
        using var client = host.CreateClient();
        var path = $"/payments/{e.PaymentId}/reversals";
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/payments/{Guid.NewGuid()}/reversals", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(path, null)).StatusCode);
        await StopAt("drained");
        async Task<Guid> Reverse()
        {
            using var response = await client.PostAsync(path, null);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("operationId").GetGuid();
        }
        var id = Assert.Single((await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Reverse())).WaitAsync(TimeSpan.FromSeconds(30))).Distinct());
        await StopAt("gateway");
        await using var db = Worker.Open();
        Assert.Equal("Posted", (await db.Payments.AsNoTracking().SingleAsync()).State);
        Assert.Equal("Pending", (await Report.Read(db)).Payments.Single().Verdict);
        await StopAt("drained");
        Assert.Equal(id, await Reverse());
        await Worker.Consume((await db.Events.SingleAsync(x => x.Id == id)) with { SentAt = null });
        db.ChangeTracker.Clear();
        var row = Assert.Single((await Report.Read(db)).Payments);
        Assert.Equal("Reversed", row.State);
        Assert.Equal("OK", row.Verdict);
        Assert.Equal(2, row.Results.Length);
        Assert.Equal(4, row.Entries.Length);
        Assert.All(row.Net.Values, x => Assert.Equal(0, x));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("decline")]
    public async Task Reconcile(string mode)
    {
        var e = await Seed();
        await using var db = Worker.Open();
        Assert.Equal("Pending", (await Report.Read(db)).Payments.Single().Verdict);
        await new Runner(Database, mode).Consume(e);
        db.ChangeTracker.Clear();
        Assert.Equal("OK", (await Report.Read(db)).Payments.Single().Verdict);
        if (mode == "decline") return;
        foreach (var fault in new[] { "missing", "amount", "swap", "orphan", "duplicate" })
            Assert.True((await Report.Read(db, fault)).Errors > 0);
        Assert.Equal(1, await Worker.Command(["reconcile", "--fixture", "duplicate"]));
        Assert.Equal(0, await Worker.Command(["reconcile"]));
    }
}