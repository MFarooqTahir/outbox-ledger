using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Ledger;

public sealed class ServiceTelemetry : BaseProcessor<Activity>
{
    public static readonly ActivitySource Source = new("Portfolio");
    private static readonly Meter Instruments = new("Portfolio");
    private static readonly Histogram<double> Http = Instruments.CreateHistogram<double>("api_duration_seconds");
    private static readonly Histogram<double> Database = Instruments.CreateHistogram<double>("postgres_duration_seconds");
    private static readonly Histogram<double> Worker = Instruments.CreateHistogram<double>("worker_duration_seconds");
    public static readonly Counter<long> Outcomes = Instruments.CreateCounter<long>("gateway_operations");
    public static readonly Counter<long> Payments = Instruments.CreateCounter<long>("payments_completed");
    public static readonly Counter<long> Retries = Instruments.CreateCounter<long>("payment_retries");
    public static readonly Counter<long> Quarantined = Instruments.CreateCounter<long>("payment_quarantined");
    public static readonly Gauge<long> Pending = Instruments.CreateGauge<long>("outbox_pending");
    public static readonly Gauge<double> Age = Instruments.CreateGauge<double>("outbox_age_seconds");

    private readonly ActivityListener databaseListener = new()
    {
        ShouldListenTo = source => source.Name == "Npgsql",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        ActivityStopped = CaptureDatabase
    };

    // Raw driver activities can include exception events and SQL. Copy only timing and outcome.
    private static void CaptureDatabase(Activity command)
    {
        Database.Record(command.Duration.TotalSeconds);
        if (command.Parent == null)
            return;

        using var span = Source.StartActivity("PostgreSQL", ActivityKind.Client, command.Parent.Context,
            startTime: command.StartTimeUtc);
        span?.SetStatus(command.Status);
        span?.SetEndTime(command.StartTimeUtc + command.Duration);
    }

    private MeterProvider? metrics;

    public static TracerProvider? Start(string service)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
            return null;

        var resource = ResourceBuilder.CreateEmpty().AddService(service);
        var processor = new ServiceTelemetry
        {
            metrics = Sdk.CreateMeterProviderBuilder().SetResourceBuilder(resource)
                .AddMeter(Instruments.Name)
                .AddView("*_duration_seconds", new ExplicitBucketHistogramConfiguration
                {
                    Boundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 7.5, 10, 20]
                })
                .AddOtlpExporter().Build()
        };
        ActivitySource.AddActivityListener(processor.databaseListener);
        return Sdk.CreateTracerProviderBuilder().SetResourceBuilder(resource)
            .SetSampler(new AlwaysOnSampler())
            .AddSource(Source.Name).AddProcessor(processor).AddOtlpExporter().Build();
    }

    public override void OnEnd(Activity data)
    {
        double seconds = data.Duration.TotalSeconds;
        if (data.OperationName == "HTTP request")
        {
            int code = data.GetTagItem("http.response.status_code") as int? ?? 500;
            Http.Record(seconds, new KeyValuePair<string, object?>("status", code / 100));
        }
        else if (data.OperationName == "payments.consume")
            Worker.Record(seconds);

        foreach (var tag in data.TagObjects.ToArray())
        {
            if (tag.Key is not ("http.response.status_code" or "payment.id" or "event.id" or "correlation.id"))
                data.SetTag(tag.Key, null);
        }
        data.SetStatus(data.Status);
        data.TraceStateString = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            databaseListener.Dispose();
            metrics?.Dispose();
        }
        base.Dispose(disposing);
    }
}
