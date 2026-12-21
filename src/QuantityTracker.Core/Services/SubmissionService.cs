using Microsoft.Extensions.Logging;
using QuantityTracker.Core.Models;

namespace QuantityTracker.Core.Services;

public sealed class SubmissionService(
    ISubmissionRepository submissions,
    IDeviceRepository devices,
    AppEvents events,
    RuntimeContext context,
    IClock clock,
    ILogger<SubmissionService> logger) : ISubmissionService
{
    public async Task<SubmissionOutcome> SubmitAsync(int deviceId, int quantity, Guid submissionGuid, DateTime submittedAtUtc, CancellationToken ct = default)
    {
        try
        {
            var result = await submissions.CreateAsync(
                new NewSubmission(submissionGuid, deviceId, quantity, submittedAtUtc, context.IsSimulation ? "Simulation" : "Hardware"), ct);

            if (result.WasDuplicate)
            {
                logger.LogWarning("Submission {Guid} was already persisted (retry after a reported failure); not duplicated", submissionGuid);
                return new SubmissionOutcome(SubmissionOutcomeKind.AlreadySaved, result.Submission, null);
            }

            logger.LogInformation("Submission {Id} saved: device {Device} operator {Operator} qty {Qty}",
                result.Submission.Id, result.Submission.LogicalDeviceIdSnapshot, result.Submission.OperatorNameSnapshot, quantity);
            events.PublishSubmissionCreated(result.Submission);
            return new SubmissionOutcome(SubmissionOutcomeKind.Saved, result.Submission, null);
        }
        catch (SubmissionRejectedException ex)
        {
            logger.LogWarning("Submission of {Qty} from device {DeviceId} rejected: {Reason}", quantity, deviceId, ex.Message);
            TryLog(deviceId, DeviceEventType.InputRejected, $"Quantity {quantity} not recorded: {ex.Message}");
            return new SubmissionOutcome(SubmissionOutcomeKind.Rejected, null, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Database write failed for submission {Guid} (device {DeviceId}, qty {Qty})", submissionGuid, deviceId, quantity);
            TryLog(deviceId, DeviceEventType.SubmissionFailed, $"Quantity {quantity} NOT saved: {ex.Message}");
            return new SubmissionOutcome(SubmissionOutcomeKind.Failed, null, ex.Message);
        }
    }

    public async Task<bool> MarkDoneAsync(long submissionId, CancellationToken ct = default)
    {
        var ok = await submissions.MarkDoneAsync(submissionId, context.UserName, clock.UtcNow, ct);
        if (ok)
        {
            logger.LogInformation("Submission {Id} accepted by {User}", submissionId, context.UserName);
            events.PublishSubmissionsProcessed([submissionId], SubmissionStatus.Done);
        }
        return ok;
    }

    public async Task<int> ProcessAsync(IReadOnlyCollection<long> ids, SubmissionStatus status, CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        var changed = await submissions.ProcessAsync(ids, status, context.UserName, clock.UtcNow, ct);
        Published(changed, status);
        return changed.Count;
    }

    public async Task<int> ProcessTradeAsync(int? tradeId, long upToSequence, SubmissionStatus status, CancellationToken ct = default)
    {
        var changed = await submissions.ProcessTradeAsync(tradeId, upToSequence, status, context.UserName, clock.UtcNow, ct);
        Published(changed, status);
        return changed.Count;
    }

    private void Published(IReadOnlyList<Submission> changed, SubmissionStatus status)
    {
        if (changed.Count == 0) return;
        logger.LogInformation("{Count} submission(s) {Action} by {User}", changed.Count, SubmissionStatusText.Display(status).ToLowerInvariant(), context.UserName);
        events.PublishSubmissionsProcessed(changed.Select(s => s.Id).ToList(), status);
    }

    public Task RecordRejectionAsync(int deviceId, string text, string reason, CancellationToken ct = default) =>
        devices.AddEventAsync(deviceId, DeviceEventType.InputRejected, $"Input '{text}' rejected: {reason}", ct);

    private void TryLog(int deviceId, DeviceEventType type, string details)
    {
        try
        {
            _ = devices.AddEventAsync(deviceId, type, details).ContinueWith(
                t => logger.LogWarning(t.Exception, "Could not record device event"), TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record device event");
        }
    }
}
