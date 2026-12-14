using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

public class ValidationTests
{
    [Fact]
    public void NormalizationPreservesAccountCase()
    {
        Assert.Equal(new Request(1250, "USD", "demo-A"), new Request(1250, " usd ", " demo-A ").Normalize());
    }
}

public class PaymentsTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
    public Task InitializeAsync() => postgres.StartAsync();
    public Task DisposeAsync() => postgres.DisposeAsync().AsTask();

    private WebApplicationFactory<Program> Host(Failure? failure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Ledger", postgres.GetConnectionString());
            if (failure != null)
                builder.ConfigureServices(services => services.ConfigureDbContext<LedgerDb>(o => o.AddInterceptors(failure)));
        });

    private LedgerDb Inspect() => new(new DbContextOptionsBuilder<LedgerDb>()
        .UseNpgsql(postgres.GetConnectionString()).Options);

    private static async Task<HttpResponseMessage> Send(HttpClient client, string? key = "k",
        decimal amount = 1250, string currency = "USD", string account = "demo-A")
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(new { amountMinor = amount, currency, accountId = account })
        };
        if (key != null) message.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(message);
    }

    [Fact]
    public async Task ConcurrentRetriesSurviveRestart()
    {
        Guid id;
        await using (var factory = Host())
        {
            using var client = factory.CreateClient();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 10).Select(async _ =>
            {
                await start.Task;
                using var response = await Send(client);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                var result = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
                Assert.Equal($"/payments/{result}", response.Headers.Location?.ToString());
                return result;
            }).ToArray();
            start.SetResult();
            id = Assert.Single((await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30))).Distinct());
        }

        await using var restarted = Host();
        using var second = restarted.CreateClient();
        using var retry = await Send(second, currency: " usd ", account: " demo-A ");
        Assert.Equal($"/payments/{id}", retry.Headers.Location?.ToString());
        var read = await second.GetFromJsonAsync<JsonElement>($"/payments/{id}");
        Assert.Equal("Requested", read.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await second.GetAsync($"/payments/{Guid.NewGuid()}")).StatusCode);
        await using var db = Inspect();
        Assert.Equal(id, (await db.Payments.SingleAsync()).Id);
        var evt = await db.Events.SingleAsync();
        Assert.Equal(id, evt.PaymentId);
        Assert.Equal("PaymentRequested", evt.Kind);
        Assert.Equal("Charge", evt.Operation);
        Assert.Equal(1, evt.Version);
        Assert.NotEqual(Guid.Empty, evt.Id);
        Assert.NotEqual(Guid.Empty, evt.CorrelationId);
        Assert.Null(evt.SentAt);
    }

    [Fact]
    public async Task ConflictingRequestsHaveOneWinner()
    {
        await using var factory = Host();
        using var client = factory.CreateClient();
        var responses = await Task.WhenAll(Send(client), Send(client, amount: 2500));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Accepted);
        await using var db = Inspect();
        var winner = await db.Payments.SingleAsync();
        Assert.Equal(responses[0].IsSuccessStatusCode ? 1250L : 2500L, winner.AmountMinor);
        Assert.Equal(winner.Input, JsonSerializer.Deserialize<Request>((await db.Events.SingleAsync()).Payload, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task InvalidInputsLeaveNoRows()
    {
        await using var factory = Host();
        using var client = factory.CreateClient();
        foreach (var response in await Task.WhenAll(Send(client, null), Send(client, " "), Send(client, amount: 0),
            Send(client, amount: -1), Send(client, amount: 1.25m), Send(client, currency: "EUR"), Send(client, account: "real")))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var db = Inspect();
        Assert.False(await db.Payments.AnyAsync());
        Assert.False(await db.Events.AnyAsync());
    }

    private sealed class Failure : SaveChangesInterceptor
    {
        public bool Hit { get; private set; }
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = (LedgerDb)data.Context!;
            Hit = await db.Payments.AnyAsync(cancellationToken) && db.Events.Local.Count == 1;
            throw new InvalidOperationException("Injected before event insert");
        }
    }

    [Fact]
    public async Task FailedEventInsertRollsBackPayment()
    {
        var fault = new Failure();
        await using (var failing = Host(fault))
        {
            using var client = failing.CreateClient();
            var error = await Record.ExceptionAsync(async () =>
            {
                using var response = await Send(client);
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            });
            if (error != null) Assert.Equal("Injected before event insert", error.Message);
            Assert.True(fault.Hit);
        }
        await using var db = Inspect();
        Assert.False(await db.Payments.AnyAsync());
        Assert.False(await db.Events.AnyAsync());
        await using var healthy = Host();
        using var retry = healthy.CreateClient();
        Assert.Equal(HttpStatusCode.Accepted, (await Send(retry)).StatusCode);
        Assert.Equal(1, await db.Payments.CountAsync());
        Assert.Equal(1, await db.Events.CountAsync());
    }
}
