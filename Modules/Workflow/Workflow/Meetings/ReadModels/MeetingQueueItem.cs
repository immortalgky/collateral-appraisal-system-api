using Shared.DDD;

namespace Workflow.Meetings.ReadModels;

public enum MeetingQueueItemStatus
{
    Queued,
    Assigned,
    Released
}

public class MeetingQueueItem : Entity<Guid>
{
    public Guid AppraisalId { get; private set; }
    public string? AppraisalNo { get; private set; }
    public decimal FacilityLimit { get; private set; }
    public decimal AppraisalValue { get; private set; }
    public Guid WorkflowInstanceId { get; private set; }
    public string ActivityId { get; private set; } = default!;
    public Guid? MeetingId { get; private set; }
    public MeetingQueueItemStatus Status { get; private set; }
    public DateTime EnqueuedAt { get; private set; }

    // Set only when the verifier chose a tier above the criterion (CriterionTier = the tier the value
    // alone would have picked).
    public int? CriterionTier { get; private set; }
    public string? OverrideReason { get; private set; }
    public string? OverriddenBy { get; private set; }
    public DateTime? OverriddenAt { get; private set; }

    private MeetingQueueItem() { }

    public static MeetingQueueItem CreateQueued(
        Guid appraisalId,
        string? appraisalNo,
        decimal facilityLimit,
        decimal appraisalValue,
        Guid workflowInstanceId,
        string activityId)
    {
        return new MeetingQueueItem
        {
            Id = Guid.CreateVersion7(),
            AppraisalId = appraisalId,
            AppraisalNo = appraisalNo,
            FacilityLimit = facilityLimit,
            AppraisalValue = appraisalValue,
            WorkflowInstanceId = workflowInstanceId,
            ActivityId = activityId,
            Status = MeetingQueueItemStatus.Queued,
            EnqueuedAt = DateTime.Now
        };
    }

    public void StampTierOverride(int criterionTier, string reason, string by, DateTime at)
    {
        CriterionTier = criterionTier;
        OverrideReason = reason;
        OverriddenBy = by;
        OverriddenAt = at;
    }

    public void UpdateAppraisalValue(decimal appraisalValue)
    {
        AppraisalValue = appraisalValue;
    }

    public void AssignTo(Guid meetingId)
    {
        if (Status != MeetingQueueItemStatus.Queued)
            throw new InvalidOperationException(
                $"Cannot assign queue item in status {Status} to a meeting");
        MeetingId = meetingId;
        Status = MeetingQueueItemStatus.Assigned;
    }

    public void ReturnToQueue()
    {
        if (Status != MeetingQueueItemStatus.Assigned)
            throw new InvalidOperationException(
                $"Cannot return queue item in status {Status} to queue");
        MeetingId = null;
        Status = MeetingQueueItemStatus.Queued;
    }

    public void Release()
    {
        if (Status != MeetingQueueItemStatus.Assigned)
            throw new InvalidOperationException(
                $"Cannot release queue item in status {Status}");
        Status = MeetingQueueItemStatus.Released;
    }

    /// <summary>
    /// Undoes a <see cref="Release"/>, putting the item back on the same meeting it was
    /// released from. The inverse of <see cref="Release"/>; used by a secretary recall.
    /// </summary>
    public void Requeue()
    {
        if (Status != MeetingQueueItemStatus.Released)
            throw new InvalidOperationException(
                $"Cannot requeue queue item in status {Status}");
        Status = MeetingQueueItemStatus.Assigned;
    }
}
