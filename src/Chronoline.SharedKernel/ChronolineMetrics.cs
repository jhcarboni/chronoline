using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Chronoline.SharedKernel;

/// <summary>
/// OpenTelemetry-compatible metrics emitted via <see cref="System.Diagnostics.Metrics"/>
/// under meter name <see cref="MeterName"/>.
/// </summary>
public static class ChronolineMetrics
{
    public const string MeterName = "Chronoline";

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    private static readonly Counter<long> EventsIngested = Meter.CreateCounter<long>(
        "chronoline.events.ingested",
        unit: "{event}",
        description: "Total events registered via ingestion (including idempotent replays).");

    private static readonly Counter<long> DispatchAttempts = Meter.CreateCounter<long>(
        "chronoline.dispatch.attempts",
        unit: "{attempt}",
        description: "Total dispatch attempts executed by the outbox worker.");

    private static readonly Histogram<double> DispatchDurationMs = Meter.CreateHistogram<double>(
        "chronoline.dispatch.duration",
        unit: "ms",
        description: "Duration of individual dispatch attempts in milliseconds.");

    private static readonly Counter<long> DlqActions = Meter.CreateCounter<long>(
        "chronoline.dlq.actions",
        unit: "{action}",
        description: "Operator actions taken on dead letters (requeue or discard).");

    private static readonly Counter<long> RetentionPurged = Meter.CreateCounter<long>(
        "chronoline.retention.purged",
        unit: "{row}",
        description: "Rows removed by the retention cleanup worker.");

    public static void RecordEventIngested(string domain, string eventType, bool replayed) =>
        EventsIngested.Add(1, new TagList
        {
            { "domain", domain },
            { "event_type", eventType },
            { "replayed", replayed }
        });

    public static void RecordDispatchAttempt(string destination, string kind, string outcome, double durationMs)
    {
        DispatchAttempts.Add(1, new TagList
        {
            { "destination", destination },
            { "kind", kind },
            { "outcome", outcome }
        });
        DispatchDurationMs.Record(durationMs, new TagList
        {
            { "destination", destination },
            { "kind", kind },
            { "success", outcome == "success" }
        });
    }

    public static void RecordDlqAction(string action) =>
        DlqActions.Add(1, new TagList { { "action", action } });

    public static void RecordRetentionPurged(string entity, int count)
    {
        if (count > 0)
            RetentionPurged.Add(count, new TagList { { "entity", entity } });
    }
}
