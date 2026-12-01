using Workflow.Workflow.Engine;
using Workflow.Workflow.Engine.Core;

namespace Workflow.Workflow.Activities.Approval;

public class ApprovalTierInputHook(IWorkflowStateManager stateManager, IDateTimeProvider dateTimeProvider)
    : IResumeInputHook
{
    /// <summary>
    /// At <see cref="ApprovalTierRule.VerificationActivityId"/>, turns the verifier's <c>approvalTier</c> /
    /// <c>approvalTierReason</c> input into the <see cref="ApprovalTierRule.OverrideVariable"/> workflow
    /// variable. Proceed ('P') validates it (400 when invalid); every pass overwrites the variable, so
    /// an absent pick, Route Back, or a pick equal to the criterion clears a stale one. Server-owned
    /// keys are dropped from the client input at every activity, so a client cannot inject an override.
    /// Returns the STAGED input (server keys and tier remark added only after validation) as a NEW
    /// dictionary built from the original, never touching it: an execution-strategy retry re-runs this
    /// on the same original and must not stack a second tier line. The staged input is what the
    /// activity and the completion event see (<see cref="WorkflowExecutionResult.StagedInput"/>).
    /// </summary>
    public async Task<Dictionary<string, object>> BeforeActivityAsync(
        ResumeContext context, Dictionary<string, object> input, CancellationToken cancellationToken)
    {
        var (schema, instance, currentActivity, completedBy) = context;
        // Case-insensitive, so what is stripped is exactly what is read.
        var tierInput = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in input.Where(kv => ApprovalTierRule.IsServerOwned(kv.Key)))
            tierInput[kv.Key] = kv.Value;
        var isVerification = string.Equals(currentActivity.Id, ApprovalTierRule.VerificationActivityId,
            StringComparison.OrdinalIgnoreCase);
        if (tierInput.Count == 0 && !isVerification)
            return input; // nothing to strip or add: the common case passes through untouched

        // A copy that keeps the caller's comparer, minus the server-owned keys.
        var staged = new Dictionary<string, object>(input, input.Comparer);
        foreach (var key in staged.Keys.Where(ApprovalTierRule.IsServerOwned).ToList())
            staged.Remove(key);

        if (!isVerification)
            return staged;

        ApprovalTierOverride? tierOverride = null;
        var proceeds = staged.TryGetValue("decisionTaken", out var decision)
                       && string.Equals(decision?.ToString(), "P", StringComparison.OrdinalIgnoreCase);
        if (proceeds && ApprovalTierRule.HasTier(tierInput))
        {
            var criterion = ApprovalTierRule.GetCriterion(schema, instance.Variables)
                            ?? throw ApprovalTierRule.NoCriterion(schema, instance.Variables);
            tierOverride = ApprovalTierRule.FromVerificationInput(
                tierInput, criterion, completedBy ?? "system", dateTimeProvider.ApplicationNow);
            if (tierOverride is { Tier: ApprovalTier.CommitteeWithMeeting }
                && !ApprovalTierRule.CanReachMeetingBefore(schema, criterion.ApprovalActivityId))
                throw new BadRequestException(
                    "This workflow version has no meeting step reachable before the approval, so tier 3 cannot be chosen.",
                    null, "APPROVAL_TIER_MEETING_UNAVAILABLE");
        }

        var variables = new Dictionary<string, object>
        {
            // "" clears, like the other consume-once variables (meetingCommitteeId).
            [ApprovalTierRule.OverrideVariable] = (object?)tierOverride ?? ""
        };

        if (tierOverride is not null)
        {
            // Server-validated record of the pick, put back AFTER the strip so a client cannot forge it.
            // TaskActivity prefixes these into the verification execution's OutputData, and its
            // `comments` becomes the completed task's Remark: the user's own text first, then this line.
            var userComment = staged.TryGetValue("comments", out var c) ? c?.ToString() : null;
            staged["comments"] = ApprovalTierRule.BuildRemark(userComment, tierOverride);
            staged[ApprovalTierRule.TierKey] = tierOverride.Tier;
            staged[ApprovalTierRule.ReasonKey] = tierOverride.Reason;
            staged[ApprovalTierRule.CriterionKey] = tierOverride.CriterionTier;
            staged[ApprovalTierRule.ByKey] = tierOverride.By;
            staged[ApprovalTierRule.AtKey] = tierOverride.At;
        }
        else
        {
            // No pick this pass: blank the prefixed copies an earlier pass left in the instance variables.
            var prefix = ApprovalTierRule.VerificationActivityId.Replace('-', '_');
            foreach (var key in ApprovalTierRule.ReservedInputKeys)
                variables[$"{prefix}_{key}"] = "";
        }

        await stateManager.UpdateWorkflowVariablesAsync(instance, variables, cancellationToken);
        return staged;
    }
}
