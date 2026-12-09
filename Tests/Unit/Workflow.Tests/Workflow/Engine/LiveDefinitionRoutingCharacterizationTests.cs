using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shared.Data.Outbox;
using Shared.Exceptions;
using Shared.Time;
using Workflow.Sla.Services;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Activities.Factories;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Engine.Core;
using Workflow.Workflow.Infrastructure.Seed;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Xunit;

namespace Workflow.Tests.Workflow.Engine;

/// <summary>
/// Characterization of how the REAL engine, flow-control, lifecycle and state managers route the LIVE
/// definitions (Fixtures/LiveDefinitions): Collateral Appraisal v5, Quotation v1, Fee Appointment v1.
/// Start/End are real; every other activity is a scripted stub that parks on execute and, on resume,
/// emits what the human submitted (decisionTaken -> decision, plus any extra keys such as meetingOutcome).
/// This pins engine-level routing of task completion, approval outcomes (approve / route_back /
/// recall_to_meeting), fan-out completion and the unmatched-decision 409 so engine changes for
/// Fork/Join cannot move them. The activities' own behaviour is covered by their own tests.
/// </summary>
public class LiveDefinitionRoutingCharacterizationTests
{
    private const string Collateral = "collateral-appraisal-v5-published.json";
    private const string Quotation = "quotation-v1-published.json";
    private const string Fee = "fee-appointment-v1-published.json";

    // ── Collateral Appraisal v5: task completion + approval outcomes ───────

    [Theory]
    [InlineData("appraisal-assignment", "route_internal", null, "int-appraisal-execution")]
    [InlineData("appraisal-assignment", "route_external", null, "company-selection")]
    [InlineData("appraisal-assignment", "request_more_info", null, "appraisal-initiation")]
    [InlineData("ext-appraisal-execution", "proceed", null, "ext-appraisal-check")]
    [InlineData("ext-appraisal-execution", "route_back", null, "ext-appraisal-assignment")]
    [InlineData("int-appraisal-check", "proceed", null, "int-appraisal-verification")]
    [InlineData("int-appraisal-check", "route_back", "Internal", "int-appraisal-execution")]
    [InlineData("appraisal-book-verification", "route_back_ext_checker", null, "ext-appraisal-check")]
    // approval round outcomes
    [InlineData("pending-approval", "route_back", "Internal", "int-appraisal-execution")]
    [InlineData("pending-approval", "route_back", "External", "appraisal-book-verification")]
    [InlineData("pending-approval", "recall_to_meeting", null, "pending-meeting")]
    public async Task Collateral_ResumingAnActivity_ParksAtTheNextActivity(
        string current, string decision, string? assignmentType, string expectedNext)
    {
        var h = Harness(Collateral, current, assignmentType);

        var result = await h.Resume(current, new() { ["decisionTaken"] = decision });

        result.Status.Should().Be(WorkflowExecutionStatus.Pending, result.ErrorMessage);
        h.Instance.CurrentActivityId.Should().Be(expectedNext);
        h.Instance.Status.Should().Be(WorkflowStatus.Suspended);
    }

    [Theory]
    [InlineData("pending-approval", "approve", null)]
    [InlineData("appraisal-assignment", "reject", null)]
    [InlineData("appraisal-initiation-check", "cancel", null)]
    public async Task Collateral_ResumingIntoAnEndActivity_CompletesTheWorkflow(string current, string decision, string? type)
    {
        var h = Harness(Collateral, current, type);

        var result = await h.Resume(current, new() { ["decisionTaken"] = decision });

        result.Status.Should().Be(WorkflowExecutionStatus.Completed, result.ErrorMessage);
        h.Instance.Status.Should().Be(WorkflowStatus.Completed);
    }

    [Fact]
    public async Task Collateral_MeetingReleased_MovesToPendingApproval()
    {
        var h = Harness(Collateral, "pending-meeting", "Internal");

        var result = await h.Resume("pending-meeting", new() { ["decisionTaken"] = "ended", ["meetingOutcome"] = "released" });

        result.Status.Should().Be(WorkflowExecutionStatus.Pending, result.ErrorMessage);
        h.Instance.CurrentActivityId.Should().Be("pending-approval");
    }

    [Fact]
    public async Task Collateral_MeetingRoutedBack_FollowsTheAssignmentType()
    {
        var h = Harness(Collateral, "pending-meeting", "External");

        await h.Resume("pending-meeting", new() { ["decisionTaken"] = "ended", ["meetingOutcome"] = "route_back" });

        h.Instance.CurrentActivityId.Should().Be("appraisal-book-verification");
    }

    // ── Unmatched decision: 409, state untouched ───────────────────────────

    [Theory]
    [InlineData(Collateral, "pending-approval", "approve_with_conditions")]
    [InlineData(Collateral, "ext-appraisal-execution", "nonsense")]
    [InlineData(Quotation, "admin-finalize", "nonsense")]
    public async Task UnmatchedDecision_Throws409AndLeavesTheInstanceWhereItWas(string fixture, string current, string decision)
    {
        var h = Harness(fixture, current, "Internal");

        var act = () => h.Resume(current, new() { ["decisionTaken"] = decision });

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage($"No transition matches decision '{decision}' from activity '{current}'");
        h.Instance.CurrentActivityId.Should().Be(current);
        h.Instance.Status.Should().NotBe(WorkflowStatus.Failed).And.NotBe(WorkflowStatus.Completed);
    }

    // ── Edge types: only Normal/Conditional are followed ───────────────────

    [Fact]
    public async Task ActivityWithOnlyAnExceptionEdge_EndsTheWorkflow_NotA409()
    {
        // FlowControlManager never follows Exception/Timeout edges; they must not turn "no outgoing
        // transition" (a legitimate end) into the unmatched-decision conflict.
        var schema = new WorkflowSchema
        {
            Id = "wf", Name = "wf",
            Activities =
            [
                new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
                new ActivityDefinition { Id = "task", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
            ],
            Transitions =
            [
                new TransitionDefinition { Id = "s-t", From = "start", To = "task", Type = TransitionType.Normal },
                new TransitionDefinition { Id = "t-e", From = "task", To = "end", Type = TransitionType.Exception },
                new TransitionDefinition { Id = "t-e2", From = "task", To = "end", Type = TransitionType.Timeout }
            ]
        };
        var instance = WorkflowInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "wf", "corr", "alice");
        instance.SetCurrentActivity("task", "someone");
        instance.UpdateStatus(WorkflowStatus.Suspended, "waiting");
        var h = new Harness(schema, instance);

        var result = await h.Resume("task", new() { ["decisionTaken"] = "anything" });

        result.Status.Should().Be(WorkflowExecutionStatus.Completed, result.ErrorMessage);
    }

    [Fact]
    public async Task ActivityWithAConditionalEdgeThatDoesNotMatch_Still409s_EvenWithAnExceptionEdge()
    {
        var schema = new WorkflowSchema
        {
            Id = "wf", Name = "wf",
            Activities =
            [
                new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
                new ActivityDefinition { Id = "task", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
            ],
            Transitions =
            [
                new TransitionDefinition { Id = "s-t", From = "start", To = "task", Type = TransitionType.Normal },
                new TransitionDefinition { Id = "t-e", From = "task", To = "end", Type = TransitionType.Conditional, Condition = "decision == 'ok'" },
                new TransitionDefinition { Id = "t-x", From = "task", To = "end", Type = TransitionType.Exception }
            ]
        };
        var instance = WorkflowInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "wf", "corr", "alice");
        instance.SetCurrentActivity("task", "someone");
        instance.UpdateStatus(WorkflowStatus.Suspended, "waiting");
        var h = new Harness(schema, instance);

        var act = () => h.Resume("task", new() { ["decisionTaken"] = "other" });

        await act.Should().ThrowAsync<ConflictException>();
    }

    // ── Quotation v1: fan-out advance + complete ───────────────────────────

    [Fact]
    public async Task Quotation_StartParksAtTheFanOut()
    {
        var h = Harness(Quotation, "start", null, suspended: false);

        var result = await h.Engine.ExecuteWorkflowAsync(h.Schema, h.Instance, h.Schema.Activities.First(a => a.Id == "start"));

        result.Status.Should().Be(WorkflowExecutionStatus.Pending, result.ErrorMessage);
        h.Instance.CurrentActivityId.Should().Be("ext-collect-submissions");
    }

    [Theory]
    [InlineData("ext-collect-submissions", "all_completed", "admin-review-submissions")]
    [InlineData("admin-review-submissions", "send_to_rm", "rm-pick-winner")]
    [InlineData("admin-review-submissions", "select_as_winner", "admin-finalize")]
    [InlineData("rm-pick-winner", "recall_shortlist", "admin-review-submissions")]
    [InlineData("admin-finalize", "open_negotiation", "ext-respond-negotiation")]
    [InlineData("admin-finalize", "reject_tentative", "rm-pick-winner")]
    [InlineData("ext-respond-negotiation", "counter", "admin-finalize")]
    public async Task Quotation_ResumingAnActivity_ParksAtTheNextActivity(string current, string decision, string expectedNext)
    {
        var h = Harness(Quotation, current, null);

        var result = await h.Resume(current, new() { ["decisionTaken"] = decision });

        result.Status.Should().Be(WorkflowExecutionStatus.Pending, result.ErrorMessage);
        h.Instance.CurrentActivityId.Should().Be(expectedNext);
    }

    [Theory]
    [InlineData("admin-finalize", "finalize")]
    [InlineData("admin-finalize", "cancel")]
    [InlineData("admin-review-submissions", "cancel")]
    public async Task Quotation_ResumingIntoAnEnd_CompletesTheWorkflow(string current, string decision)
    {
        var h = Harness(Quotation, current, null);

        var result = await h.Resume(current, new() { ["decisionTaken"] = decision });

        result.Status.Should().Be(WorkflowExecutionStatus.Completed, result.ErrorMessage);
    }

    // ── Fee Appointment v1: plain Start -> Task -> End ─────────────────────

    [Fact]
    public async Task Fee_StartParksAtTheTask_AndCompletingItEndsTheWorkflow()
    {
        var h = Harness(Fee, "start", null, suspended: false);

        var started = await h.Engine.ExecuteWorkflowAsync(h.Schema, h.Instance, h.Schema.Activities.First(a => a.Id == "start"));
        started.Status.Should().Be(WorkflowExecutionStatus.Pending, started.ErrorMessage);
        h.Instance.CurrentActivityId.Should().Be("fee-appointment-approval");

        var done = await h.Resume("fee-appointment-approval", new() { ["decisionTaken"] = "approve" });

        done.Status.Should().Be(WorkflowExecutionStatus.Completed, done.ErrorMessage);
        h.Instance.Status.Should().Be(WorkflowStatus.Completed);
    }

    // ── harness ────────────────────────────────────────────────────────────

    private static Harness Harness(string fixture, string current, string? assignmentType, bool suspended = true)
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Workflow", "Fixtures", "LiveDefinitions", fixture));
        var schema = JsonSerializer.Deserialize<WorkflowSchema>(json, WorkflowDefinitionSeedHelper.EngineJsonOptions)!;
        var variables = new Dictionary<string, object> { ["entrySource"] = "UI", ["channel"] = "UI", ["isOfflineExternal"] = false };
        if (assignmentType is not null) variables["assignmentType"] = assignmentType;
        var instance = WorkflowInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "wf", "corr", "alice", variables);
        if (suspended)
        {
            instance.SetCurrentActivity(current, "someone");
            instance.UpdateStatus(WorkflowStatus.Suspended, "waiting");
        }
        return new Harness(schema, instance);
    }
}

internal sealed class Harness
{
    public WorkflowSchema Schema { get; }
    public WorkflowInstance Instance { get; }
    public WorkflowEngine Engine { get; }

    public Harness(WorkflowSchema schema, WorkflowInstance instance)
    {
        Schema = schema;
        Instance = instance;

        var persistence = Substitute.For<IWorkflowPersistenceService>();
        persistence.GetWorkflowInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(instance);
        persistence.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(schema);

        var dates = Substitute.For<IDateTimeProvider>();
        dates.ApplicationNow.Returns(new DateTime(2026, 12, 2, 12, 0, 0));
        dates.Now.Returns(new DateTime(2026, 12, 2, 12, 0, 0));

        var state = new WorkflowStateManager(persistence, NullLogger<WorkflowStateManager>.Instance);
        var lifecycle = new WorkflowLifecycleManager(state, Substitute.For<ISlaCalculator>(),
            Substitute.For<IIntegrationEventOutbox>(), dates, NullLogger<WorkflowLifecycleManager>.Instance);

        var real = new WorkflowActivityFactory(new LoggerOnlyServiceProvider());
        var factory = Substitute.For<IWorkflowActivityFactory>();
        factory.CreateActivity(Arg.Any<string>()).Returns(ci => ci.Arg<string>() is
            ActivityTypes.StartActivity or ActivityTypes.EndActivity or ActivityTypes.ForkActivity or ActivityTypes.JoinActivity
            ? real.CreateActivity(ci.Arg<string>())
            : new ScriptedHumanActivity(ci.Arg<string>()));

        Engine = new WorkflowEngine(factory, new FlowControlManager(NullLogger<FlowControlManager>.Instance), lifecycle,
            persistence, state, Substitute.For<IWorkflowDefinitionVersionRepository>(), dates, [], [], NullLogger<WorkflowEngine>.Instance);
    }

    public Task<WorkflowExecutionResult> Resume(string activityId, Dictionary<string, object> input) =>
        Engine.ResumeWorkflowAsync(Instance.Id, activityId, "bob", input);
}

/// <summary>Parks on execute; on resume emits the submitted decision plus every other submitted key.</summary>
internal sealed class ScriptedHumanActivity(string type) : IWorkflowActivity
{
    public string ActivityType => type;
    public string Name => type;
    public string Description => type;

    public Task<ActivityResult> ExecuteAsync(ActivityContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(ActivityResult.Pending());

    public Task<ActivityResult> ResumeAsync(ActivityContext context, Dictionary<string, object> resumeInput,
        CancellationToken cancellationToken = default)
    {
        var output = new Dictionary<string, object>(resumeInput.Where(kv => kv.Key != "completedBy"))
        {
            ["decision"] = resumeInput["decisionTaken"]
        };
        return Task.FromResult(ActivityResult.Success(output));
    }

    public Task<ValidationResult> ValidateAsync(ActivityContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(ValidationResult.Success());
}

internal sealed class LoggerOnlyServiceProvider : IServiceProvider
{
    public object? GetService(Type serviceType) =>
        serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>)
            ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(serviceType.GetGenericArguments()))
            : null;
}
