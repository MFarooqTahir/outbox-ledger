using System.Diagnostics;
using System.Text.Json;
using Ledger;
using Xunit;

public sealed class TelemetryTests
{
    [Fact]
    public void EnvelopePreservesParentAcrossSerialization()
    {
        using var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();
        var message = new OutboxEvent(Guid.NewGuid(), Guid.NewGuid(), "PaymentRequested", 1,
            "Charge", Guid.NewGuid(), DateTimeOffset.UtcNow, "{}", null);
        var copy = JsonSerializer.Deserialize<OutboxEvent>(JsonSerializer.Serialize(message));
        Assert.True(ActivityContext.TryParse(copy?.TraceParent, null, true, out var context));
        Assert.Equal(request.TraceId, context.TraceId);
        Assert.Equal(request.SpanId, context.SpanId);
    }

    [Fact]
    public void ExportDropsUntrustedTags()
    {
        using var processor = new ServiceTelemetry();
        using var span = new Activity("request").Start();
        span.SetTag("db.statement", "private").SetTag("url.query", "private").SetTag("http.response.status_code", 500);
        span.Stop();
        processor.OnEnd(span);
        Assert.Equal("http.response.status_code", Assert.Single(span.TagObjects).Key);
    }
}