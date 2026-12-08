using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using Shared.Exceptions;
using Workflow.Meetings.Domain;
using Workflow.Meetings.ReadModels;
using Workflow.Workflow.Activities.Approval;
using Workflow.Workflow.Models;
using Flow = Workflow.Tests.Meetings.MeetingRouteBackReturnFlowTests.Flow;

namespace Workflow.Tests.Meetings;

/// <summary>
/// The verifier's approval-tier pick and the admin's route back from the meeting queue, driven through the
/// REAL WorkflowEngine over the REAL appraisal-workflow.json (see <see cref="MeetingRouteBackReturnFlowTests"/>
/// for what is substituted). Value tiers: <= 9,999,999.99 SUB_COMMITTEE, <= 30M COMMITTEE, above that
/// COMMITTEE_WITH_MEETING.
/// </summary>
public class ApprovalTierOverrideFlowTests
{
    private const decimal SubTierValue = 5_000_000m;
    private const decimal CommitteeTierValue = 25_000_000m;
    private const decimal MeetingTierValue = 35_000_000m;

    private static Dictionary<string, object> Pick(int tier, string? reason = "needs the full committee") =>
        reason is null
            ? new() { ["approvalTier"] = tier }
            : new() { ["approvalTier"] = tier, ["approvalTierReason"] = reason };

    private static ApprovalTierOverride? OverrideOf(WorkflowInstance instance) =>
        ApprovalTierRule.ReadOverride(instance.Variables);

    // ---- A. verifier override ------------------------------------------------------------------

    [Fact]
    public async Task Tier3AboveCriterion_GoesToMeeting_StampsTheQueueRow_AndApprovesUnderTheMeetingCommittee()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(Pick(3));

        instance.CurrentActivityId.Should().Be("pending-meeting", "25M alone would go straight to COMMITTEE");
        var row = (await flow.LoadQueueRowsAsync()).Should().ContainSingle().Which;
        row.Status.Should().Be(MeetingQueueItemStatus.Queued);
        row.CriterionTier.Should().Be(ApprovalTier.Committee);
        row.OverrideReason.Should().Be("needs the full committee");
        row.OverriddenBy.Should().Be("verifier");
        row.OverriddenAt.Should().NotBeNull();

        await flow.CutOffAndInviteAsync();
        await flow.ReleaseAsync();

        var afterRelease = await flow.LoadInstanceAsync();
        flow.AssertApprovalRoundRunsUnderTheMeeting(afterRelease);
        OverrideOf(afterRelease).Should().BeNull("the approval round consumes the pick");
    }

    [Fact]
    public async Task Tier2AboveCriterion1_ApprovesUnderCommitteeMembers_AndStampsThatCommittee()
    {
        using var flow = new Flow();
        await flow.SeedAsync(SubTierValue);
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(Pick(2));

        instance.CurrentActivityId.Should().Be("pending-approval");
        var assigned = flow.LastApprovalAssignment();
        assigned.CommitteeCode.Should().Be("COMMITTEE");
        assigned.Members.Select(m => m.Username).Should().BeEquivalentTo("c-1", "c-2");
        // The committee actually used is what the acknowledgement-queue mapping reads.
        instance.Variables["pending_approval_committeeCode"].ToString().Should().Be("COMMITTEE");
        OverrideOf(instance).Should().BeNull("consumed by the round it governed");
    }

    private static JsonElement HandedToTheTask(WorkflowInstance instance) =>
        JsonDocument.Parse(instance.Variables["test_resumeInput"].ToString()!).RootElement;

    [Fact]
    public async Task Tier3Pick_IsRecordedOnTheExecutionInput_AndAppendedToTheUsersComment()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();

        var input = Pick(3, "needs the full committee");
        input["comments"] = "looks fine to me";
        // A client cannot forge the server-owned keys.
        input["approvalOverriddenBy"] = "someone-else";
        var instance = await flow.CompleteVerificationAsync(input);

        var handed = HandedToTheTask(instance);
        handed.GetProperty("approvalTier").GetInt32().Should().Be(3);
        handed.GetProperty("approvalCriterionTier").GetInt32().Should().Be(2);
        handed.GetProperty("approvalTierReason").GetString().Should().Be("needs the full committee");
        handed.GetProperty("approvalOverriddenBy").GetString().Should().Be("verifier");
        handed.GetProperty("approvalOverriddenAt").GetDateTime().Should().NotBe(default);
        handed.GetProperty("comments").GetString().Should()
            .Be("looks fine to me\nApproval tier 3 (criterion 2): needs the full committee");
    }

    [Fact]
    public async Task Tier2Pick_WithNoComment_RemarkIsJustTheTierLine()
    {
        using var flow = new Flow();
        await flow.SeedAsync(SubTierValue);
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(Pick(2, "complex collateral"));

        var handed = HandedToTheTask(instance);
        handed.GetProperty("approvalTier").GetInt32().Should().Be(2);
        handed.GetProperty("approvalCriterionTier").GetInt32().Should().Be(1);
        handed.GetProperty("comments").GetString().Should().Be("Approval tier 2 (criterion 1): complex collateral");
    }

    [Fact]
    public async Task PickEqualToCriterion_AddsNothingToTheExecutionInputOrRemark()
    {
        using var flow = new Flow();
        await flow.SeedAsync(SubTierValue);
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(
            new Dictionary<string, object> { ["approvalTier"] = 1, ["comments"] = "ok" });

        var handed = HandedToTheTask(instance);
        handed.TryGetProperty("approvalTier", out _).Should().BeFalse();
        handed.TryGetProperty("approvalOverriddenBy", out _).Should().BeFalse();
        handed.GetProperty("comments").GetString().Should().Be("ok");
    }

    [Fact]
    public async Task PickEqualToCriterion_ChangesNothing_AndNeedsNoReason()
    {
        using var flow = new Flow();
        await flow.SeedAsync(SubTierValue);
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(Pick(1, reason: null));

        instance.CurrentActivityId.Should().Be("pending-approval");
        flow.LastApprovalAssignment().CommitteeCode.Should().Be("SUB_COMMITTEE");
        OverrideOf(instance).Should().BeNull();
    }

    [Fact]
    public async Task PickAsJsonElements_AsTheApiDeliversThem_IsAccepted()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();

        var input = new Dictionary<string, object>
        {
            ["approvalTier"] = JsonDocument.Parse("3").RootElement,
            ["approvalTierReason"] = JsonDocument.Parse("\"because\"").RootElement
        };
        var instance = await flow.CompleteVerificationAsync(input);

        instance.CurrentActivityId.Should().Be("pending-meeting");
    }

    [Fact]
    public async Task PickBelowCriterion_IsRejected_AndTheInstanceIsUntouched()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        await flow.ParkAtVerificationAsync();

        var act = () => flow.CompleteVerificationAsync(Pick(2));

        (await act.Should().ThrowAsync<BadRequestException>()).Which.Code.Should().Be("APPROVAL_TIER_BELOW_CRITERION");
        var instance = await flow.LoadInstanceAsync();
        instance.CurrentActivityId.Should().Be("int-appraisal-verification");
        instance.Status.Should().Be(WorkflowStatus.Suspended, "a rejected input must not fail the instance");
        OverrideOf(instance).Should().BeNull();
    }

    [Fact]
    public async Task PickAboveCriterion_WithoutReason_IsRejected()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();

        var act = () => flow.CompleteVerificationAsync(Pick(3, reason: "  "));

        (await act.Should().ThrowAsync<BadRequestException>()).Which.Code.Should().Be("APPROVAL_TIER_REASON_REQUIRED");
    }

    [Fact]
    public async Task RouteBackAtVerification_IgnoresThePick_AndClearsAnythingStale()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();

        // Route back is never validated against the criterion (this pick would be rejected on Proceed).
        var instance = await flow.CompleteVerificationAsync(Pick(1), decision: "R");

        instance.CurrentActivityId.Should().Be("int-appraisal-check");
        OverrideOf(instance).Should().BeNull();
    }

    [Fact]
    public async Task PickSentAtAnotherActivity_IsNeverStored()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.RunFromExecutionAsync();

        // Real callers always send the execution decision (the FE submit needs one); P moves on to the check.
        var instance = await flow.CompleteAsync(
            "int-appraisal-execution", new Dictionary<string, object>(Pick(3)) { ["decisionTaken"] = "P" });

        OverrideOf(instance).Should().BeNull();
        instance.Variables.Keys.Should().NotContain(["approvalTier", "approvalTierReason"]);
    }

    [Fact]
    public async Task NewVerificationPass_WithoutAPick_ClearsTheEarlierOne()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();
        (await flow.CompleteVerificationAsync(Pick(3))).CurrentActivityId.Should().Be("pending-meeting");
        OverrideOf(await flow.LoadInstanceAsync()).Should().NotBeNull();

        // Admin sends it back, rework, verifier proceeds again — this time with no pick.
        await flow.RouteBackFromQueueAsync();
        await flow.ParkAtVerificationAsync(CommitteeTierValue);
        var instance = await flow.CompleteVerificationAsync([]);

        OverrideOf(instance).Should().BeNull();
        instance.CurrentActivityId.Should().Be("pending-approval", "the stale tier-3 pick must not steer this pass");
        flow.LastApprovalAssignment().CommitteeCode.Should().Be("COMMITTEE");
    }

    [Fact]
    public async Task AnOpenItemOnAMeeting_Wins_SoThePickDoesNotQueueANewRow()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");
        await flow.CutOffAndInviteAsync();
        await flow.SecretaryRoutesBackAsync();

        // Reworked down to 25M; the verifier also picks the meeting tier.
        await flow.ParkAtVerificationAsync(CommitteeTierValue);
        var instance = await flow.CompleteVerificationAsync(Pick(3));

        instance.CurrentActivityId.Should().Be("pending-meeting");
        (await flow.LoadItemAsync()).ItemDecision.Should().Be(ItemDecision.Pending, "re-entered the same meeting item");
        var row = (await flow.LoadQueueRowsAsync()).Should().ContainSingle("no second queue row").Which;
        row.CriterionTier.Should().BeNull("the existing item governs, the pick is not stamped");
    }

    [Fact]
    public async Task Criterion_ReportsTheTierAndTheValueItCameFrom()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);

        var criterion = await flow.GetCriterionAsync();

        criterion.CriterionTier.Should().Be(ApprovalTier.Committee);
        criterion.AppraisalValue.Should().Be(CommitteeTierValue);
    }

    // ---- review fixes ----------------------------------------------------------------------------

    [Fact]
    public async Task Tier3Pick_WithNoMeetingCommittee_IsNeverApprovedWithoutAMeeting()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);

        var instance = await flow.RunApprovalWithPickAsync(
            new ApprovalTierOverride(3, 2, "r", "verifier", DateTime.Now, "pending-approval"));

        flow.LastApprovalAssignment().CommitteeCode.Should().Be("COMMITTEE", "falls back to the value-based committee");
        OverrideOf(instance).Should().BeNull("still consumed");
    }

    [Fact]
    public async Task PickForAnotherApprovalActivity_IsIgnoredAndNotConsumed()
    {
        using var flow = new Flow();
        await flow.SeedAsync(SubTierValue);

        var instance = await flow.RunApprovalWithPickAsync(
            new ApprovalTierOverride(2, 1, "r", "verifier", DateTime.Now, "some-other-approval"));

        flow.LastApprovalAssignment().CommitteeCode.Should().Be("SUB_COMMITTEE");
        OverrideOf(instance).Should().NotBeNull("only the approval it was computed for consumes it");
    }

    [Fact]
    public async Task PickWithNoCriterion_IsRejected_NotSilentlyDropped()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue, schema => schema["activities"]!.AsArray()
            .Single(a => a!["id"]!.GetValue<string>() == "pending-approval")!["properties"]!.AsObject()
            .Remove("memberSource"));
        await flow.ParkAtVerificationAsync();

        var act = () => flow.CompleteVerificationAsync(Pick(3));

        (await act.Should().ThrowAsync<BadRequestException>()).Which.Code.Should().Be("APPROVAL_TIER_UNAVAILABLE");
    }

    [Fact]
    public async Task PickBeforeTheValueIsRecorded_IsRejectedAsValueMissing()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue, omitAppraisalValue: true);
        await flow.ParkAtVerificationAsync();

        var act = () => flow.CompleteVerificationAsync(Pick(3));

        (await act.Should().ThrowAsync<BadRequestException>()).Which.Code.Should().Be("APPROVAL_TIER_VALUE_MISSING");
    }

    private static Action<JsonNode> WithoutTransition(string id) => schema =>
    {
        var transitions = schema["transitions"]!.AsArray();
        transitions.Remove(transitions.Single(t => t!["id"]!.GetValue<string>() == id));
    };

    [Fact]
    public async Task Tier3Pick_WhenNoStepLeadsToBothTheApprovalAndAMeeting_IsRejected()
    {
        // The meeting still feeds the approval (meeting-to-approval) but the tier switch can no longer
        // reach it, so the redirect could not honour the pick: refuse it instead of silently dropping it.
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue, WithoutTransition("approval-switch-via-meeting"));
        await flow.ParkAtVerificationAsync();

        var act = () => flow.CompleteVerificationAsync(Pick(3));

        (await act.Should().ThrowAsync<BadRequestException>()).Which.Code.Should().Be("APPROVAL_TIER_MEETING_UNAVAILABLE");
    }

    [Fact]
    public async Task Tier3Pick_IsAccepted_WheneverTheStepCanReachBothEvenIfTheMeetingDoesNotFeedTheApproval()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue, WithoutTransition("meeting-to-approval"));
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(Pick(3));

        instance.CurrentActivityId.Should().Be("pending-meeting");
    }

    [Fact]
    public async Task MixedCasePickKeys_AreReadTheSameWayTheyAreStripped()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(
            new Dictionary<string, object> { ["ApprovalTier"] = 3, ["APPROVALTIERREASON"] = "why" });

        instance.CurrentActivityId.Should().Be("pending-meeting");
        OverrideOf(instance)!.Reason.Should().Be("why");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankTier_IsTheSameAsNone(string blank)
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();

        var instance = await flow.CompleteVerificationAsync(
            new Dictionary<string, object> { ["approvalTier"] = blank, ["approvalTierReason"] = "x" });

        instance.CurrentActivityId.Should().Be("pending-approval");
        OverrideOf(instance).Should().BeNull();
    }

    [Fact]
    public async Task APassWithoutAPick_BlanksThePrefixedOutputKeysAnEarlierPassLeft()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();
        await flow.CompleteVerificationAsync(Pick(3));
        // (stand-in for TaskActivity's prefixed output of that pass)
        await flow.SetVariableAsync("int_appraisal_verification_approvalTier", 3);

        await flow.RouteBackFromQueueAsync();
        await flow.ParkAtVerificationAsync(CommitteeTierValue);
        var instance = await flow.CompleteVerificationAsync([]);

        foreach (var key in ApprovalTierRule.ReservedInputKeys)
            instance.Variables[$"int_appraisal_verification_{key}"].ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task CompletedEvent_CarriesTheStagedInput_NotTheRawClientInput()
    {
        using var flow = new Flow();
        await flow.SeedAsync(SubTierValue);
        await flow.ParkAtVerificationAsync();

        var input = Pick(2, "complex collateral");
        input["approvalOverriddenBy"] = "someone-else";
        await flow.CompleteVerificationAsync(input);

        // WorkflowService forwards the engine's staged copy to PublishActivityCompletedAsync;
        // the caller's own dictionary is left as the client sent it.
        flow.LastStagedInput!["approvalOverriddenBy"].Should().Be("verifier");
        flow.LastStagedInput["comments"].ToString().Should().Contain("Approval tier 2 (criterion 1)");
        input["approvalOverriddenBy"].Should().Be("someone-else");
        input.Should().NotContainKey("comments");
    }

    [Fact]
    public async Task StagingTheSameOriginalInputTwice_StillYieldsOneTierLine()
    {
        // An execution-strategy retry re-runs the engine on the very same input dictionary.
        var input = Pick(3, "needs the full committee");
        input["comments"] = "ok";
        var staged = new List<string>();
        for (var run = 0; run < 2; run++)
        {
            using var flow = new Flow();
            await flow.SeedAsync(CommitteeTierValue);
            await flow.ParkAtVerificationAsync();
            await flow.CompleteVerificationAsync(input);
            staged.Add(flow.LastStagedInput!["comments"].ToString()!);
        }

        staged[1].Should().Be(staged[0]);
        staged[1].Split('\n').Count(l => l.StartsWith("Approval tier")).Should().Be(1);
    }

    [Fact]
    public async Task Criterion_NamesTheFieldItWasComputedFrom()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);

        (await flow.GetCriterionAsync()).ValueField.Should().Be("appraisalValue");
    }

    [Fact]
    public async Task ServerOwnedKeys_AreStrippedAtEveryActivity_InAnyCasing()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.RunFromExecutionAsync();

        var instance = await flow.CompleteAsync("int-appraisal-execution", new Dictionary<string, object>
        {
            ["approvalTierOverride"] = JsonDocument.Parse(
                """{"tier":3,"criterionTier":2,"reason":"x","by":"me","at":"2026-01-01T00:00:00","approvalActivityId":"pending-approval"}""")
                .RootElement.Clone(),
            ["ApprovalTier"] = 3,
            ["APPROVALTIERREASON"] = "x",
            ["APPROVALOVERRIDDENBY"] = "someone-else",
            ["decisionTaken"] = "P"
        });

        var handed = HandedToTheTask(instance);
        handed.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("decisionTaken", "completedBy");
        OverrideOf(instance).Should().BeNull();
    }

    [Fact]
    public async Task ValueRisingAfterVerification_LeavesThePickAtOrBelowTheCriterion_SoItIsIgnored()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue); // criterion is now 3, the pick below was valid at 5M

        var instance = await flow.RunApprovalWithPickAsync(
            new ApprovalTierOverride(2, 1, "r", "verifier", DateTime.Now, "pending-approval"));

        flow.LastApprovalAssignment().CommitteeCode.Should().Be("COMMITTEE_WITH_MEETING", "the value-based committee");
        OverrideOf(instance).Should().BeNull("still consumed");
    }

    // ---- B. route back from the queue ----------------------------------------------------------

    [Fact]
    public async Task QueueRouteBack_WhileQueued_ResumesTheWorkflow_AndDropsTheRow()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");

        await flow.RouteBackFromQueueAsync("valuation needs rework");

        var instance = await flow.LoadInstanceAsync();
        instance.CurrentActivityId.Should().Be("int-appraisal-execution");
        instance.Variables["meetingOutcome"].ToString().Should().Be(MeetingOutcomes.RouteBack);
        instance.Variables["pending_meeting_routeBackReason"].ToString().Should().Be("valuation needs rework");
        instance.Variables["pending_meeting_completedBy"].ToString().Should().Be("admin");
        (await flow.LoadQueueRowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task QueueRouteBack_OnANewMeeting_TakesTheItemOffIt_SoReworkIsNotSentBackThere()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");
        await flow.CutOffAsync();
        (await flow.LoadMeetingWithItemsAsync()).Items.Should().ContainSingle();

        await flow.RouteBackFromQueueAsync();

        (await flow.LoadMeetingWithItemsAsync()).Items.Should().BeEmpty();
        (await flow.LoadQueueRowsAsync()).Should().BeEmpty();
        (await flow.LoadInstanceAsync()).CurrentActivityId.Should().Be("int-appraisal-execution");

        // Reworked to 25M it goes where the value says, not back to that meeting.
        var afterRework = await flow.RunFromSwitchAsync(CommitteeTierValue);
        afterRework.CurrentActivityId.Should().Be("pending-approval");
    }

    [Fact]
    public async Task QueueRouteBack_OnceTheInvitationWentOut_IsRefused()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");
        await flow.CutOffAndInviteAsync();

        var act = () => flow.RouteBackFromQueueAsync();

        (await act.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("ROUTEBACK_MEETING_INVITED");
        (await flow.LoadInstanceAsync()).CurrentActivityId.Should().Be("pending-meeting");
        (await flow.LoadMeetingWithItemsAsync()).Items.Should().ContainSingle();
    }

    [Fact]
    public async Task QueueRouteBack_ForAStaleRow_IsRefusedWith409_NotA500()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");
        await flow.CancelInstanceAsync();

        var act = () => flow.RouteBackFromQueueAsync();

        (await act.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("ROUTEBACK_NOT_AT_MEETING");
        (await flow.LoadQueueRowsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task QueueRouteBack_WhenTheInstanceIsNotSuspended_IsRefused()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");
        await flow.SetStatusAsync(WorkflowStatus.Running);

        var act = () => flow.RouteBackFromQueueAsync();

        (await act.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("ROUTEBACK_NOT_AT_MEETING");
    }

    [Fact]
    public async Task QueueRouteBack_OnANewMeetingThatHasStarted_IsRefusedUpFront()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");
        await flow.CutOffAsync();
        await flow.StartMeetingInThePastAsync();

        var act = () => flow.RouteBackFromQueueAsync();

        (await act.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("ROUTEBACK_MEETING_IN_PROGRESS");
        (await flow.LoadMeetingWithItemsAsync()).Items.Should().ContainSingle();
    }

    [Fact]
    public async Task QueueRouteBack_ByAnyoneButAnAdmin_IsForbidden()
    {
        using var flow = new Flow();
        await flow.SeedAsync(MeetingTierValue);
        (await flow.RunFromSwitchAsync()).CurrentActivityId.Should().Be("pending-meeting");
        flow.CurrentUser.IsInRole("IntAdmin").Returns(false);

        var act = () => flow.RouteBackFromQueueAsync();

        await act.Should().ThrowAsync<ForbiddenException>();
        (await flow.LoadQueueRowsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task ComingBackAfterAQueueRouteBack_QueuesANewRow_NotTheOldOne()
    {
        using var flow = new Flow();
        await flow.SeedAsync(CommitteeTierValue);
        await flow.ParkAtVerificationAsync();
        await flow.CompleteVerificationAsync(Pick(3));
        var first = (await flow.LoadQueueRowsAsync()).Should().ContainSingle().Which;

        await flow.RouteBackFromQueueAsync();
        await flow.ParkAtVerificationAsync(CommitteeTierValue);
        await flow.CompleteVerificationAsync(Pick(3, "second look"));

        var second = (await flow.LoadQueueRowsAsync()).Should().ContainSingle().Which;
        second.Id.Should().NotBe(first.Id);
        second.OverrideReason.Should().Be("second look");
        second.EnqueuedAt.Should().BeOnOrAfter(first.EnqueuedAt);
    }
}
