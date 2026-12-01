using Workflow.Workflow.Activities.Approval;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Engine.Core;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;

namespace Workflow.Meetings.Infrastructure;

public class MeetingRedirector(IWorkflowPersistenceService persistenceService, ILogger<MeetingRedirector> logger)
    : INextActivityRedirector
{
    /// <summary>
    /// An appraisal routed back from a meeting must return to that same meeting, whatever its
    /// reworked value. The tier switch picks by value, so a rework that drops below the meeting
    /// threshold would route straight to approval and orphan the meeting item as RoutedBack —
    /// the meeting could then never end. When the next step is an approval and this instance still
    /// has an open item on a live meeting, steer to the meeting activity instead; MeetingActivity re-enters on
    /// the item and the secretary releases it with that meeting's roster and committee.
    /// Only follows an edge the schema already has, so the graph is never jumped.
    /// </summary>
    public async Task<ActivityDefinition> RedirectAsync(
        WorkflowExecutionContext context,
        string currentActivityId,
        ActivityDefinition next,
        CancellationToken cancellationToken)
    {
        if (next.Type != ActivityTypes.ApprovalActivity)
            return next;

        // Meeting activities this step can reach. None (every non-meeting workflow, and every
        // approval entered straight from its meeting) → no DB lookup at all.
        var reachableMeetings = ApprovalTierRule.MeetingsFrom(context.Schema, currentActivityId);
        if (reachableMeetings.Count == 0)
            return next;

        var meetingActivityId = await persistenceService.GetOpenMeetingItemActivityIdAsync(
            context.WorkflowInstance.Id, cancellationToken);
        if (meetingActivityId is null)
        {
            // No meeting to return to. A verifier who picked tier 3 above the criterion still wants the
            // meeting (an open item above always wins over this).
            if (ApprovalTierRule.ReadOverride(context.WorkflowInstance.Variables) is not
                { Tier: ApprovalTier.CommitteeWithMeeting } pick || pick.ApprovalActivityId != next.Id)
                return next;

            // The meeting that leads into this approval, when the schema says so.
            var chosen = reachableMeetings.FirstOrDefault(m =>
                             context.Schema.Transitions.Any(t => t.From == m.Id && t.To == next.Id))
                         ?? reachableMeetings[0];
            logger.LogInformation(
                "MEETING-REDIRECT: Instance {InstanceId} redirected from {NextActivityId} to {MeetingActivityId} — " +
                "the verifier chose the meeting tier",
                context.WorkflowInstance.Id, next.Id, chosen.Id);
            return chosen;
        }

        var meeting = reachableMeetings.FirstOrDefault(a => a.Id == meetingActivityId);
        if (meeting is null)
        {
            logger.LogWarning(
                "MEETING-REDIRECT: Instance {InstanceId} has an open meeting item at {MeetingActivityId} but " +
                "{CurrentActivityId} has no transition to it; continuing to {NextActivityId}",
                context.WorkflowInstance.Id, meetingActivityId, currentActivityId, next.Id);
            return next;
        }

        logger.LogInformation(
            "MEETING-REDIRECT: Instance {InstanceId} redirected from {NextActivityId} to {MeetingActivityId} — " +
            "returning to the meeting it was routed back from",
            context.WorkflowInstance.Id, next.Id, meetingActivityId);
        return meeting;
    }
}
