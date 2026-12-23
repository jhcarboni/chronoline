using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Ingestion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chronoline.Modules.Dispatch;

/// <summary>
/// Ops dashboard service: outbox health, recent errors and dead letters.
/// Attempt history lives in this module; outbox/event data comes through
/// Ingestion contracts, mirroring how Timeline composes its reads.
/// </summary>
public sealed class OpsService(
    DispatchDbContext db,
    IOutboxOpsStore outboxOps,
    IEventQuery events,
    ILogger<OpsService> logger) : IOpsService
{
    public Task<OutboxStatsDto> GetOutboxStatsAsync(CancellationToken ct = default) =>
        outboxOps.GetStatsAsync(ct);

    public async Task<IReadOnlyList<OpsErrorDto>> ListRecentErrorsAsync(
        int take = 50, string? destination = null, DestinationKind? kind = null,
        CancellationToken ct = default)
    {
        var query = db.Attempts.Where(x => !x.Success);
        if (!string.IsNullOrWhiteSpace(destination))
            query = query.Where(x => x.DestinationName.Contains(destination.Trim()));
        if (kind is not null)
            query = query.Where(x => x.Kind == kind);

        var rows = await query
            .OrderByDescending(x => x.StartedAt)
            .Take(Math.Clamp(take, 1, 500))
            .AsNoTracking()
            .ToListAsync(ct);

        return rows.Select(a => new OpsErrorDto(
            a.Id, a.OutboxMessageId, a.EventId, a.DestinationName, a.Kind,
            a.AttemptNumber, a.StartedAt, a.DurationMs, a.StatusCode, a.Error)).ToList();
    }

    public Task<IReadOnlyList<DeadLetterDto>> ListDeadLettersAsync(
        int take = 100, CancellationToken ct = default) =>
        outboxOps.ListDeadLettersAsync(take, ct);

    public async Task<DeadLetterDetailDto?> GetDeadLetterAsync(
        Guid outboxId, CancellationToken ct = default)
    {
        var letter = await outboxOps.GetDeadLetterAsync(outboxId, ct);
        if (letter is null) return null;

        var eventDto = await events.GetByIdAsync(letter.EventId, ct);
        var payload = eventDto?.Payload
                      ?? JsonDocument.Parse("{}").RootElement.Clone();

        var attempts = await db.Attempts
            .Where(x => x.OutboxMessageId == outboxId)
            .OrderBy(x => x.StartedAt)
            .AsNoTracking()
            .ToListAsync(ct);

        return new DeadLetterDetailDto(
            letter,
            payload,
            attempts.Select(a => new DispatchAttemptDto(
                a.Id, a.EventId, a.DestinationName, a.Kind, a.AttemptNumber,
                a.StartedAt, a.DurationMs, a.Success, a.StatusCode,
                a.ResponseBody, a.Error)).ToList());
    }

    public async Task<bool> RequeueDeadLetterAsync(Guid outboxId, CancellationToken ct = default)
    {
        var done = await outboxOps.RequeueDeadLetterAsync(outboxId, ct);
        if (done)
        {
            Chronoline.SharedKernel.ChronolineMetrics.RecordDlqAction("requeue");
            logger.LogInformation("Dead letter {OutboxId} requeued from ops dashboard", outboxId);
        }
        return done;
    }

    public async Task<bool> DiscardDeadLetterAsync(Guid outboxId, CancellationToken ct = default)
    {
        var done = await outboxOps.DiscardDeadLetterAsync(outboxId, ct);
        if (done)
        {
            Chronoline.SharedKernel.ChronolineMetrics.RecordDlqAction("discard");
            logger.LogInformation("Dead letter {OutboxId} discarded from ops dashboard", outboxId);
        }
        return done;
    }
}
