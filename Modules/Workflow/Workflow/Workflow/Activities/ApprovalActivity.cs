using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shared.Data.Outbox;
using Shared.Messaging.Events;
using Workflow.Data.Repository;
using Workflow.Domain;
using Workflow.Domain.Committees;
using Workflow.Meetings.Domain;
using Workflow.Tasks.Authorization;
using Workflow.Data;
using Workflow.Workflow.Activities.Approval;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Engine.Expression;
using Workflow.Workflow.Events;
using Workflow.Workflow.Models;
using Workflow.Workflow.Schema;
using Workflow.Sla.Services;

namespace Workflow.Workflow.Activities;

public class ApprovalActivity : WorkflowActivityBase
{
    private readonly IApprovalMemberResolver _memberResolver;
    private readonly IApprovalVoteRepository _voteRepository;
    private readonly IPublisher _publisher;
    private readonly IIntegrationEventOutbox _outbox;
    private readonly ICommitteeRepository _committeeRepository;
    private readonly WorkflowDbContext _dbContext;
    private readonly ExpressionEvaluator _expressionEvaluator;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly ISlaCalculator _slaCalculator;
    private readonly ISegregationOfDutiesGuard _segregationOfDutiesGuard;
    private readonly ILogger<ApprovalActivity> _logger;

    public ApprovalActivity(
        IApprovalMemberResolver memberResolver,
        IApprovalVoteRepository voteRepository,
        IPublisher publisher,
        IIntegrationEventOutbox outbox,
        ICommitteeRepository committeeRepository,
        WorkflowDbContext dbContext,
        IDateTimeProvider dateTimeProvider,
        ISlaCalculator slaCalculator,
        ISegregationOfDutiesGuard segregationOfDutiesGuard,
        ILogger<ApprovalActivity> logger)
    {
        _memberResolver = memberResolver;
        _voteRepository = voteRepository;
        _publisher = publisher;
        _outbox = outbox;
        _committeeRepository = committeeRepository;
        _dbContext = dbContext;
        _dateTimeProvider = dateTimeProvider;
        _slaCalculator = slaCalculator;
        _segregationOfDutiesGuard = segregationOfDutiesGuard;
        _expressionEvaluator = new ExpressionEvaluator();
        _logger = logger;
    }

    public override string ActivityType => ActivityTypes.ApprovalActivity;
    public override string Name => "Approval Activity";
    public override string Description => "Multi-member committee approval with quorum and majority voting";

    protected override async Task<ActivityResult> ExecuteActivityAsync(ActivityContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var memberSourceConfig = GetProperty<MemberSourceConfig>(context, "memberSource");
            if (memberSourceConfig is null)
                return ActivityResult.Failed("memberSource property is required for ApprovalActivity");

            var inlineQuorum = GetProperty<QuorumConfig>(context, "quorum");
            var inlineMajority = GetProperty<MajorityConfig>(context, "majority");

            // Released from a meeting → approve under that meeting's committee, not the tier the
            // appraisal's current value would pick. A meeting item routed back for rework can come
            // back below the meeting threshold; it must still be judged (quorum, majority,
            // conditions, and the committeeCode stamped on the appraisal) by the group that heard it.
            var meetingCommitteeId = Guid.TryParse(
                GetVariable<string?>(context, "meetingCommitteeId", null), out var parsedMeetingCommitteeId)
                ? parsedMeetingCommitteeId
                : (Guid?)null;

            // The verifier picked a tier above the one the value would pick (validated against the
            // criterion when verification completed): approve under that tier's committee instead of
            // the value-based one. A meeting release above wins, so an item that came back from a
            // meeting is still judged by it.
            // Only the approval the criterion was computed for applies it (and consumes it). Tier 3 is
            // never approved without its meeting: with no meeting committee it falls back to memberSource.
            var tierOverride = ApprovalTierRule.ReadOverride(context.Variables) is { } stored
                               && stored.ApprovalActivityId == context.ActivityId
                ? stored
                : null;
            // Re-checked against the values this round sees: a value that rose since verification can
            // leave the pick at or below the criterion, and then it no longer applies (still consumed).
            var currentTier = tierOverride is null
                ? null
                : ApprovalTierRule.CriterionFor(context.ActivityId, memberSourceConfig, context.Variables)?.Tier;
            var overrideCommitteeCode =
                meetingCommitteeId is null
                && tierOverride is { Tier: not ApprovalTier.CommitteeWithMeeting } pick
                && pick.Tier > currentTier
                    ? ApprovalTier.ToCommitteeCode(pick.Tier)
                    : null;

            var effectiveMemberSource = meetingCommitteeId is { } committeeId
                ? new MemberSourceConfig("committee", null, null, committeeId, null, null)
                : overrideCommitteeCode is not null
                    ? new MemberSourceConfig("committee", null, overrideCommitteeCode, null, null, null)
                    : memberSourceConfig;

            // Resolve members, quorum, majority, conditions
            var groupInfo = await _memberResolver.ResolveMembersAsync(
                effectiveMemberSource, context.Variables, inlineQuorum, inlineMajority, cancellationToken);

            // Member override: the pending-meeting step supplies the roster of the meeting that
            // released this appraisal, so per-meeting add/remove/position edits govern who votes
            // here. Used instead of the committee's configured members; quorum/majority/conditions
            // still come from groupInfo. Each member's meeting position becomes their approval role,
            // which is what lands on ApprovalVote.MemberRole and what RoleRequired conditions match.
            var overrideMembers = GetVariable<List<MeetingMemberOverride>>(context, "meetingMemberOverrides", []);

            if (overrideMembers.Count > 0 && meetingCommitteeId is null)
                _logger.LogWarning(
                    "ApprovalActivity {ActivityId}: released from a meeting with no committee recorded; " +
                    "falling back to the value-based tier {CommitteeCode}",
                    context.ActivityId, groupInfo.CommitteeCode ?? "inline");
            var candidateMembers = overrideMembers.Count > 0
                ? overrideMembers.Select(m => new ApprovalMemberInfo(m.UserId, m.Role)).ToList()
                : groupInfo.Members;

            // Conflicted members: whoever completed an activity in pending-approval's excludeAssigneesFrom
            // (e.g. the Sign-off staff of the summary report) must not vote on their own appraisal.
            var conflicted = await _segregationOfDutiesGuard.GetConflictedUsersAsync(
                context.WorkflowInstance, context.ActivityId, candidateMembers.Select(m => m.Username),
                cancellationToken);
            var resolvedMembers = candidateMembers.Where(m => !conflicted.ContainsKey(m.Username)).ToList();
            var excludedSummary = conflicted.Count == 0
                ? "none"
                : string.Join(", ", conflicted.Select(c => $"{c.Key} ({c.Value})"));
            if (conflicted.Count > 0)
                _logger.LogInformation(
                    "ApprovalActivity {ActivityId}: excluded conflicted member(s) from committee {CommitteeCode} on instance {InstanceId}: {Excluded}",
                    context.ActivityId, groupInfo.CommitteeCode ?? "inline", context.WorkflowInstanceId, excludedSummary);

            if (overrideMembers.Count == 0 && context.Variables.ContainsKey("meetingMemberOverrides"))
            {
                // The variable exists but carries no members, so the ternary above silently fell
                // back to the committee's own members — the substitution this path exists to
                // prevent. MeetingRosterEligibility refuses to release an empty roster, so reaching
                // here means either that gate was bypassed or the roster was emptied after release.
                _logger.LogWarning(
                    "ApprovalActivity {ActivityId}: meetingMemberOverrides was present but empty; " +
                    "falling back to committee {CommitteeCode} members instead of the meeting roster",
                    context.ActivityId, groupInfo.CommitteeCode ?? "inline");
            }

            // A round that can never resolve would open and then sit Pending forever. Checked against
            // resolvedMembers — the released meeting roster or the committee, minus Conflicted members —
            // because that is the set the round actually runs with.
            var unresolvable = FindUnresolvableReason(groupInfo, resolvedMembers);
            if (unresolvable is not null)
                throw new ApprovalRoundUnresolvableException(
                    $"Committee {groupInfo.CommitteeName ?? groupInfo.CommitteeCode ?? "approval"} cannot decide this " +
                    $"appraisal: {unresolvable}. {resolvedMembers.Count} member(s) remain after excluding conflicted " +
                    $"members ({excludedSummary}). Contact an admin to fix the committee or meeting members, then try again.");

            var activityName = GetProperty(context, "activityName", context.ActivityId);
            var voteOptions = GetProperty<List<string>>(context, "voteOptions",
                new List<string> { "approve", "reject", "route_back" });

            // Build member assignments with unique task names
            var activityDisplayName = context.ActivityName;
            var memberAssignments = resolvedMembers
                .Select(m => new ApprovalMemberAssignment(m.Username, $"{activityName}:{m.Username}", activityDisplayName))
                .ToList();

            // Store resolved config in output data for ResumeActivityAsync
            var outputData = new Dictionary<string, object>
            {
                [$"{NormalizeActivityId(context.ActivityId)}_members"] = resolvedMembers,
                [$"{NormalizeActivityId(context.ActivityId)}_quorum"] = groupInfo.Quorum,
                [$"{NormalizeActivityId(context.ActivityId)}_majority"] = groupInfo.Majority,
                [$"{NormalizeActivityId(context.ActivityId)}_votingMode"] = groupInfo.VotingMode,
                [$"{NormalizeActivityId(context.ActivityId)}_conditions"] = groupInfo.Conditions,
                [$"{NormalizeActivityId(context.ActivityId)}_voteOptions"] = voteOptions,
                [$"{NormalizeActivityId(context.ActivityId)}_committeeName"] = groupInfo.CommitteeName ?? "",
                [$"{NormalizeActivityId(context.ActivityId)}_committeeCode"] = groupInfo.CommitteeCode ?? "",
                [$"{NormalizeActivityId(context.ActivityId)}_totalMembers"] = resolvedMembers.Count,
                // Audit: who was left out of this round, and the activity that made them conflicted.
                [$"{NormalizeActivityId(context.ActivityId)}_excludedMembers"] = conflicted.ToDictionary(),
                [$"{NormalizeActivityId(context.ActivityId)}_votesReceived"] = 0,
                ["activityName"] = activityName
            };

            // Consume-once: meetingMemberOverrides and meetingCommitteeId are GLOBAL variables, so
            // clear them now that this round has snapshotted them. A route_back from here flips the
            // meeting item to RoutedBack, and the engine sends the reworked appraisal back to that
            // meeting whatever its new value; the next release supplies a fresh roster and committee.
            // Clearing keeps a later round that never passed a meeting from inheriting stale ones.
            if (overrideMembers.Count > 0)
                outputData["meetingMemberOverrides"] = new List<MeetingMemberOverride>();
            if (meetingCommitteeId is not null)
                outputData["meetingCommitteeId"] = "";
            // Same for the verifier's tier pick: it governs this round only.
            if (tierOverride is not null)
                outputData[ApprovalTierRule.OverrideVariable] = "";

            // Calculate the SLA deadline via the business-time SLA calculator — the same path
            // TaskActivity uses — so approval activities (a) count in BUSINESS hours (excl.
            // weekends/holidays/lunch) and (b) honour the SlaPolicy config (per-activity OLA,
            // group windows, wildcards) from the OLA/SLA Targets screen, instead of a naive calendar
            // `now + timeout`. The workflow JSON `timeoutDuration` is the fallback default when no
            // policy matches. (Previously: now.Add(PT72H) stamped a 72-CALENDAR-hour deadline, which
            // the business-hours task list then rendered as ~24h remaining.)
            TimeSpan? defaultTimeout = null;
            var timeoutDuration = GetProperty<string>(context, "timeoutDuration");
            if (!string.IsNullOrEmpty(timeoutDuration))
            {
                try { defaultTimeout = System.Xml.XmlConvert.ToTimeSpan(timeoutDuration); }
                catch { /* invalid format — fall back to SLA config policies */ }
            }

            var companyId = context.WorkflowInstance.Variables.TryGetValue("assignedCompanyId", out var cid)
                            && Guid.TryParse(cid?.ToString(), out var parsedCid)
                ? parsedCid : (Guid?)null;
            // SLA "loan type" axis carries banking-segment values; appraisalType scopes per-type policies.
            var loanType = context.WorkflowInstance.Variables.TryGetValue("bankingSegment", out var seg)
                           && !string.IsNullOrWhiteSpace(seg?.ToString())
                ? seg!.ToString() : null;
            var appraisalType = context.WorkflowInstance.Variables.TryGetValue("appraisalType", out var at)
                ? at?.ToString() : null;
            var slaCorrelationId = !string.IsNullOrEmpty(context.WorkflowInstance.CorrelationId)
                && Guid.TryParse(context.WorkflowInstance.CorrelationId, out var parsedCorr)
                ? parsedCorr : (Guid?)null;

            var deadline = await _slaCalculator.CalculateActivityDueAtAsync(
                context.ActivityId,
                context.WorkflowInstance.WorkflowDefinitionId,
                companyId,
                loanType,
                appraisalType,
                _dateTimeProvider.ApplicationNow,
                defaultTimeout,
                context.WorkflowInstance.WorkflowDueAt,
                correlationId: slaCorrelationId,
                appointmentDate: null,   // approval activities are assignment-anchored (never appointment-anchored)
                cancellationToken);
            DateTime? dueAt = deadline.DueAt;
            // The resolved policy budget (24/48/72h) — persisted for display alongside the due date.
            int? slaDurationHours = deadline.DurationHours;

            // Parity with TaskActivity: if a group window governs this activity, use the shared window
            // deadline. Approval activities aren't window members in the default seed (→ null here), but
            // this keeps them config-driven if a window is ever defined to span them.
            var governing = await _slaCalculator.ResolveGoverningStageDueAtAsync(
                context.ActivityId,
                context.WorkflowInstance.WorkflowDefinitionId,
                companyId,
                loanType,
                appraisalType,
                _dateTimeProvider.ApplicationNow,
                correlationId: slaCorrelationId,
                appointmentDate: null,
                cancellationToken);
            if (governing is not null)
            {
                dueAt = governing.DueAt;
                slaDurationHours = governing.DurationHours;
            }

            // Use CorrelationId if available
            var correlationGuid = !string.IsNullOrEmpty(context.WorkflowInstance.CorrelationId)
                && Guid.TryParse(context.WorkflowInstance.CorrelationId, out var parsed)
                    ? parsed
                    : context.WorkflowInstance.Id;

            var appraisalNumber = context.WorkflowInstance.Variables.TryGetValue("appraisalNumber", out var appraisalNumObj)
                ? appraisalNumObj?.ToString()
                : null;

            // Publish event to create PendingTasks for all members
            await _publisher.Publish(new ApprovalTasksAssignedEvent(
                correlationGuid,
                activityName,
                memberAssignments,
                _dateTimeProvider.ApplicationNow,
                context.WorkflowInstanceId,
                context.ActivityId,
                dueAt,
                context.WorkflowInstance.StartedBy,
                context.WorkflowInstance.Name,
                appraisalNumber,
                context.Movement,
                groupInfo.CommitteeCode,
                slaDurationHours), cancellationToken);

            _logger.LogInformation(
                "ApprovalActivity {ActivityId} started with {MemberCount} members, committee={CommitteeCode}, memberOverride={IsOverride}",
                context.ActivityId, resolvedMembers.Count, groupInfo.CommitteeCode ?? "inline", overrideMembers.Count > 0);

            return ActivityResult.Pending(outputData);
        }
        catch (Exception ex) when (ex is not ApprovalRoundUnresolvableException)
        {
            _logger.LogError(ex, "Error executing ApprovalActivity {ActivityId}", context.ActivityId);
            return ActivityResult.Failed($"ApprovalActivity failed: {ex.Message}");
        }
    }

    protected override async Task<ActivityResult> ResumeActivityAsync(ActivityContext context,
        Dictionary<string, object> resumeInput, CancellationToken cancellationToken = default)
    {
        try
        {
            var normalizedId = NormalizeActivityId(context.ActivityId);

            // Get execution ID for this round
            var execution = FindActivityExecution(context);
            if (execution is null)
                return ActivityResult.Failed("No in-progress execution found");

            var executionId = execution.Id;

            // Extract voter info from resume input
            var voter = resumeInput.TryGetValue("completedBy", out var cb) ? cb?.ToString() : null;
            if (string.IsNullOrEmpty(voter))
                return ActivityResult.Failed("completedBy is required");

            var vote = resumeInput.TryGetValue("decisionTaken", out var dt) ? dt?.ToString() : null;
            if (string.IsNullOrEmpty(vote))
                return ActivityResult.Failed("decisionTaken is required");

            var comments = resumeInput.TryGetValue("comments", out var c) ? c?.ToString() : null;

            // Recall short-circuit: the secretary undoing a release is a system action, not a
            // member vote. Placed before the voteOptions/member checks below because the
            // secretary is not a committee member and "recall_to_meeting" is not among the
            // configured voteOptions for this activity.
            //
            // "recall_to_meeting" alone is just a string in the resume payload — nothing stops
            // an arbitrary caller reaching this resume path (e.g. CompleteActivityEndpoint has
            // no authorization) from forging it and closing the round with no vote guard. Only
            // short-circuit when the state a genuine recall actually produces is present: the
            // RecallMeetingItem command handler resets this instance's MeetingItem to Pending and
            // FLUSHES it (explicit SaveChanges) before resuming pending-approval inline, so a real
            // recall has a persisted Pending decision item by the time this query runs. A forged
            // call ran no UndoRelease, so the committed row is still Released, this query is false,
            // and "recall_to_meeting" falls through to the vote path where voteOptions rejects it.
            if (vote.Equals(MeetingOutcomes.Recalled, StringComparison.OrdinalIgnoreCase))
            {
                // Cancelled meetings are excluded for the same reason MeetingActivity excludes
                // them: Meeting.Cancel() leaves its items behind as Decision/Pending, so an
                // appraisal that was ever cancel-and-rescheduled carries a stale Pending row for
                // this same workflow instance. Without this filter that stale row satisfies the
                // gate and a forged recall succeeds — which is the exact hole this check exists
                // to close.
                var recalledByAggregate = await _dbContext.MeetingItems.AnyAsync(mi =>
                    mi.WorkflowInstanceId == context.WorkflowInstanceId &&
                    mi.Kind == MeetingItemKind.Decision &&
                    mi.ItemDecision == ItemDecision.Pending &&
                    _dbContext.Meetings.Any(m => m.Id == mi.MeetingId && m.Status != MeetingStatus.Cancelled),
                    cancellationToken);

                if (recalledByAggregate)
                {
                    execution.StampMovement("B");

                    // Tear down every per-member PendingTask fanned out for this round via the
                    // existing ApprovalRoundClosedEventHandler. No ApprovalVote is written — a
                    // recall never counted as a vote.
                    await _publisher.Publish(new ApprovalRoundClosedEvent(
                        context.WorkflowInstanceId, context.ActivityId,
                        _dateTimeProvider.ApplicationNow, "Recalled"), cancellationToken);

                    _logger.LogInformation(
                        "ApprovalActivity {ActivityId}: recalled by {Actor} - round closed, returning to pending-meeting",
                        context.ActivityId, voter);

                    return ActivityResult.Success(new Dictionary<string, object>
                    {
                        ["decision"] = MeetingOutcomes.Recalled
                    });
                }

                _logger.LogWarning(
                    "ApprovalActivity {ActivityId}: received decisionTaken='recall_to_meeting' from {Voter} but " +
                    "no Pending MeetingItem backs it - rejecting as an ordinary vote instead of recalling",
                    context.ActivityId, voter);
                // Falls through to the normal vote path below, which rejects it via voteOptions.
            }

            // Get stored config from workflow variables
            var members = GetVariable<List<ApprovalMemberInfo>>(context, $"{normalizedId}_members",
                new List<ApprovalMemberInfo>());
            var quorumConfig = GetVariable<QuorumConfig>(context, $"{normalizedId}_quorum",
                new QuorumConfig("Fixed", 1));
            var majorityConfig = GetVariable<MajorityConfig>(context, $"{normalizedId}_majority",
                new MajorityConfig("Simple", "approve"));
            var conditions = GetVariable<List<ApprovalConditionInfo>>(context, $"{normalizedId}_conditions",
                new List<ApprovalConditionInfo>());
            // Default "Quorum" preserves the pre-existing early-decide behavior for any in-flight
            // round started before this variable was written.
            var votingMode = GetVariable<string>(context, $"{normalizedId}_votingMode", "Quorum");
            var requireAllVotes = string.Equals(votingMode, "WaitForAll", StringComparison.OrdinalIgnoreCase);
            var voteOptions = GetVariable<List<string>>(context, $"{normalizedId}_voteOptions",
                new List<string> { "approve", "reject", "route_back" });
            var activityName = GetVariable(context, "activityName", context.ActivityId);

            // Validate vote option
            if (!voteOptions.Contains(vote, StringComparer.OrdinalIgnoreCase))
                return ActivityResult.Failed($"Invalid vote option '{vote}'. Allowed: {string.Join(", ", voteOptions)}");

            // Validate voter is a member
            var memberInfo = members.FirstOrDefault(m =>
                string.Equals(m.Username, voter, StringComparison.OrdinalIgnoreCase));
            if (memberInfo is null)
                return ActivityResult.Failed($"User '{voter}' is not a member of this approval group");

            // Get CorrelationId
            var correlationGuid = !string.IsNullOrEmpty(context.WorkflowInstance.CorrelationId)
                && Guid.TryParse(context.WorkflowInstance.CorrelationId, out var parsed)
                    ? parsed
                    : context.WorkflowInstance.Id;

            // Immediate route-back check
            if (vote.Equals("route_back", StringComparison.OrdinalIgnoreCase))
            {
                var rbAppraisalId = ResolveAppraisalId(context.Variables);
                if (rbAppraisalId is null)
                    _logger.LogWarning(
                        "ApprovalActivity {ActivityId}: appraisalId missing from variables; route_back vote by {Voter} stored with empty AppraisalId and will be invisible to history.",
                        context.ActivityId, voter);

                // Save the route_back vote for audit
                var rbVote = ApprovalVote.Create(
                    rbAppraisalId ?? Guid.Empty,
                    context.WorkflowInstanceId, context.ActivityId, executionId,
                    voter, memberInfo.Role, vote, comments);
                await _voteRepository.AddVoteAsync(rbVote, cancellationToken);

                // Resolve movement ("B" for route_back). Stamp both the completed task
                // and the activity execution row so the next activity inherits "B".
                var rbMovement = ResolveActionMovement(context, vote);
                execution.StampMovement(rbMovement);

                // Publish task completed for this member
                await _publisher.Publish(new TaskCompletedDomainEvent(
                    correlationGuid, $"{activityName}:{voter}", vote, _dateTimeProvider.ApplicationNow, voter,
                    context.WorkflowInstance.Name, comments, null, rbMovement,
                    rbAppraisalId, context.ActivityId), cancellationToken);

                var rbOutput = BuildOutputData(normalizedId, "route_back", 0, 0, 1,
                    1, members.Count,
                    GetVariable<string>(context, $"{normalizedId}_committeeName"),
                    GetVariable<string>(context, $"{normalizedId}_committeeCode"));
                rbOutput["decision"] = "route_back";

                // The round resolves immediately on a single route_back; close out the still-open
                // tasks of members who never voted so they don't dangle.
                await _publisher.Publish(new ApprovalRoundClosedEvent(
                    context.WorkflowInstanceId, context.ActivityId, _dateTimeProvider.ApplicationNow,
                    "RouteBack"), cancellationToken);

                // Mirror the route-back onto the meeting that released this appraisal.
                //
                // Without this the MeetingItem stays Released: the meeting's status goes stale,
                // and because MeetingActivity only re-enters items whose decision is NOT Released,
                // the reworked appraisal gets enqueued onto a DIFFERENT meeting instead of
                // returning to the one that sent it back.
                //
                // The Meeting aggregate is mutated through the same DbContext MeetingActivity
                // uses; the engine checkpoints workflow state after each activity, which flushes
                // this alongside it.
                if (rbAppraisalId is not null)
                {
                    await RecordRouteBackOnMeetingAsync(
                        rbAppraisalId.Value, context.WorkflowInstanceId, voter, comments,
                        context.ActivityId, cancellationToken);
                }

                _logger.LogInformation(
                    "ApprovalActivity {ActivityId}: {Voter} voted route_back - immediate return",
                    context.ActivityId, voter);

                return ActivityResult.Success(rbOutput);
            }

            // Check duplicate vote
            var hasVoted = await _voteRepository.HasMemberVotedAsync(executionId, voter, cancellationToken);
            if (hasVoted)
                return ActivityResult.Failed($"Member '{voter}' has already voted in this round");

            var voteAppraisalId = ResolveAppraisalId(context.Variables);
            if (voteAppraisalId is null)
                _logger.LogWarning(
                    "ApprovalActivity {ActivityId}: appraisalId missing from variables; vote by {Voter} stored with empty AppraisalId and will be invisible to history.",
                    context.ActivityId, voter);

            // Record the vote. The DB has a unique index on (ActivityExecutionId, Member)
            // so a concurrent duplicate will throw DbUpdateException even if HasMemberVotedAsync passed.
            ApprovalVote approvalVote;
            try
            {
                approvalVote = ApprovalVote.Create(
                    voteAppraisalId ?? Guid.Empty,
                    context.WorkflowInstanceId, context.ActivityId, executionId,
                    voter, memberInfo.Role, vote, comments);
                await _voteRepository.AddVoteAsync(approvalVote, cancellationToken);
            }
            catch (DbUpdateException)
            {
                return ActivityResult.Failed("Member has already voted in this round");
            }

            // Resolve movement for this vote — used on the per-member completed task
            // stamp and, if the quorum is reached below, on the activity execution row.
            var voteMovement = ResolveActionMovement(context, vote);

            // Publish task completed for this member
            await _publisher.Publish(new TaskCompletedDomainEvent(
                correlationGuid, $"{activityName}:{voter}", vote, _dateTimeProvider.ApplicationNow, voter,
                context.WorkflowInstance.Name, comments, null, voteMovement,
                voteAppraisalId, context.ActivityId), cancellationToken);

            // Get all votes for this round
            var allVotes = await _voteRepository.GetVotesForExecutionAsync(executionId, cancellationToken);

            var targetVote = majorityConfig.TargetVote ?? "approve";
            var approveCount = allVotes.Count(v => v.Vote.Equals(targetVote, StringComparison.OrdinalIgnoreCase));
            var rejectCount = allVotes.Count(v => v.Vote.Equals("reject", StringComparison.OrdinalIgnoreCase));
            var routeBackCount = allVotes.Count(v => v.Vote.Equals("route_back", StringComparison.OrdinalIgnoreCase));
            var totalVotes = allVotes.Count;
            var totalMembers = members.Count;

            _logger.LogInformation(
                "ApprovalActivity {ActivityId}: Vote recorded by {Voter}={Vote}. Total: {TotalVotes}/{TotalMembers}, Approve={Approve}, Reject={Reject}",
                context.ActivityId, voter, vote, totalVotes, totalMembers, approveCount, rejectCount);

            // Check approval conditions
            var conditionsMet = CheckApprovalConditions(conditions, allVotes, targetVote);

            // Check quorum
            var requiredQuorum = GetRequiredQuorum(quorumConfig, totalMembers);
            var quorumMet = totalVotes >= requiredQuorum;

            // Check majority (evaluated against ALL members, not just the votes cast)
            var majorityMet = CheckMajority(majorityConfig, approveCount, totalVotes, totalMembers);

            // Has every member voted this round?
            var allVoted = totalVotes >= totalMembers;

            // Decide whether the round resolves (advances). Only the APPROVE outcome advances —
            // when the approve condition is not met the round does nothing and stays Pending.
            //   WaitForAll (consensus): wait until everyone has voted, then require the approve rule.
            //   Quorum: resolve as soon as quorum + majority are met (may be before everyone votes).
            var decided = requireAllVotes
                ? allVoted && conditionsMet && majorityMet
                : conditionsMet && quorumMet && majorityMet;

            // Concurrent completion: approval resumes on the same instance are serialized by an
            // exclusive application lock acquired in WorkflowService.ExecuteResumeWorkflowAsync
            // ($"wf-approval:{instanceId}"), so two voters cannot evaluate decided==true at once — the
            // second waits, then reloads fresh state and either sees the round already Completed
            // (FindActivityExecution returns null → graceful Failed) or records its own vote. The
            // CompletedTask PK reuse (from PendingTask.Id) and the idempotent Appraisal-side
            // integration event remain as defense-in-depth.
            if (decided)
            {
                var decision = targetVote;
                var successOutput = BuildOutputData(normalizedId, decision, approveCount, rejectCount,
                    routeBackCount, totalVotes, totalMembers,
                    GetVariable<string>(context, $"{normalizedId}_committeeName"),
                    GetVariable<string>(context, $"{normalizedId}_committeeCode"));
                successOutput["decision"] = decision;
                execution.StampMovement(voteMovement);

                // Quorum mode can resolve before everyone has voted — close out the still-open
                // tasks of members who never voted so they don't dangle. (No-op when all voted.)
                if (!allVoted)
                {
                    await _publisher.Publish(new ApprovalRoundClosedEvent(
                        context.WorkflowInstanceId, context.ActivityId,
                        _dateTimeProvider.ApplicationNow, "Closed"), cancellationToken);
                }

                // Evaluate decision conditions if configured
                var decisionConditions = GetProperty<Dictionary<string, string>>(context, "decisionConditions");
                if (decisionConditions != null && decisionConditions.Any())
                {
                    var combinedVars = new Dictionary<string, object>(context.Variables);
                    foreach (var kvp in successOutput) combinedVars[kvp.Key] = kvp.Value;
                    combinedVars[$"{normalizedId}_decision"] = decision;

                    foreach (var dc in decisionConditions)
                    {
                        try
                        {
                            if (_expressionEvaluator.EvaluateExpression(dc.Value, combinedVars))
                            {
                                successOutput["decision"] = dc.Key;
                                break;
                            }
                        }
                        catch { /* skip failed conditions */ }
                    }
                }

                _logger.LogInformation(
                    "ApprovalActivity {ActivityId}: Decision reached - {Decision}. Votes: {Approve}/{Reject}/{RouteBack}",
                    context.ActivityId, successOutput["decision"], approveCount, rejectCount, routeBackCount);

                // Emit committee approval event when decision == "approve".
                // Consumers:
                //   - Appraisal module: stamps CompletedAt + ApprovedByCommittee on the aggregate.
                //   - Workflow Meetings: enqueues AppraisalAcknowledgementQueueItem (filtered by committee code).
                if (successOutput["decision"] is string finalDecision &&
                    string.Equals(finalDecision, "approve", StringComparison.OrdinalIgnoreCase))
                {
                    var appraisalId = ResolveAppraisalId(context.Variables);
                    if (appraisalId is not null)
                    {
                        var committeeCode = GetVariable<string>(context, $"{normalizedId}_committeeCode") ?? string.Empty;
                        var committeeName = GetVariable<string>(context, $"{normalizedId}_committeeName");
                        var appraisalNo = context.WorkflowInstance.Variables.TryGetValue("appraisalNumber", out var appraisalNumObj)
                            ? appraisalNumObj?.ToString()
                            : null;

                        // Resolve CommitteeId for the ack-queue consumer. A missing committee row is
                        // non-fatal — we still publish the event (the Appraisal consumer still needs it);
                        // the ack consumer will just not find a mapping in AcknowledgementGroupSettings
                        // and will skip silently.
                        Guid committeeId = Guid.Empty;
                        if (!string.IsNullOrEmpty(committeeCode))
                        {
                            try
                            {
                                var committee = await _committeeRepository.GetByCodeAsync(committeeCode, cancellationToken);
                                if (committee is not null)
                                {
                                    committeeId = committee.Id;
                                }
                                else
                                {
                                    _logger.LogWarning(
                                        "ApprovalActivity {ActivityId}: Committee with code '{CommitteeCode}' not found; CommitteeId will be Guid.Empty in event",
                                        context.ActivityId, committeeCode);
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex,
                                    "ApprovalActivity {ActivityId}: Failed to resolve CommitteeId for code '{CommitteeCode}'; CommitteeId will be Guid.Empty in event",
                                    context.ActivityId, committeeCode);
                            }
                        }

                        // For committee-with-meeting (tier 3) the preceding MeetingActivity stamped a
                        // "{normalized}_meetingId" variable. Scan for it; absent for direct approvals.
                        Guid? decisionMeetingId = null;
                        foreach (var kv in context.Variables)
                        {
                            if (kv.Key.EndsWith("_meetingId", StringComparison.OrdinalIgnoreCase)
                                && Guid.TryParse(kv.Value?.ToString(), out var parsedMeetingId)
                                && parsedMeetingId != Guid.Empty)
                            {
                                decisionMeetingId = parsedMeetingId;
                                break;
                            }
                        }

                        _outbox.Publish(new AppraisalApprovedIntegrationEvent
                        {
                            AppraisalId = appraisalId.Value,
                            CommitteeCode = committeeCode,
                            CommitteeName = committeeName,
                            ApprovedAt = _dateTimeProvider.ApplicationNow,
                            ApprovedBy = voter,
                            AppraisalNo = appraisalNo,
                            CommitteeId = committeeId,
                            VotesApprove = approveCount,
                            VotesReject = rejectCount,
                            VotesRouteBack = routeBackCount,
                            DecisionMeetingId = decisionMeetingId
                        }, appraisalId.Value.ToString());

                        _logger.LogInformation(
                            "ApprovalActivity {ActivityId}: Published AppraisalApprovedIntegrationEvent for AppraisalId {AppraisalId} CommitteeCode {CommitteeCode} CommitteeId {CommitteeId}",
                            context.ActivityId, appraisalId.Value, committeeCode, committeeId);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "ApprovalActivity {ActivityId}: Decision=approve but no appraisalId in workflow variables; skipping committee approval emit",
                            context.ActivityId);
                    }
                }

                // Emit committee rejection event when decision == "reject".
                // Consumer: Collateral module spools a PendingCollateralResult (the Collateral Result
                // export no longer sends rejected appraisals, so the row stays unsent).
                if (successOutput["decision"] is string rejDecision &&
                    string.Equals(rejDecision, "reject", StringComparison.OrdinalIgnoreCase))
                {
                    var rejAppraisalId = ResolveAppraisalId(context.Variables);
                    if (rejAppraisalId is not null)
                    {
                        var rejCommitteeCode = GetVariable<string>(context, $"{normalizedId}_committeeCode") ?? string.Empty;
                        var rejCommitteeName = GetVariable<string>(context, $"{normalizedId}_committeeName");
                        var rejAppraisalNo = context.WorkflowInstance.Variables.TryGetValue("appraisalNumber", out var rejNumObj)
                            ? rejNumObj?.ToString()
                            : null;

                        _outbox.Publish(new AppraisalRejectedIntegrationEvent
                        {
                            AppraisalId = rejAppraisalId.Value,
                            AppraisalNo = rejAppraisalNo,
                            RejectedAt = _dateTimeProvider.ApplicationNow,
                            RejectedBy = voter,
                            CommitteeCode = rejCommitteeCode,
                            CommitteeName = rejCommitteeName,
                            VotesApprove = approveCount,
                            VotesReject = rejectCount,
                            VotesRouteBack = routeBackCount
                        }, rejAppraisalId.Value.ToString());

                        _logger.LogInformation(
                            "ApprovalActivity {ActivityId}: Published AppraisalRejectedIntegrationEvent for AppraisalId {AppraisalId} CommitteeCode {CommitteeCode}",
                            context.ActivityId, rejAppraisalId.Value, rejCommitteeCode);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "ApprovalActivity {ActivityId}: Decision=reject but no appraisalId in workflow variables; skipping rejection emit",
                            context.ActivityId);
                    }
                }

                // This round concluded (approve/reject): if it was the last open one on a meeting
                // that is waiting on votes, the meeting ends now.
                if (ApprovalRoundQuery.IsConcludingDecision(successOutput["decision"]?.ToString())
                    && ResolveAppraisalId(context.Variables) is { } concludedAppraisalId)
                {
                    await EndMeetingIfLastRoundConcludedAsync(
                        concludedAppraisalId, context.WorkflowInstanceId, context.ActivityId, cancellationToken);
                }

                return ActivityResult.Success(successOutput);
            }

            // Everyone has voted but approve was not reached (WaitForAll wedge, or Quorum mode with
            // approve unmet). The engine keeps the round Pending, but for the meeting it is concluded
            // (as "reject", see ApprovalRoundQuery). The current vote is not flushed yet, so the hook
            // counts this round as concluded itself.
            if (allVoted && ResolveAppraisalId(context.Variables) is { } votedOutAppraisalId)
            {
                await EndMeetingIfLastRoundConcludedAsync(
                    votedOutAppraisalId, context.WorkflowInstanceId, context.ActivityId, cancellationToken);
            }

            // WaitForAll: everyone has voted but the approve rule was not met. By design the round
            // does nothing (stays Pending, application not completed) — but at this point every
            // per-member task has been removed, so the round is wedged with no in-band action left.
            // Log it so the stuck state is observable; recovery is an out-of-band workflow cancel.
            if (requireAllVotes && allVoted)
            {
                _logger.LogWarning(
                    "ApprovalActivity {ActivityId}: all {TotalMembers} members voted but approve rule not met " +
                    "(approve={Approve}, reject={Reject}) — round stays Pending (do-nothing). Approval is now stalled.",
                    context.ActivityId, totalMembers, approveCount, rejectCount);
            }

            // Not yet decided — return Pending with current state
            var pendingOutput = BuildOutputData(normalizedId, null, approveCount, rejectCount,
                routeBackCount, totalVotes, totalMembers,
                GetVariable<string>(context, $"{normalizedId}_committeeName"),
                GetVariable<string>(context, $"{normalizedId}_committeeCode"));
            pendingOutput[$"{normalizedId}_votesReceived"] = totalVotes;
            pendingOutput[$"{normalizedId}_quorumMet"] = quorumMet;
            pendingOutput[$"{normalizedId}_majorityMet"] = majorityMet;

            return ActivityResult.Pending(pendingOutput);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error resuming ApprovalActivity {ActivityId}", context.ActivityId);
            return ActivityResult.Failed($"ApprovalActivity resume failed: {ex.Message}");
        }
    }

    public override Task<Core.ValidationResult> ValidateAsync(ActivityContext context,
        CancellationToken cancellationToken = default)
    {
        var memberSource = GetProperty<MemberSourceConfig>(context, "memberSource");
        if (memberSource is null)
            return Task.FromResult(Core.ValidationResult.Failure("memberSource is required for ApprovalActivity"));

        return Task.FromResult(Core.ValidationResult.Success());
    }

    /// <summary>
    /// Flips this appraisal's meeting item from Released to RoutedBack after a committee approver
    /// voted route_back, and reopens the meeting if the release had auto-ended it.
    ///
    /// Best-effort by design: an appraisal can reach an approval activity without ever passing
    /// through a meeting gate, so "no released meeting item" is a normal outcome, not an error.
    /// Failures are logged rather than thrown — the approver's vote and the workflow's backward
    /// transition are already committed, and failing the activity here would strand the workflow
    /// for a bookkeeping problem.
    /// </summary>
    private async Task RecordRouteBackOnMeetingAsync(
        Guid appraisalId,
        Guid workflowInstanceId,
        string voter,
        string? comments,
        string activityId,
        CancellationToken cancellationToken)
    {
        try
        {
            var found = await FindReleasedMeetingItemAsync(appraisalId, workflowInstanceId, cancellationToken);
            if (found is null)
            {
                _logger.LogDebug(
                    "ApprovalActivity {ActivityId}: no released meeting item for appraisal {AppraisalId}; " +
                    "nothing to route back on the meeting side",
                    activityId, appraisalId);
                return;
            }

            var (meetingItem, meeting) = found.Value;
            if (meeting is null || meeting.Status == MeetingStatus.Cancelled)
            {
                _logger.LogWarning(
                    "ApprovalActivity {ActivityId}: meeting {MeetingId} for appraisal {AppraisalId} is " +
                    "missing or cancelled; skipping meeting-side route back",
                    activityId, meetingItem.MeetingId, appraisalId);
                return;
            }

            meeting.RecordApproverRouteBack(appraisalId, voter, comments, _dateTimeProvider.ApplicationNow);

            _logger.LogInformation(
                "ApprovalActivity {ActivityId}: approver {Voter} routed back appraisal {AppraisalId}; " +
                "meeting {MeetingId} item set to RoutedBack and meeting status is now {Status}",
                activityId, voter, appraisalId, meeting.Id, meeting.Status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "ApprovalActivity {ActivityId}: failed to mirror approver route back onto the meeting " +
                "for appraisal {AppraisalId}. The appraisal will re-queue onto a new meeting instead of " +
                "returning to its original one.",
                activityId, appraisalId);
        }
    }

    /// <summary>
    /// The Released Decision MeetingItem of this appraisal+instance (newest first) and the Meeting
    /// aggregate it belongs to, loaded with its Items. Null when there is no such item — a
    /// non-meeting approval. The meeting itself is null if its row is missing.
    /// </summary>
    private async Task<(MeetingItem Item, Meeting? Meeting)?> FindReleasedMeetingItemAsync(
        Guid appraisalId, Guid workflowInstanceId, CancellationToken cancellationToken)
    {
        var item = await _dbContext.MeetingItems
            .Where(mi => mi.AppraisalId == appraisalId
                         && mi.WorkflowInstanceId == workflowInstanceId
                         && mi.Kind == MeetingItemKind.Decision
                         && mi.ItemDecision == ItemDecision.Released)
            .OrderByDescending(mi => mi.AddedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (item is null) return null;

        var meeting = await _dbContext.Meetings
            .Include(m => m.Items)
            .FirstOrDefaultAsync(m => m.Id == item.MeetingId, cancellationToken);
        return (item, meeting);
    }

    /// <summary>
    /// Ends the meeting that released this appraisal once its LAST approval round concludes.
    ///
    /// Only acts on a meeting in <see cref="MeetingStatus.AwaitingVotes"/> (every Decision item
    /// released); a non-meeting approval finds no Released meeting item and is a no-op. The current
    /// item counts as concluded although its execution row is not flushed yet; every other Released
    /// Decision item is checked against the committed rows by <see cref="ApprovalRoundQuery"/>.
    ///
    /// The Meeting is mutated through the same DbContext as <see cref="RecordRouteBackOnMeetingAsync"/>;
    /// the engine's checkpoint SaveChanges flushes it, and DispatchDomainEventInterceptor publishes
    /// the <c>MeetingEndedDomainEvent</c> then (the handler releases queue items, acknowledges ack items).
    ///
    /// ponytail: two rounds concluding in parallel can each see the other as still open and leave the
    /// meeting in AwaitingVotes. Votes on one instance are serialized by wf-approval:{instanceId}, but
    /// not across instances. The secretary's manual End (EndMeeting) is the fallback; add a
    /// meeting-level lock here if it ever happens in practice.
    ///
    /// The try/catch below covers ONLY this method's own reads and the aggregate call. It does NOT
    /// protect the engine's later checkpoint SaveChanges, where the Meeting is flushed (RowVersion
    /// check) and the MeetingEnded handler runs (nested SaveChanges). If that save throws, the whole
    /// vote fails and the member simply votes again.
    /// </summary>
    private async Task EndMeetingIfLastRoundConcludedAsync(
        Guid appraisalId, Guid workflowInstanceId, string activityId, CancellationToken cancellationToken)
    {
        try
        {
            var found = await FindReleasedMeetingItemAsync(appraisalId, workflowInstanceId, cancellationToken);
            if (found is null) return;

            var (meetingItem, meeting) = found.Value;
            if (meeting is null || meeting.Status != MeetingStatus.AwaitingVotes) return;

            var concluded = await _dbContext.ConcludedByItemAsync(meeting.Id, cancellationToken);
            var anotherRoundIsOpen = meeting.Items.Any(i =>
                i.Kind == MeetingItemKind.Decision
                && i.ItemDecision == ItemDecision.Released
                && i.Id != meetingItem.Id
                && !concluded.ContainsKey(i.Id));
            if (anotherRoundIsOpen) return;

            meeting.EndAfterVoting(_dateTimeProvider.ApplicationNow);

            _logger.LogInformation(
                "ApprovalActivity {ActivityId}: last approval round on meeting {MeetingId} concluded (appraisal {AppraisalId}); meeting ended",
                activityId, meeting.Id, appraisalId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "ApprovalActivity {ActivityId}: failed to end the meeting after the last round concluded for appraisal " +
                "{AppraisalId}. The meeting stays AwaitingVotes; the secretary can end it manually.",
                activityId, appraisalId);
        }
    }

    protected override WorkflowActivityExecution CreateActivityExecution(ActivityContext context)
    {
        return WorkflowActivityExecution.Create(
            context.WorkflowInstance.Id,
            context.ActivityId,
            Name,
            ActivityType,
            null,
            context.Variables);
    }

    // -- Private helpers --

    /// <summary>
    /// Why a round with these members can never resolve, or null when it can. FixedCount (and a MinVotes
    /// condition) is the only vote count that can be out of reach (the proportional ones are taken of the members themselves), and the
    /// quorum number only matters in Quorum mode: WaitForAll resolves once everyone has voted.
    /// </summary>
    private static string? FindUnresolvableReason(ApprovalGroupInfo groupInfo, List<ApprovalMemberInfo> members)
    {
        if (members.Count == 0)
            return "no members left to vote";

        if (string.Equals(groupInfo.Majority.Type, nameof(MajorityType.FixedCount), StringComparison.OrdinalIgnoreCase)
            && groupInfo.Majority.Value > members.Count)
            return $"{groupInfo.Majority.Value} approve vote(s) required";

        if (!string.Equals(groupInfo.VotingMode, "WaitForAll", StringComparison.OrdinalIgnoreCase))
        {
            var requiredQuorum = GetRequiredQuorum(groupInfo.Quorum, members.Count);
            if (members.Count < requiredQuorum)
                return $"quorum requires {requiredQuorum} vote(s)";
        }

        var minVotes = groupInfo.Conditions
            .Where(c => c.ConditionType == "MinVotes")
            .Select(c => c.MinVotesRequired ?? 0)
            .DefaultIfEmpty(0)
            .Max();
        if (minVotes > members.Count)
            return $"{minVotes} approve vote(s) required";

        var missingRole = groupInfo.Conditions
            .Where(c => c.ConditionType == "RoleRequired" && !string.IsNullOrEmpty(c.RoleRequired))
            .Select(c => c.RoleRequired)
            .FirstOrDefault(role => !members.Any(m =>
                string.Equals(m.Role, role, StringComparison.OrdinalIgnoreCase)));
        return missingRole is null ? null : $"no remaining member holds the required role {missingRole}";
    }

    private static bool CheckApprovalConditions(
        List<ApprovalConditionInfo> conditions, List<ApprovalVote> votes, string targetVote)
    {
        if (conditions.Count == 0) return true;

        foreach (var condition in conditions)
        {
            switch (condition.ConditionType)
            {
                case "RoleRequired":
                    if (!string.IsNullOrEmpty(condition.RoleRequired))
                    {
                        var roleVoted = votes.Any(v =>
                            string.Equals(v.MemberRole, condition.RoleRequired, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(v.Vote, targetVote, StringComparison.OrdinalIgnoreCase));
                        if (!roleVoted) return false;
                    }
                    break;

                case "MinVotes":
                    if (condition.MinVotesRequired.HasValue)
                    {
                        var targetCount = votes.Count(v =>
                            string.Equals(v.Vote, targetVote, StringComparison.OrdinalIgnoreCase));
                        if (targetCount < condition.MinVotesRequired.Value) return false;
                    }
                    break;
            }
        }

        return true;
    }

    // Delegates to the shared domain rule (single source of truth) so the meeting release gate,
    // which pre-checks a roster against this same number, cannot drift from it.
    private static int GetRequiredQuorum(QuorumConfig config, int totalMembers)
        => QuorumRule.Required(config.Type, config.Value, totalMembers);

    // Majority is evaluated against the FULL committee (totalMembers), not the votes cast. The string
    // MajorityConfig.Type is the round-tripped MajorityType name, so parse it back to the enum and
    // delegate to the shared domain rule (single source of truth). totalVotes is retained for
    // signature symmetry but is no longer the denominator; an unknown type yields false.
    private static bool CheckMajority(MajorityConfig config, int targetCount, int totalVotes, int totalMembers)
    {
        return Enum.TryParse<MajorityType>(config.Type, ignoreCase: true, out var majorityType)
            && MajorityRule.IsMet(majorityType, targetCount, totalMembers, config.Value);
    }

    private static Dictionary<string, object> BuildOutputData(
        string normalizedId, string? decision, int approveCount, int rejectCount,
        int routeBackCount, int totalVotes, int totalMembers,
        string? committeeName, string? committeeCode)
    {
        var output = new Dictionary<string, object>
        {
            [$"{normalizedId}_votesApprove"] = approveCount,
            [$"{normalizedId}_votesReject"] = rejectCount,
            [$"{normalizedId}_votesRouteBack"] = routeBackCount,
            [$"{normalizedId}_totalVotes"] = totalVotes,
            [$"{normalizedId}_totalMembers"] = totalMembers,
            [$"{normalizedId}_committeeName"] = committeeName ?? "",
            [$"{normalizedId}_committeeCode"] = committeeCode ?? ""
        };

        if (decision is not null)
        {
            output[$"{normalizedId}_decision"] = decision;
        }

        return output;
    }

    private static Guid? ResolveAppraisalId(Dictionary<string, object>? variables)
    {
        if (variables is null || !variables.TryGetValue("appraisalId", out var raw))
            return null;

        return raw switch
        {
            Guid g => g,
            string s when Guid.TryParse(s, out var parsed) => parsed,
            JsonElement je when je.ValueKind == JsonValueKind.String
                                && Guid.TryParse(je.GetString(), out var jp) => jp,
            _ => null
        };
    }

    // Deserialization target for meetingMemberOverrides passed from MeetingActivity.
    // internal (not private) so System.Text.Json reflection can construct instances during variable rehydration.
    internal record MeetingMemberOverride(string UserId, string Role);
}
