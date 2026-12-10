using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

public static class ImportStateMachine
{
    public static JobItemStatus ResolveLivePhotoGroupStatus(
        bool hasPhotoResource,
        bool photoVerified,
        bool hasPairedVideoResource,
        bool pairedVideoVerified,
        bool wasCancelled)
    {
        if (wasCancelled)
        {
            return JobItemStatus.Cancelled;
        }

        if (!hasPhotoResource || !hasPairedVideoResource)
        {
            // Never mark an incomplete Live Photo as Succeeded (FR-016)
            return photoVerified || pairedVideoVerified
                ? JobItemStatus.AwaitingPartner
                : JobItemStatus.Failed;
        }

        if (photoVerified && pairedVideoVerified)
        {
            return JobItemStatus.Succeeded;
        }

        if (photoVerified || pairedVideoVerified)
        {
            return JobItemStatus.AwaitingPartner;
        }

        return JobItemStatus.Failed;
    }

    public static bool CanTransition(JobItemStatus from, JobItemStatus to)
    {
        if (from == to) return true;

        return from switch
        {
            JobItemStatus.Pending => to is JobItemStatus.InProgress or JobItemStatus.SkippedDuplicate or JobItemStatus.Cancelled or JobItemStatus.Failed,
            JobItemStatus.InProgress => to is JobItemStatus.Succeeded or JobItemStatus.SkippedDuplicate or JobItemStatus.AwaitingPartner or JobItemStatus.Failed or JobItemStatus.Cancelled,
            JobItemStatus.AwaitingPartner => to is JobItemStatus.InProgress or JobItemStatus.Succeeded or JobItemStatus.Failed or JobItemStatus.Cancelled,
            JobItemStatus.Failed => to is JobItemStatus.Pending or JobItemStatus.InProgress or JobItemStatus.Cancelled,
            JobItemStatus.Cancelled => to is JobItemStatus.Pending or JobItemStatus.InProgress,
            _ => false
        };
    }
}

public static class RestoreStateMachine
{
    public static JobItemStatus MapReceiptStatus(string? receiptStatus)
    {
        return receiptStatus?.Trim().ToLowerInvariant() switch
        {
            "succeeded" or "success" => JobItemStatus.Succeeded,
            "failed" or "error" => JobItemStatus.Failed,
            "cancelled" => JobItemStatus.Cancelled,
            _ => JobItemStatus.NeedsReview
        };
    }

    public static bool CanMarkSucceeded(JobItemStatus current, RestoreReceiptItem? receiptItem)
    {
        if (receiptItem is null)
        {
            return false;
        }

        return current is JobItemStatus.AwaitingPhoneConfirmation or JobItemStatus.NeedsReview &&
               string.Equals(receiptItem.Status, "succeeded", StringComparison.OrdinalIgnoreCase);
    }
}
