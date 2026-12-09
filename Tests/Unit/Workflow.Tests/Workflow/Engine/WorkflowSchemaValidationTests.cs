using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shared.Time;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Activities.Factories;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Infrastructure.Seed;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Xunit;

namespace Workflow.Tests.Workflow.Engine;

/// <summary>
/// Graph-level rules of <see cref="WorkflowEngine.ValidateWorkflowDefinitionAsync"/>: start/end,
/// reachability, decision coverage per activity type, condition parsing — and the production
/// appraisal workflow run through the same validator so its current gaps are on record.
/// </summary>
public class WorkflowSchemaValidationTests
{
    private readonly WorkflowEngine _engine;

    public WorkflowSchemaValidationTests()
    {
        var activity = Substitute.For<IWorkflowActivity>();
        activity.ValidateAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ValidationResult.Success());
        var factory = Substitute.For<IWorkflowActivityFactory>();
        factory.CreateActivity(Arg.Any<string>()).Returns(activity);

        _engine = new WorkflowEngine(
            factory,
            Substitute.For<IFlowControlManager>(),
            Substitute.For<IWorkflowLifecycleManager>(),
            Substitute.For<IWorkflowPersistenceService>(),
            Substitute.For<IWorkflowStateManager>(),
            Substitute.For<IWorkflowDefinitionVersionRepository>(),
            Substitute.For<IDateTimeProvider>(),
            [],
            [],
            Substitute.For<ILogger<WorkflowEngine>>());
    }

    // ── Graph shape ────────────────────────────────────────────────────────

    [Fact]
    public async Task MinimalStartTaskEnd_IsValid()
    {
        var result = await _engine.ValidateWorkflowDefinitionAsync(StartTaskEnd());

        result.IsValid.Should().BeTrue(Describe(result));
    }

    [Fact]
    public async Task NoStartActivity_IsReported()
    {
        var schema = StartTaskEnd();
        schema.Activities.RemoveAll(a => a.Id == "start");
        schema.Transitions.RemoveAll(t => t.From == "start");

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.NoStartActivity);
    }

    [Fact]
    public async Task TwoStartActivities_IsReported()
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "start2", Type = ActivityTypes.StartActivity, IsStartActivity = true });
        schema.Transitions.Add(Normal("s2", "start2", "task"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.MultipleStartActivities);
    }

    [Fact]
    public async Task NoEndActivity_IsReported()
    {
        var schema = StartTaskEnd();
        schema.Activities.RemoveAll(a => a.Id == "end");
        schema.Transitions.RemoveAll(t => t.To == "end");

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.NoEndActivity);
    }

    [Fact]
    public async Task ActivityNotReachableFromStart_IsReported()
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "island", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Normal("island-end", "island", "end"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e =>
            e.Code == WorkflowValidationCodes.UnreachableActivity && e.ActivityId == "island");
    }

    // ── Decision coverage ──────────────────────────────────────────────────

    /// <summary>
    /// With decisionConditions present, TaskActivity.EvaluateDecisionConditions emits a matching KEY or
    /// "unknown" — never the raw action value — so only the keys form the vocabulary.
    /// </summary>
    [Fact]
    public async Task TaskActivity_DecisionConditionKeyWithoutEdge_IsReported()
    {
        var schema = StartTaskEnd();
        var task = schema.Activities.Single(a => a.Id == "task");
        task.Properties["decisionConditions"] = new Dictionary<string, string>
        {
            ["proceed"] = "task_decisionTaken == 'P'",
            ["reject"] = "task_decisionTaken == 'C'"
        };
        task.Properties["actions"] = new List<object>
        {
            new Dictionary<string, object> { ["value"] = "P" },
            new Dictionary<string, object> { ["value"] = "C" },
            new Dictionary<string, object> { ["value"] = "X" } // no decisionCondition → emitted raw
        };
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(Conditional("task-proceed", "task", "end", "decision == 'proceed'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        var uncovered = result.Errors.Where(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition).ToList();
        uncovered.Should().ContainSingle().Which.ActivityId.Should().Be("task");
        uncovered.Single().Message.Should().Contain("'reject'");
        uncovered.Select(e => e.Message).Should().NotContain(m => m.Contains("'X'"),
            "a raw action value is never emitted once decisionConditions exist");
    }

    [Fact]
    public async Task TaskActivity_WithoutDecisionConditions_RawActionValuesAreTheVocabulary()
    {
        var schema = StartTaskEnd();
        var task = schema.Activities.Single(a => a.Id == "task");
        task.Properties["actions"] = new List<object>
        {
            new Dictionary<string, object> { ["value"] = "P" },
            new Dictionary<string, object> { ["value"] = "C" }
        };
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(Conditional("task-p", "task", "end", "decision == 'P'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Where(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition)
            .Should().ContainSingle().Which.Message.Should().Contain("'C'");
    }

    /// <summary>voteMovements keys are votes with a direction, not decisions the round can resolve to.</summary>
    [Fact]
    public async Task ApprovalActivity_VoteMovementsKeysAreNotRequiredOutcomes()
    {
        var schema = StartTaskEnd();
        var approval = schema.Activities.Single(a => a.Id == "task");
        approval.Type = ActivityTypes.ApprovalActivity;
        approval.Properties["voteMovements"] = new Dictionary<string, string>
        {
            ["approve"] = "F", ["reject"] = "F", ["route_back"] = "B"
        };
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(Conditional("ok", "task", "end", "decision == 'approve'"));
        schema.Transitions.Add(Conditional("back", "task", "start", "decision == 'route_back'"));
        schema.Transitions.Add(Conditional("recall", "task", "start", "decision == 'recall_to_meeting'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition,
            Describe(result));
    }

    [Fact]
    public async Task NormalFallbackTransition_CoversEveryDecision()
    {
        var schema = StartTaskEnd();
        var task = schema.Activities.Single(a => a.Id == "task");
        task.Properties["decisionConditions"] = new Dictionary<string, string> { ["proceed"] = "x == 1", ["reject"] = "x == 2" };
        // StartTaskEnd already has a Normal task → end edge.

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition);
    }

    /// <summary>
    /// ApprovalActivity resolves a round to majority.targetVote (default "approve"), "route_back",
    /// "recall_to_meeting" or a decisionConditions key — never to a raw vote such as "reject".
    /// </summary>
    [Fact]
    public async Task ApprovalActivity_RouteBackWithoutEdge_IsReported_ButRecallAndRawVotesAreNot()
    {
        var schema = ApprovalSchema(voteOptions: new List<object> { "approve", "reject", "route_back" });
        schema.Transitions.Add(Conditional("ok", "task", "end", "decision == 'approve'"));
        // no edge for route_back, none for recall_to_meeting, none for the raw 'reject' vote

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        var uncovered = result.Errors.Where(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition).ToList();
        uncovered.Should().ContainSingle().Which.Message.Should().Contain("'route_back'");
    }

    [Fact]
    public async Task ApprovalActivity_MissingRecallEdge_IsNotAnError()
    {
        var schema = ApprovalSchema(voteOptions: null);
        schema.Transitions.Add(Conditional("ok", "task", "end", "decision == 'approve'"));
        schema.Transitions.Add(Conditional("back", "task", "start", "decision == 'route_back' && x == 1"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition);
    }

    [Fact]
    public async Task ApprovalActivity_WithoutRouteBackInVoteOptions_DoesNotNeedARouteBackEdge()
    {
        var schema = ApprovalSchema(voteOptions: new List<object> { "approve", "reject" });
        schema.Transitions.Add(Conditional("ok", "task", "end", "decision == 'approve'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition);
    }

    [Theory]
    [InlineData("decision=='approve'")]
    [InlineData("decision  ==  \"approve\"")]
    [InlineData("'approve' == decision")]
    [InlineData("\"approve\"==decision")]
    public async Task DecisionCoverage_RecognisesAnyWhitespaceAndOperandOrder(string approveCondition)
    {
        var schema = ApprovalSchema(voteOptions: new List<object> { "approve", "route_back" });
        schema.Transitions.Add(Conditional("ok", "task", "end", approveCondition));
        schema.Transitions.Add(Conditional("back", "task", "start", "'route_back'==decision"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition,
            "the edge exists; only its spelling differs");
    }

    [Theory]
    [InlineData("ROUTE_BACK", false)] // the runtime vote check is case-insensitive, so this IS a route_back vote option
    [InlineData("approve", true)]
    public async Task ApprovalActivity_VoteOptionsAreComparedCaseInsensitively(string option, bool routeBackExpectedToBeFree)
    {
        var schema = ApprovalSchema(voteOptions: new List<object> { "approve", option });
        schema.Transitions.Add(Conditional("ok", "task", "end", "decision == 'approve'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Any(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition && e.Message.Contains("'route_back'"))
            .Should().Be(!routeBackExpectedToBeFree);
    }

    [Fact]
    public async Task ApprovalActivity_EmptyVoteOptions_FallBackToTheDefaultList()
    {
        var schema = ApprovalSchema(voteOptions: new List<object>());
        schema.Transitions.Add(Conditional("ok", "task", "end", "decision == 'approve'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition && e.Message.Contains("'route_back'"));
    }

    [Theory]
    [InlineData("any")]
    [InlineData("first")]
    [InlineData("majority")]
    public async Task Join_WithAJoinTypeOtherThanAll_IsReported(string joinType)
    {
        var schema = System.Text.Json.JsonSerializer.Deserialize<WorkflowSchema>(
            $$"""
            { "id": "wf", "name": "wf", "category": "c",
              "activities": [
                { "id": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
                { "id": "fork", "type": "ForkActivity", "properties": { "branches": [ { "id": "a", "name": "A" } ] } },
                { "id": "t", "type": "TaskActivity", "properties": {} },
                { "id": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "{{joinType}}" } },
                { "id": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} } ],
              "transitions": [
                { "id": "1", "from": "start", "to": "fork", "type": "Normal", "properties": {} },
                { "id": "2", "from": "fork", "to": "t", "type": "Normal", "properties": { "branchId": "a" } },
                { "id": "3", "from": "t", "to": "join", "type": "Normal", "properties": {} },
                { "id": "4", "from": "join", "to": "end", "type": "Normal", "properties": {} } ] }
            """, global::Workflow.Workflow.Infrastructure.Seed.WorkflowDefinitionSeedHelper.EngineJsonOptions)!;

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.JoinTypeNotSupported && e.ActivityId == "join")
            .Which.Message.Should().Contain("only 'all' is supported");
    }

    private static WorkflowSchema ApprovalSchema(List<object>? voteOptions)
    {
        var schema = StartTaskEnd();
        var approval = schema.Activities.Single(a => a.Id == "task");
        approval.Type = ActivityTypes.ApprovalActivity;
        if (voteOptions is not null) approval.Properties["voteOptions"] = voteOptions;
        schema.Transitions.RemoveAll(t => t.From == "task");
        return schema;
    }

    [Fact]
    public async Task ApprovalActivity_CustomTargetVote_IsRequiredInsteadOfApprove()
    {
        var schema = StartTaskEnd();
        var approval = schema.Activities.Single(a => a.Id == "task");
        approval.Type = ActivityTypes.ApprovalActivity;
        approval.Properties["majority"] = new Dictionary<string, object> { ["targetVote"] = "endorse" };
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(Conditional("ok", "task", "end", "decision == 'approve'"));
        schema.Transitions.Add(Conditional("back", "task", "start", "decision == 'route_back'"));
        schema.Transitions.Add(Conditional("recall", "task", "start", "decision == 'recall_to_meeting'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Where(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition)
            .Should().ContainSingle().Which.Message.Should().Contain("'endorse'");
    }

    [Fact]
    public async Task NonEndActivityWithoutOutgoingTransition_IsReportedAsDeadEnd()
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "orphan-task", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Normal("to-orphan", "task", "orphan-task"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e =>
            e.Code == WorkflowValidationCodes.DeadEndActivity && e.ActivityId == "orphan-task");
    }

    /// <summary>
    /// The runtime treats the LAST activity of a branch (no outgoing edge) as the branch terminal, not
    /// only the activity the fork hands the branch to.
    /// </summary>
    [Fact]
    public async Task ForkBranch_LastActivityWithoutEdge_IsNotADeadEnd_ButJoinStillIs()
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "fork", Type = ActivityTypes.ForkActivity });
        schema.Activities.Add(new ActivityDefinition { Id = "a", Type = ActivityTypes.TaskActivity });
        schema.Activities.Add(new ActivityDefinition { Id = "b", Type = ActivityTypes.TaskActivity });
        schema.Activities.Add(new ActivityDefinition { Id = "join", Type = ActivityTypes.JoinActivity });
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(Normal("task-fork", "task", "fork"));
        var toBranch = Normal("fork-a", "fork", "a");
        toBranch.Properties["branchId"] = "branch_a";
        schema.Transitions.Add(toBranch);
        schema.Transitions.Add(Normal("a-b", "a", "b")); // b has no outgoing edge = branch terminal
        schema.Transitions.Add(Normal("fork-join", "fork", "join")); // keeps join reachable; join has no edge

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DeadEndActivity && e.ActivityId == "b",
            Describe(result));
        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.DeadEndActivity && e.ActivityId == "join",
            "a Join is where branches end, so it is subject to the normal rule");
    }

    [Fact]
    public async Task ForkBranchTerminal_IsNotADeadEnd()
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "branch-a", Type = ActivityTypes.TaskActivity });
        var toBranch = Normal("fork-a", "task", "branch-a");
        toBranch.Properties["branchId"] = "a";
        schema.Transitions.Add(toBranch);

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DeadEndActivity);
    }

    /// <summary>
    /// A condition that merely mentions a variable ending in "decisionTaken" is not routing on the
    /// decision; the coverage rule must not kick in for it.
    /// </summary>
    [Fact]
    public async Task EdgesTestingAPrefixedDecisionTakenVariable_DoNotTriggerCoverage()
    {
        var schema = StartTaskEnd();
        var task = schema.Activities.Single(a => a.Id == "task");
        task.Properties["actions"] = new List<object> { new Dictionary<string, object> { ["value"] = "P" } };
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(Conditional("a", "task", "end", "int_pma_input_decisionTaken == 'X'"));
        schema.Transitions.Add(Conditional("b", "task", "end", "int_pma_input_decisionTaken != 'X'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition);
    }

    [Fact]
    public async Task RoutingAndSwitchAndSelection_Vocabularies_AreChecked()
    {
        var schema = StartTaskEnd();
        schema.Activities.Single(a => a.Id == "task").Type = ActivityTypes.RoutingActivity;
        schema.Activities.Single(a => a.Id == "task").Properties["routingConditions"] =
            new Dictionary<string, string> { ["fast"] = "amount < 10" };
        schema.Activities.Single(a => a.Id == "task").Properties["defaultDecision"] = "slow";
        schema.Activities.Add(new ActivityDefinition { Id = "sw", Type = ActivityTypes.SwitchActivity,
            Properties = { ["cases"] = new List<object> { "<= 30000000", "> 30000000" } } });
        schema.Activities.Add(new ActivityDefinition { Id = "co", Type = ActivityTypes.CompanySelectionActivity });
        schema.Activities.Add(new ActivityDefinition { Id = "staff", Type = ActivityTypes.InternalFollowupSelectionActivity });
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(Conditional("fast", "task", "sw", "decision == 'fast'"));          // 'slow' missing
        schema.Transitions.Add(Conditional("low", "sw", "co", "case == '<= 30000000'"));         // '> 30000000' missing
        schema.Transitions.Add(Conditional("sel", "co", "staff", "decision == 'company_selected'")); // 'no_match' missing
        schema.Transitions.Add(Normal("any", "staff", "end"));                                   // Normal covers both

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        var uncovered = result.Errors.Where(e => e.Code == WorkflowValidationCodes.DecisionWithoutTransition)
            .Select(e => (e.ActivityId, e.Message)).ToList();
        uncovered.Should().HaveCount(3);
        uncovered.Should().Contain(x => x.ActivityId == "task" && x.Message.Contains("'slow'"));
        uncovered.Should().Contain(x => x.ActivityId == "sw" && x.Message.Contains("'> 30000000'"));
        uncovered.Should().Contain(x => x.ActivityId == "co" && x.Message.Contains("'no_match'"));
    }

    // ── Conditions ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ConditionThatDoesNotParse_IsReportedWithTransitionId()
    {
        var schema = StartTaskEnd();
        schema.Transitions.Add(Conditional("bad", "task", "end", "decision == 'x' &&"));
        schema.Transitions.Add(Conditional("blocked", "task", "end", "document.cookie == 'x'"));
        schema.Transitions.Add(Conditional("fine", "task", "end", "documentCount == 1"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        var invalid = result.Errors.Where(e => e.Code == WorkflowValidationCodes.InvalidCondition).ToList();
        invalid.Select(e => e.TransitionId).Should().BeEquivalentTo(["bad", "blocked"]);
    }

    // ── Malformed input / edge types ───────────────────────────────────────

    [Fact]
    public async Task NullActivitiesOrTransitions_AreReportedNotThrown()
    {
        var noActivities = StartTaskEnd();
        noActivities.Activities = null!;
        var noTransitions = StartTaskEnd();
        noTransitions.Transitions = null!;

        var a = await _engine.ValidateWorkflowDefinitionAsync(noActivities);
        var b = await _engine.ValidateWorkflowDefinitionAsync(noTransitions);

        a.IsValid.Should().BeFalse();
        a.HasStructuralErrors.Should().BeTrue();
        b.IsValid.Should().BeFalse();
        b.HasStructuralErrors.Should().BeTrue();
    }

    [Fact]
    public async Task NullPropertiesOrNullEntries_AreReportedNotThrown()
    {
        var nullActivityProps = StartTaskEnd();
        nullActivityProps.Activities.Single(a => a.Id == "task").Properties = null!;
        var nullTransitionProps = StartTaskEnd();
        nullTransitionProps.Transitions[0].Properties = null!;
        var nullEntry = StartTaskEnd();
        nullEntry.Activities.Add(null!);

        foreach (var schema in new[] { nullActivityProps, nullTransitionProps, nullEntry })
        {
            var result = await _engine.ValidateWorkflowDefinitionAsync(schema);
            result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.Structure);
        }
    }

    [Fact]
    public async Task NullSchema_IsReportedNotThrown()
    {
        var result = await _engine.ValidateWorkflowDefinitionAsync(null!);

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task ActivityWhoseOnlyEdgesAreExceptionOrTimeout_IsADeadEnd_AndHasNoReachableTarget()
    {
        // FlowControlManager never follows Exception/Timeout edges, so they are not "a way out".
        var schema = StartTaskEnd();
        schema.Transitions.RemoveAll(t => t.From == "task");
        schema.Transitions.Add(new TransitionDefinition { Id = "boom", From = "task", To = "end", Type = TransitionType.Exception });

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.DeadEndActivity && e.ActivityId == "task");
        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.UnreachableActivity && e.ActivityId == "end");
    }

    // ── activityName is identity: present means a non-empty string ─────────

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("null")] // the runtime throws on a present null
    public async Task ActivityName_PresentButNullEmptyOrNotAString_IsReported(string json)
    {
        var schema = StartTaskEnd();
        schema.Activities.Single(a => a.Id == "task").Properties["activityName"] =
            JsonDocument.Parse(json).RootElement.Clone();

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ActivityNameInvalid && e.ActivityId == "task");
    }

    [Fact]
    public async Task ActivityName_MissingOrANonEmptyString_IsFine()
    {
        var schema = StartTaskEnd(); // "start" has no activityName at all
        schema.Activities.Single(a => a.Id == "task").Properties["activityName"] = "Assign";

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.ActivityNameInvalid);
    }

    [Fact]
    public async Task TwoActivitiesWithTheSameEffectiveName_AreReported()
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "task2", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Normal("t2", "task", "task2"));
        schema.Activities.Single(a => a.Id == "task").Properties["activityName"] = "Review";
        schema.Activities.Single(a => a.Id == "task2").Properties["activityName"] = "Review";

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.DuplicateActivityName && e.ActivityId == "task2");
    }

    [Fact]
    public async Task AnActivityNameEqualToAnotherActivitysId_IsAlsoADuplicate()
    {
        // "task2" has no activityName, so its effective name is its id, which "task" now claims.
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "task2", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Normal("t2", "task", "task2"));
        schema.Activities.Single(a => a.Id == "task").Properties["activityName"] = "task2";

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.DuplicateActivityName);
    }

    [Fact]
    public async Task DuplicateActivityName_IsCaseInsensitive_AndIgnoresTrailingSpaces()
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "task2", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Normal("t2", "task", "task2"));
        schema.Activities.Single(a => a.Id == "task").Properties["activityName"] = "Review";
        schema.Activities.Single(a => a.Id == "task2").Properties["activityName"] = "review ";

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.DuplicateActivityName && e.ActivityId == "task2");
    }

    // ── Fork branches: only task-like activities ───────────────────────────

    private static WorkflowSchema ForkSchema(string branchActivityType, bool behindATask = false)
    {
        var activities = new List<ActivityDefinition>
        {
            new() { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
            new() { Id = "fork", Type = ActivityTypes.ForkActivity, Properties = { ["branches"] = new List<object> { new Dictionary<string, object> { ["id"] = "a", ["name"] = "A" } } } },
            new() { Id = "first", Type = behindATask ? ActivityTypes.TaskActivity : branchActivityType },
            new() { Id = "second", Type = branchActivityType },
            new() { Id = "join", Type = ActivityTypes.JoinActivity, Properties = { ["forkId"] = "fork" } },
            new() { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
        };
        var transitions = new List<TransitionDefinition>
        {
            Normal("s-f", "start", "fork"),
            new() { Id = "f-1", From = "fork", To = "first", Properties = { ["branchId"] = "a" } },
            Normal("1-2", "first", "second"),
            Normal("2-j", "second", "join"),
            Normal("j-e", "join", "end")
        };
        return new WorkflowSchema { Id = "t", Name = "t", Description = "d", Category = "c", Activities = activities, Transitions = transitions };
    }

    [Fact]
    public async Task Fork_WithNoJoinForIt_IsReported()
    {
        var schema = ForkSchema(ActivityTypes.TaskActivity);
        schema.Activities.Single(a => a.Id == "join").Properties["forkId"] = "some-other-fork";

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ForkWithoutJoin && e.ActivityId == "fork");
    }

    [Fact]
    public async Task TwoJoinsForTheSameFork_ReportsTheSecond()
    {
        var schema = ForkSchema(ActivityTypes.TaskActivity);
        schema.Activities.Add(new ActivityDefinition
        {
            Id = "join-2", Type = ActivityTypes.JoinActivity, Properties = { ["forkId"] = "fork" }
        });

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.DuplicateJoinForFork && e.ActivityId == "join-2");
    }

    [Fact]
    public async Task OneJoinPerFork_IsNotReportedAsDuplicate()
    {
        var result = await _engine.ValidateWorkflowDefinitionAsync(ForkSchema(ActivityTypes.TaskActivity));

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.DuplicateJoinForFork);
    }

    [Fact]
    public async Task Fork_WithItsJoin_IsNotReportedAsWithoutJoin()
    {
        var result = await _engine.ValidateWorkflowDefinitionAsync(ForkSchema(ActivityTypes.TaskActivity));

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.ForkWithoutJoin);
    }

    [Fact]
    public async Task ForkBranch_EndingOnAnActivityWithNoWayOut_IsReported()
    {
        var schema = ForkSchema(ActivityTypes.TaskActivity);
        schema.Transitions.RemoveAll(t => t.Id == "2-j"); // "second" no longer reaches the join

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ForkBranchNeverJoins && e.ActivityId == "second");
    }

    [Fact]
    public async Task ForkBranch_WhereOnePathOfADecisionDeadEnds_IsReported()
    {
        var schema = ForkSchema(ActivityTypes.TaskActivity);
        schema.Activities.Add(new ActivityDefinition { Id = "side", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Conditional("1-side", "first", "side", "decision == 'side'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ForkBranchNeverJoins && e.ActivityId == "side");
    }

    [Fact]
    public async Task ForkBranch_ThatReachesItsJoin_IsNotReportedAsNeverJoining()
    {
        var result = await _engine.ValidateWorkflowDefinitionAsync(ForkSchema(ActivityTypes.TaskActivity));

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.ForkBranchNeverJoins);
    }

    [Theory]
    [InlineData(ActivityTypes.ApprovalActivity)]
    [InlineData(ActivityTypes.FanOutTaskActivity)]
    [InlineData(ActivityTypes.MeetingActivity)]
    [InlineData(ActivityTypes.CompanySelectionActivity)]
    [InlineData(ActivityTypes.InternalFollowupSelectionActivity)]
    public async Task ForkBranch_WithAnActivityThatOwnsInstanceWideState_IsReported(string type)
    {
        var result = await _engine.ValidateWorkflowDefinitionAsync(ForkSchema(type, behindATask: true));

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ForkBranchActivityNotSupported && e.ActivityId == "second");
    }

    [Fact]
    public async Task ForkBranch_ReportsAnUnsupportedActivityRightAtTheBranchStartToo()
    {
        var result = await _engine.ValidateWorkflowDefinitionAsync(ForkSchema(ActivityTypes.ApprovalActivity));

        result.Errors.Where(e => e.Code == WorkflowValidationCodes.ForkBranchActivityNotSupported)
            .Select(e => e.ActivityId).Should().BeEquivalentTo(["first", "second"]);
    }

    [Fact]
    public async Task ForkBranch_WithTasksOnly_IsFine_AndAnApprovalAfterTheJoinIsFine()
    {
        var schema = ForkSchema(ActivityTypes.TaskActivity);
        schema.Activities.Add(new ActivityDefinition { Id = "approve-after", Type = ActivityTypes.ApprovalActivity });
        schema.Transitions.RemoveAll(t => t.From == "join");
        schema.Transitions.Add(Normal("j-ap", "join", "approve-after"));
        schema.Transitions.Add(Conditional("ap-e", "approve-after", "end", "decision == 'approve'"));
        schema.Transitions.Add(Conditional("ap-b", "approve-after", "start", "decision == 'route_back'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.ForkBranchActivityNotSupported);
    }

    [Fact]
    public async Task ForkBranchSeed_OfAnyTransitionType_IsWalked_SoAnExceptionTypedSeedReachingAnApprovalIsFlagged()
    {
        var schema = ForkSchema(ActivityTypes.ApprovalActivity, behindATask: true);
        schema.Transitions.Single(t => t.Id == "f-1").Type = TransitionType.Exception;

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ForkBranchActivityNotSupported && e.ActivityId == "second");
    }

    [Fact]
    public async Task ForkBranch_WalksEveryTransitionType_NotOnlyTheFollowedOnes()
    {
        var schema = ForkSchema(ActivityTypes.TaskActivity);
        schema.Transitions.Single(t => t.Id == "1-2").Type = TransitionType.Timeout;
        schema.Activities.Single(a => a.Id == "second").Type = ActivityTypes.MeetingActivity;

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ForkBranchActivityNotSupported && e.ActivityId == "second");
    }

    [Fact]
    public async Task NestedFork_InsideABranch_IsFlagged()
    {
        var schema = ForkSchema(ActivityTypes.ForkActivity, behindATask: true);
        schema.Activities.Single(a => a.Id == "second").Properties["branches"] =
            new List<object> { new Dictionary<string, object> { ["id"] = "x", ["name"] = "X" } };

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ForkBranchActivityNotSupported && e.ActivityId == "second");
    }

    [Theory]
    [InlineData("Approve ", true)]       // ASCII trailing space: SQL Server pads, so this IS the same name
    [InlineData("approve", true)]
    [InlineData("Approve\u00A0", false)] // non-breaking space is a different character
    [InlineData("Approve\t", false)]
    public async Task DuplicateActivityName_TrimsOnlyAsciiSpaces(string other, bool isDuplicate)
    {
        var schema = StartTaskEnd();
        schema.Activities.Add(new ActivityDefinition { Id = "task2", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Normal("t2", "task", "task2"));
        schema.Activities.Single(a => a.Id == "task").Properties["activityName"] = "Approve";
        schema.Activities.Single(a => a.Id == "task2").Properties["activityName"] = other;

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Any(e => e.Code == WorkflowValidationCodes.DuplicateActivityName).Should().Be(isDuplicate);
    }

    [Fact]
    public async Task RouteBackFromABranchToBeforeTheFork_IsValid_NotAFalsePositive()
    {
        // Start -> Approval A -> Fork -> [T (back to A), U] -> Join -> End
        var schema = new WorkflowSchema
        {
            Id = "t", Name = "t", Description = "d", Category = "c",
            Activities =
            {
                new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
                new ActivityDefinition { Id = "A", Type = ActivityTypes.ApprovalActivity },
                new ActivityDefinition { Id = "fork", Type = ActivityTypes.ForkActivity, Properties = { ["branches"] = new List<object>
                {
                    new Dictionary<string, object> { ["id"] = "a", ["name"] = "A" },
                    new Dictionary<string, object> { ["id"] = "b", ["name"] = "B" }
                } } },
                new ActivityDefinition { Id = "T", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "U", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "join", Type = ActivityTypes.JoinActivity, Properties = { ["forkId"] = "fork" } },
                new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
            },
            Transitions =
            {
                Normal("s-a", "start", "A"),
                Conditional("a-f", "A", "fork", "decision == 'approve'"),
                Conditional("a-s", "A", "start", "decision == 'route_back'"),
                new TransitionDefinition { Id = "f-t", From = "fork", To = "T", Properties = { ["branchId"] = "a" } },
                new TransitionDefinition { Id = "f-u", From = "fork", To = "U", Properties = { ["branchId"] = "b" } },
                Normal("t-j", "T", "join"),
                Conditional("t-back", "T", "A", "decision == 'back'"), // route-back to before the fork
                Normal("u-j", "U", "join"),
                Normal("j-e", "join", "end")
            }
        };

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.ForkBranchActivityNotSupported ||
                                               e.Code == WorkflowValidationCodes.ForkBranchJoinMismatch, Describe(result));
    }

    [Fact]
    public async Task ABranchOfOneForkReachingAnotherForksJoin_IsAMismatch()
    {
        // Start -> forkA -> [a1 -> joinB (wrong), a2 -> joinA] -> joinA -> forkB -> [b1 -> joinB] -> joinB -> End
        var schema = new WorkflowSchema
        {
            Id = "t", Name = "t", Description = "d", Category = "c",
            Activities =
            {
                new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
                new ActivityDefinition { Id = "forkA", Type = ActivityTypes.ForkActivity, Properties = { ["branches"] = new List<object>
                {
                    new Dictionary<string, object> { ["id"] = "x", ["name"] = "X" },
                    new Dictionary<string, object> { ["id"] = "y", ["name"] = "Y" }
                } } },
                new ActivityDefinition { Id = "a1", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "a2", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "joinA", Type = ActivityTypes.JoinActivity, Properties = { ["forkId"] = "forkA" } },
                new ActivityDefinition { Id = "forkB", Type = ActivityTypes.ForkActivity, Properties = { ["branches"] = new List<object>
                {
                    new Dictionary<string, object> { ["id"] = "z", ["name"] = "Z" }
                } } },
                new ActivityDefinition { Id = "b1", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "joinB", Type = ActivityTypes.JoinActivity, Properties = { ["forkId"] = "forkB" } },
                new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
            },
            Transitions =
            {
                Normal("s-fa", "start", "forkA"),
                new TransitionDefinition { Id = "fa-1", From = "forkA", To = "a1", Properties = { ["branchId"] = "x" } },
                new TransitionDefinition { Id = "fa-2", From = "forkA", To = "a2", Properties = { ["branchId"] = "y" } },
                Normal("a1-jb", "a1", "joinB"), // wrong join
                Normal("a2-ja", "a2", "joinA"),
                Normal("ja-fb", "joinA", "forkB"),
                new TransitionDefinition { Id = "fb-1", From = "forkB", To = "b1", Properties = { ["branchId"] = "z" } },
                Normal("b1-jb", "b1", "joinB"),
                Normal("jb-e", "joinB", "end")
            }
        };

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ForkBranchJoinMismatch && e.ActivityId == "joinB");
    }

    [Fact]
    public async Task ABranchJoinWithABlankForkId_IsNotAMismatch_TheJoinsOwnValidationReportsIt()
    {
        var schema = ForkSchema(ActivityTypes.TaskActivity);
        schema.Activities.Single(a => a.Id == "join").Properties["forkId"] = "";

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.ForkBranchJoinMismatch);
    }

    // ── Production file ────────────────────────────────────────────────────

    /// <summary>
    /// The production appraisal workflow must publish cleanly through the new validator. The committee
    /// approval lists a 'reject' voteOption with no edge, which is fine: a reject vote never resolves the
    /// round (see ApprovalActivity), so it is not part of the emitted vocabulary. If this test starts
    /// failing, fix the file or the rule — do not loosen the validator.
    /// </summary>
    [Fact]
    public async Task ProductionAppraisalWorkflow_IsValid()
    {
        var schema = LoadProductionSchema();
        schema.Activities.Should().HaveCount(23);
        schema.Transitions.Should().HaveCount(61);

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().BeEmpty(Describe(result));
    }

    /// <summary>
    /// Counter-example on the real file: a task hanging off int-appraisal-check with no way out.
    /// </summary>
    [Fact]
    public async Task ProductionAppraisalWorkflow_WithADeadEndTask_ReportsExactlyThatTask()
    {
        var schema = LoadProductionSchema();
        schema.Activities.Add(new ActivityDefinition { Id = "int-extra-review", Type = ActivityTypes.TaskActivity });
        schema.Transitions.Add(Conditional("int-check-extra", "int-appraisal-check", "int-extra-review", "decision == 'extra'"));

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema);

        result.Errors.Should().ContainSingle(Describe(result)).Which.Should().BeEquivalentTo(
            new { Code = WorkflowValidationCodes.DeadEndActivity, ActivityId = "int-extra-review" });
    }

    // ── Unknown decision variable ──────────────────────────────────────────

    private static WorkflowSchema DecisionVariableSchema(string taskId = "task-1")
    {
        var schema = StartTaskEnd();
        schema.Activities.Single(a => a.Id == "task").Id = taskId;
        schema.Transitions.Clear();
        schema.Transitions.Add(Normal("s", "start", taskId));
        schema.Transitions.Add(Normal("t", taskId, "end"));
        return schema;
    }

    private async Task<List<WorkflowValidationError>> UnknownVariables(WorkflowSchema schema) =>
        (await _engine.ValidateWorkflowDefinitionAsync(schema)).Errors
        .Where(e => e.Code == WorkflowValidationCodes.UnknownDecisionVariable).ToList();

    [Fact]
    public async Task DecisionConditions_WithPrefixOfNoActivity_IsReportedWithSuggestion()
    {
        var schema = DecisionVariableSchema();
        schema.Activities.Single(a => a.Id == "task-1").Properties["decisionConditions"] =
            new Dictionary<string, string> { ["proceed"] = "maker_decisionTaken == 'P'" };

        var errors = await UnknownVariables(schema);

        var error = errors.Should().ContainSingle().Subject;
        error.ActivityId.Should().Be("task-1");
        error.Message.Should().Contain("'task-1'").And.Contain("maker_decisionTaken").And.Contain("`task_1_decisionTaken`");
    }

    [Fact]
    public async Task DecisionConditions_OnApproval_SuggestsDecisionSuffix()
    {
        var schema = DecisionVariableSchema();
        var approval = schema.Activities.Single(a => a.Id == "task-1");
        approval.Type = ActivityTypes.ApprovalActivity;
        approval.Properties["decisionConditions"] = new Dictionary<string, string> { ["ok"] = "maker_decision == 'approve'" };

        var errors = await UnknownVariables(schema);

        errors.Should().ContainSingle().Which.Message.Should().Contain("`task_1_decision`");
    }

    [Fact]
    public async Task DecisionConditions_ReferencingOwnOrOtherActivityVariable_IsNotReported()
    {
        var schema = DecisionVariableSchema("appraisal-check");
        schema.Activities.Add(new ActivityDefinition { Id = "task-2", Type = ActivityTypes.TaskActivity });
        schema.Activities.Add(new ActivityDefinition { Id = "approve-1", Type = ActivityTypes.ApprovalActivity });
        schema.Transitions.Clear();
        schema.Transitions.Add(Normal("s", "start", "appraisal-check"));
        schema.Transitions.Add(Normal("t1", "appraisal-check", "task-2"));
        schema.Transitions.Add(Normal("t2", "task-2", "approve-1"));
        schema.Transitions.Add(Normal("t3", "approve-1", "end"));
        schema.Activities.Single(a => a.Id == "task-2").Properties["decisionConditions"] =
            new Dictionary<string, string> { ["x"] = "appraisal_check_decisionTaken == 'P' && approve_1_decision == 'approve'" };

        (await UnknownVariables(schema)).Should().BeEmpty();
    }

    [Fact]
    public async Task DecisionConditions_TextInsideQuotedLiteralOrBareDecision_IsNotReported()
    {
        var schema = DecisionVariableSchema();
        schema.Activities.Single(a => a.Id == "task-1").Properties["decisionConditions"] =
            new Dictionary<string, string>
            {
                ["a"] = "note == 'maker_decisionTaken' || note == \"maker_decision\"",
                ["b"] = "decision == 'proceed'"
            };

        (await UnknownVariables(schema)).Should().BeEmpty();
    }

    [Fact]
    public async Task TransitionCondition_WithUnknownDecisionVariable_IsReportedOnTheTransition()
    {
        var schema = DecisionVariableSchema();
        schema.Transitions.Add(Conditional("bad-edge", "task-1", "end", "ghost_decisionTaken == 'P'"));

        var errors = await UnknownVariables(schema);

        var error = errors.Should().ContainSingle().Subject;
        error.TransitionId.Should().Be("bad-edge");
        error.Message.Should().Contain("Transition 'bad-edge'").And.Contain("ghost_decisionTaken");
    }

    [Fact]
    public async Task RoutingConditions_WithUnknownDecisionVariable_IsReported()
    {
        var schema = DecisionVariableSchema();
        schema.Activities.Add(new ActivityDefinition { Id = "route", Type = ActivityTypes.RoutingActivity });
        schema.Activities.Single(a => a.Id == "route").Properties["routingConditions"] =
            new Dictionary<string, string> { ["go"] = "task_2_decisionTaken == 'P'" };

        var errors = await UnknownVariables(schema);

        errors.Should().ContainSingle().Which.Message.Should().Contain("Activity 'route' routingConditions['go']")
            .And.NotContain("did you mean");
    }

    [Fact]
    public async Task DecisionConditions_FromJson_AreScannedToo()
    {
        var schema = DecisionVariableSchema();
        schema.Activities.Single(a => a.Id == "task-1").Properties["decisionConditions"] =
            JsonSerializer.Deserialize<JsonElement>("{\"proceed\":\"maker_decisionTaken == 'P'\"}");

        (await UnknownVariables(schema)).Should().ContainSingle();
    }

    // ── Switch case operator ───────────────────────────────────────────────

    private async Task<List<WorkflowValidationError>> SwitchCaseErrors(params string[] cases)
    {
        var schema = StartTaskEnd();
        var sw = schema.Activities.Single(a => a.Id == "task");
        sw.Type = ActivityTypes.SwitchActivity;
        sw.Properties["cases"] = cases.ToList<object>();
        return (await _engine.ValidateWorkflowDefinitionAsync(schema)).Errors
            .Where(e => e.Code == WorkflowValidationCodes.InvalidSwitchCaseOperator).ToList();
    }

    [Theory]
    [InlineData("= 100", "==")]
    [InlineData("=100", "==")]
    [InlineData("  = 100", "==")]
    [InlineData("=> 5", ">=")]
    [InlineData("=< 5", "<=")]
    public async Task SwitchCase_WithBadOperator_IsReportedWithSuggestion(string badCase, string fix)
    {
        var error = (await SwitchCaseErrors(badCase)).Should().ContainSingle().Subject;

        error.ActivityId.Should().Be("task");
        error.Message.Should().Contain($"'{badCase}'").And.Contain($"did you mean '{fix}'?");
    }

    [Fact]
    public async Task SwitchCase_ValidOperatorsAndText_AreNotReported() =>
        (await SwitchCaseErrors("== 100", ">= 5", "<= 5", "!= 3", "> 1", "< 2", "High", "default", "a = b")).Should().BeEmpty();

    // ── Helpers ────────────────────────────────────────────────────────────

    private static WorkflowSchema StartTaskEnd() => new()
    {
        Id = "t", Name = "Test", Description = "d", Category = "c",
        Activities =
        {
            new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
            new ActivityDefinition { Id = "task", Type = ActivityTypes.TaskActivity },
            new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
        },
        Transitions = { Normal("s", "start", "task"), Normal("t", "task", "end") }
    };

    private static TransitionDefinition Normal(string id, string from, string to) =>
        new() { Id = id, From = from, To = to, Type = TransitionType.Normal };

    private static TransitionDefinition Conditional(string id, string from, string to, string condition) =>
        new() { Id = id, From = from, To = to, Type = TransitionType.Conditional, Condition = condition };

    private static string Describe(WorkflowValidationResult result) =>
        string.Join(Environment.NewLine, result.Errors.Select(e => $"{e.Code} [{e.ActivityId}/{e.TransitionId}] {e.Message}"));

    private static WorkflowSchema LoadProductionSchema()
    {
        var assembly = typeof(WorkflowSchema).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(n => n.EndsWith("appraisal-workflow.json", StringComparison.Ordinal));
        var fileJson = WorkflowDefinitionSeedHelper.LoadEmbeddedResource(assembly, resourceName)!;
        var schemaJson = WorkflowDefinitionSeedHelper.ExtractSchemaJson(fileJson);
        return JsonSerializer.Deserialize<WorkflowSchema>(schemaJson, WorkflowDefinitionSeedHelper.EngineJsonOptions)!;
    }
}
