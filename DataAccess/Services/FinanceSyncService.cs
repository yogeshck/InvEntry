using DataAccess.Models;
using DataAccess.Models.FinanceIntegration;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace DataAccess.Services;

public sealed class FinanceSyncService
{
    public const string Pending = "PENDING";
    public const string Sent = "SENT";
    public const string Uncertain = "UNCERTAIN";
    public const string RetryableError = "RETRYABLE_ERROR";
    public const string BusinessError = "BUSINESS_ERROR";

    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The background job retries a failed event at most this often; a manual
    /// send from the status screens is not held back.
    /// </summary>
    internal static readonly TimeSpan AutomaticRetryInterval = TimeSpan.FromMinutes(5);
    private readonly MijmsContext _context;
    private readonly FinanceInvoicePayloadBuilder _payloadBuilder;
    private readonly IFinanceDocumentPoster _poster;
    private readonly IFinanceDocumentStatusReader _statusReader;

    public FinanceSyncService(
        MijmsContext context,
        FinanceInvoicePayloadBuilder payloadBuilder,
        IFinanceDocumentPoster poster,
        IFinanceDocumentStatusReader statusReader)
    {
        _context = context;
        _payloadBuilder = payloadBuilder;
        _poster = poster;
        _statusReader = statusReader;
    }

    public async Task<FinanceQueueResult> QueueFinanceSyncAsync(
        int invoiceGkey,
        int orgGkey,
        int locationGkey,
        CancellationToken cancellationToken = default)
    {
        var sourceEventId = $"INVOICE-{invoiceGkey}-FINAL";
        var alreadyQueued = await _context.FinanceSyncOutboxes.AnyAsync(
            x => x.SourceEventId == sourceEventId, cancellationToken);
        if (alreadyQueued) return FinanceQueueResult.AlreadyQueued;

        var payload = await _payloadBuilder.BuildAsync(
            invoiceGkey, orgGkey, locationGkey, cancellationToken);
        // Every finalised invoice gets an event, so it appears on the
        // Synchronization page. An invoice with nothing postable is stored and
        // marked BUSINESS_ERROR at dispatch, with the reason, for rectification.
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        _context.FinanceSyncOutboxes.Add(new FinanceSyncOutbox
        {
            EventType = "FINANCIAL_DOCUMENT",
            SourceType = "INVOICE",
            SourceGkey = invoiceGkey,
            SourceEventId = sourceEventId,
            DocumentNo = payload.DocumentNo,
            DocumentDate = payload.DocumentDate.ToDateTime(TimeOnly.MinValue),
            Payload = json,
            Status = Pending,
            RetryCount = 0,
            CreatedOn = DateTime.Now
        });
        await _context.SaveChangesAsync(cancellationToken);
        return FinanceQueueResult.Queued;
    }

    public static string CollectionEventId(int voucherGkey) =>
        $"VOUCHER-{voucherGkey}-COLLECTION";

    /// <summary>
    /// Queues money (or a write-off) received against an already finalised
    /// invoice. FinanceTracker posts it on the day it was received, and leaves
    /// the voucher out of the invoice's own posting.
    /// </summary>
    public async Task<FinanceQueueResult> QueueCollectionSyncAsync(
        int voucherGkey,
        int orgGkey,
        int locationGkey,
        CancellationToken cancellationToken = default)
    {
        var sourceEventId = CollectionEventId(voucherGkey);
        var alreadyQueued = await _context.FinanceSyncOutboxes.AnyAsync(
            x => x.SourceEventId == sourceEventId, cancellationToken);
        if (alreadyQueued) return FinanceQueueResult.AlreadyQueued;

        var payload = await _payloadBuilder.BuildCollectionAsync(
            voucherGkey, orgGkey, locationGkey, cancellationToken);
        if (payload is null) return FinanceQueueResult.NotRequired;

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        _context.FinanceSyncOutboxes.Add(new FinanceSyncOutbox
        {
            EventType = "FINANCIAL_DOCUMENT",
            SourceType = "COLLECTION",
            SourceGkey = voucherGkey,
            SourceEventId = sourceEventId,
            // The invoice number, so searching the synchronization page for an
            // invoice also finds the money collected on it later.
            DocumentNo = payload.SourceDocumentNo,
            DocumentDate = payload.DocumentDate.ToDateTime(TimeOnly.MinValue),
            Payload = json,
            Status = Pending,
            RetryCount = 0,
            CreatedOn = DateTime.Now
        });
        await _context.SaveChangesAsync(cancellationToken);
        return FinanceQueueResult.Queued;
    }

    public const string AdvanceSourceType = "ADVANCE";

    public static string AdvanceEventId(int voucherGkey) =>
        $"VOUCHER-{voucherGkey}-ADVANCE";

    /// <summary>
    /// Queues money received into, or paid back from, a customer's advance or RD
    /// account. Call it inside the transaction that saves the voucher, so the money
    /// can never be in InvEntry but missing from finance.
    /// </summary>
    public async Task<FinanceQueueResult> QueueAdvanceSyncAsync(
        int voucherGkey,
        int orgGkey,
        int locationGkey,
        CancellationToken cancellationToken = default)
    {
        var sourceEventId = AdvanceEventId(voucherGkey);
        var alreadyQueued = await _context.FinanceSyncOutboxes.AnyAsync(
            x => x.SourceEventId == sourceEventId, cancellationToken);
        if (alreadyQueued) return FinanceQueueResult.AlreadyQueued;

        var payload = await _payloadBuilder.BuildAdvanceAsync(
            voucherGkey, orgGkey, locationGkey, cancellationToken);
        if (payload is null) return FinanceQueueResult.NotRequired;

        _context.FinanceSyncOutboxes.Add(new FinanceSyncOutbox
        {
            EventType = "FINANCIAL_DOCUMENT",
            SourceType = AdvanceSourceType,
            SourceGkey = voucherGkey,
            SourceEventId = sourceEventId,
            DocumentNo = payload.DocumentNo,
            DocumentDate = payload.DocumentDate.ToDateTime(TimeOnly.MinValue),
            Payload = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }),
            Status = Pending,
            RetryCount = 0,
            CreatedOn = DateTime.Now
        });
        await _context.SaveChangesAsync(cancellationToken);
        return FinanceQueueResult.Queued;
    }

    /// <summary>True once the voucher has been queued for, or sent to, FinanceTracker.</summary>
    public async Task<bool> HasAdvanceEventAsync(
        int voucherGkey,
        CancellationToken cancellationToken = default)
    {
        var sourceEventId = AdvanceEventId(voucherGkey);
        return await _context.FinanceSyncOutboxes.AnyAsync(
            x => x.SourceEventId == sourceEventId, cancellationToken);
    }

    public async Task<FinanceRemoteEventState> GetRemoteEventStateAsync(
        int orgGkey,
        string sourceEventId,
        CancellationToken cancellationToken = default) =>
        await _statusReader.GetStatusAsync(
            orgGkey, "INVENTRY", sourceEventId, cancellationToken);

    public async Task<int> SendPendingAsync(
        CancellationToken cancellationToken = default)
    {
        var claimedItems = await ClaimBatchAsync(cancellationToken);
        return await DispatchBatchAsync(claimedItems, null, cancellationToken);
    }

    public async Task<FinanceDispatchBatchResult> DispatchSelectedAsync(
        IReadOnlyCollection<long> ids,
        Func<FinanceDispatchProgress, Task>? progress,
        CancellationToken cancellationToken = default)
    {
        var claimedItems = await ClaimIdsAsync(ids, cancellationToken);
        var sent = await DispatchBatchAsync(claimedItems, progress, cancellationToken);
        return new(ids.Count, claimedItems.Count, sent,
            claimedItems.Count - sent);
    }

    private async Task<int> DispatchBatchAsync(
        IReadOnlyCollection<FinanceSyncOutbox> claimedItems,
        Func<FinanceDispatchProgress, Task>? progress,
        CancellationToken cancellationToken)
    {
        if (claimedItems.Count == 0) return 0;

        var sentCount = 0;
        var completed = 0;

        foreach (var item in claimedItems)
        {
            var sent = false;
            try
            {
                sent = await DispatchClaimedAsync(item, cancellationToken);
                if (sent)
                    sentCount++;
            }
            finally
            {
                item.ClaimToken = null;
                item.ClaimExpiresOn = null;
                await SaveOutcomeAsync(item, sent, cancellationToken);
                completed++;
                if (progress != null)
                    await progress(new FinanceDispatchProgress(completed,
                        sentCount, claimedItems.Count - completed,
                        item.Gkey, item.Status));
            }
        }

        return sentCount;
    }

    /// <summary>
    /// Saves one event's outcome. When it cannot be saved (for example a status the
    /// database does not accept), the claim is still released and the event is left
    /// PENDING with the attempt recorded, so it can neither hold up the events after
    /// it nor stay claimed. A posted event is safe to send again: FinanceTracker
    /// answers ALREADY_SYNCED.
    /// </summary>
    private async Task SaveOutcomeAsync(FinanceSyncOutbox item, bool sent,
        CancellationToken cancellationToken)
    {
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _context.Entry(item).State = EntityState.Detached;
            var error = Truncate(
                $"The synchronization result could not be saved: {ex.InnerException?.Message ?? ex.Message}",
                800);
            await _context.FinanceSyncOutboxes
                .Where(x => x.Gkey == item.Gkey)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, sent ? Sent : Pending)
                    .SetProperty(x => x.SentOn, sent ? DateTime.Now : null)
                    .SetProperty(x => x.RetryCount, item.RetryCount)
                    .SetProperty(x => x.LastAttemptOn, item.LastAttemptOn)
                    .SetProperty(x => x.LastError, sent ? null : error)
                    .SetProperty(x => x.ClaimToken, (string?)null)
                    .SetProperty(x => x.ClaimExpiresOn, (DateTime?)null),
                    cancellationToken);
        }
    }

    private async Task<List<FinanceSyncOutbox>> ClaimIdsAsync(
        IReadOnlyCollection<long> requestedIds,
        CancellationToken cancellationToken)
    {
        var ids = requestedIds.Distinct().Take(100).ToList();
        var now = DateTime.UtcNow;
        var claimToken = Guid.NewGuid().ToString("N");
        foreach (var gkey in ids)
        {
            await _context.FinanceSyncOutboxes
                .Where(x => x.Gkey == gkey &&
                    (x.Status == Pending || x.Status == RetryableError || x.Status == Uncertain) &&
                    (x.ClaimExpiresOn == null || x.ClaimExpiresOn < now))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ClaimToken, claimToken)
                    .SetProperty(x => x.ClaimExpiresOn, now.Add(ClaimLease)),
                    cancellationToken);
        }
        return await _context.FinanceSyncOutboxes
            .Where(x => x.ClaimToken == claimToken)
            .OrderBy(x => x.CreatedOn).ToListAsync(cancellationToken);
    }

    private async Task<List<FinanceSyncOutbox>> ClaimBatchAsync(
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        // LAST_ATTEMPT_ON is local time, like CREATED_ON.
        var retryNotBefore = DateTime.Now - AutomaticRetryInterval;
        var claimToken = Guid.NewGuid().ToString("N");
        var candidateIds = await _context.FinanceSyncOutboxes
            .AsNoTracking()
            .Where(x =>
                (x.Status == Pending || x.Status == Uncertain ||
                 (x.Status == RetryableError &&
                  (x.LastAttemptOn == null || x.LastAttemptOn < retryNotBefore))) &&
                (x.ClaimExpiresOn == null || x.ClaimExpiresOn < now))
            // Least recently tried first: events that keep failing take their turn
            // instead of filling every batch ahead of newer ones.
            .OrderBy(x => x.LastAttemptOn ?? x.CreatedOn)
            .Select(x => x.Gkey)
            // Ten rows per cycle keeps each claim lease comfortably inside
            // its two-minute window even in the worst case.
            .Take(10)
            .ToListAsync(cancellationToken);

        foreach (var gkey in candidateIds)
        {
            await _context.FinanceSyncOutboxes
                .Where(x => x.Gkey == gkey &&
                    (x.Status == Pending || x.Status == RetryableError ||
                     x.Status == Uncertain) &&
                    (x.ClaimExpiresOn == null || x.ClaimExpiresOn < now))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ClaimToken, claimToken)
                    .SetProperty(x => x.ClaimExpiresOn, now.Add(ClaimLease)),
                    cancellationToken);
        }

        return await _context.FinanceSyncOutboxes
            .Where(x => x.ClaimToken == claimToken)
            .OrderBy(x => x.CreatedOn)
            .ToListAsync(cancellationToken);
    }

    internal async Task<bool> DispatchClaimedAsync(
        FinanceSyncOutbox item,
        CancellationToken cancellationToken)
    {
        var wasUncertain = item.Status == Uncertain;
        item.LastAttemptOn = DateTime.Now;
        item.RetryCount++;

        try
        {
            var storedPayload = JsonSerializer.Deserialize<FinanceDocumentPayload>(
                item.Payload,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (storedPayload?.Movements == null || storedPayload.Movements.Count == 0)
                storedPayload = await RebuildInvoicePayloadAsync(item, storedPayload, cancellationToken);

            if (storedPayload?.Movements == null || storedPayload.Movements.Count == 0)
            {
                item.Status = BusinessError;
                item.LastError = string.Equals(item.SourceType, AdvanceSourceType, StringComparison.OrdinalIgnoreCase)
                    ? "This advance voucher's payment mode is not one FinanceTracker can post. Review the voucher in InvEntry."
                    : "No receipt, refund, credit, old-metal or advance / RD voucher that FinanceTracker can post was found on this invoice. Review its vouchers in InvEntry.";
                return false;
            }
            if (item.Status == Uncertain)
            {
                var reconciliation = await ReconcileAsync(
                    storedPayload, item, cancellationToken);
                if (reconciliation == ReconciliationResult.Posted)
                {
                    MarkSent(item);
                    return true;
                }
                if (reconciliation == ReconciliationResult.Unavailable)
                    return false;
            }

            var result = await _poster.PostAsync(storedPayload, cancellationToken);
            switch (result.Outcome)
            {
                case FinancePostingOutcome.Posted:
                    MarkSent(item);
                    return true;
                case FinancePostingOutcome.BusinessRejected:
                    item.Status = BusinessError;
                    item.LastError = Truncate(result.ErrorMessage, 800);
                    return false;
                default:
                    item.Status = RetryableError;
                    item.LastError = Truncate(result.ErrorMessage, 800);
                    return false;
            }
        }
        catch (Exception ex)
        {
            item.Status = wasUncertain ? Uncertain : RetryableError;
            item.LastError = Truncate(ex.Message, 800);
            return false;
        }
    }

    /// <summary>
    /// An invoice event saved with nothing to post may have become postable since
    /// (an earlier version left out invoices settled only by advance or RD).
    /// FinanceTracker reads the vouchers itself, so only the stored payload is stale.
    /// </summary>
    private async Task<FinanceDocumentPayload?> RebuildInvoicePayloadAsync(
        FinanceSyncOutbox item,
        FinanceDocumentPayload? storedPayload,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(item.SourceType, "INVOICE", StringComparison.OrdinalIgnoreCase) ||
            storedPayload is null)
        {
            return storedPayload;
        }

        FinanceDocumentPayload rebuilt;
        try
        {
            rebuilt = await _payloadBuilder.BuildAsync((int)item.SourceGkey,
                storedPayload.OrgGkey, storedPayload.LocationGkey, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return storedPayload;
        }

        if (rebuilt.Movements.Count == 0)
            return storedPayload;

        item.Payload = JsonSerializer.Serialize(rebuilt, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        return rebuilt;
    }

    private async Task<ReconciliationResult> ReconcileAsync(
        FinanceDocumentPayload payload,
        FinanceSyncOutbox item,
        CancellationToken cancellationToken)
    {
        var state = await _statusReader.GetStatusAsync(payload.OrgGkey,
            payload.SourceSystem, payload.SourceEventId, cancellationToken);
        return state switch
        {
            FinanceRemoteEventState.Posted => ReconciliationResult.Posted,
            FinanceRemoteEventState.NotPosted => ReconciliationResult.NotPosted,
            _ => ReconciliationResult.Unavailable
        };
    }

    private static void MarkSent(FinanceSyncOutbox item)
    {
        item.Status = Sent;
        item.SentOn = DateTime.Now;
        item.LastError = null;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        value = value.Trim();
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private enum ReconciliationResult
    {
        Posted,
        NotPosted,
        Unavailable
    }
}

public enum FinanceQueueResult
{
    Queued,
    AlreadyQueued,
    NotRequired
}

public enum FinanceRemoteEventState
{
    Posted,
    NotPosted,
    Unavailable
}

public sealed record FinanceDispatchProgress(int Completed, int Sent,
    int Remaining, long EventId, string EventStatus);
public sealed record FinanceDispatchBatchResult(int Requested, int Claimed,
    int Sent, int NotSent);
