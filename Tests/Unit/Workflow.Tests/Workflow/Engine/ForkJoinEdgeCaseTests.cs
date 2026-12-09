using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shared.Data.Outbox;
using Shared.Exceptions;
using Shared.Messaging.Events;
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
/// Fork/Join corners on the REAL engine: a conditional branch that is off, no branch on at all, a decision
/// with no edge inside a branch, and a branch that starts with a system activity. Human tasks park on
/// execute and complete on resume; "AutoStub" activities complete at once.
/// </summary>
public class ForkJoinEdgeCaseTests
{
    private static readonly JsonSerializerOptions Column = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly List<string> _executed = [];

    private static string Schema(string branchBCondition, string aEdge = """{ "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} }""") => $$"""
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "fork", "name": "fork", "type": "ForkActivity",
              "properties": { "forkType": "conditional", "branches": [
                { "id": "a", "name": "A", "condition": "runA == true" },
                { "id": "b", "name": "B", "condition": {{branchBCondition}} } ] } },
            { "id": "task-a", "name": "task-a", "type": "TaskActivity", "properties": {} },
            { "id": "task-b", "name": "task-b", "type": "TaskActivity", "properties": {} },
            { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "all" } },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-f", "from": "start", "to": "fork", "type": "Normal", "properties": {} },
            { "id": "f-a", "from": "fork", "to": "task-a", "type": "Normal", "properties": { "branchId": "a" } },
            { "id": "f-b", "from": "fork", "to": "task-b", "type": "Normal", "properties": { "branchId": "b" } },
            {{aEdge}},
            { "id": "b-j", "from": "task-b", "to": "join", "type": "Normal", "properties": {} },
            { "id": "j-e", "from": "join", "to": "end", "type": "Normal", "properties": {} }
          ] }
        """;

    // branch A = auto-a (system) -> task-a ; branch B = task-b
    private const string AutoFirstSchema = """
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "fork", "name": "fork", "type": "ForkActivity",
              "properties": { "forkType": "all", "branches": [ { "id": "a", "name": "A" }, { "id": "b", "name": "B" } ] } },
            { "id": "auto-a", "name": "auto-a", "type": "AutoStub", "properties": {} },
            { "id": "task-a", "name": "task-a", "type": "TaskActivity", "properties": {} },
            { "id": "task-b", "name": "task-b", "type": "TaskActivity", "properties": {} },
            { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "all" } },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-f", "from": "start", "to": "fork", "type": "Normal", "properties": {} },
            { "id": "f-a", "from": "fork", "to": "auto-a", "type": "Normal", "properties": { "branchId": "a" } },
            { "id": "f-b", "from": "fork", "to": "task-b", "type": "Normal", "properties": { "branchId": "b" } },
            { "id": "a-a", "from": "auto-a", "to": "task-a", "type": "Normal", "properties": {} },
            { "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} },
            { "id": "b-j", "from": "task-b", "to": "join", "type": "Normal", "properties": {} },
            { "id": "j-e", "from": "join", "to": "end", "type": "Normal", "properties": {} }
          ] }
        """;

    // start -> task-pre -> fork (both branches off) -> task-a/task-b -> join -> review -> end
    private const string SkipAfterTaskSchema = """
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "task-pre", "name": "task-pre", "type": "TaskActivity", "properties": {} },
            { "id": "fork", "name": "fork", "type": "ForkActivity",
              "properties": { "forkType": "conditional", "branches": [
                { "id": "a", "name": "A", "condition": "never == true" }, { "id": "b", "name": "B", "condition": "never == true" } ] } },
            { "id": "task-a", "name": "task-a", "type": "TaskActivity", "properties": {} },
            { "id": "task-b", "name": "task-b", "type": "TaskActivity", "properties": {} },
            { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "all" } },
            { "id": "review", "name": "review", "type": "TaskActivity", "properties": {} },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-p", "from": "start", "to": "task-pre", "type": "Normal", "properties": {} },
            { "id": "p-f", "from": "task-pre", "to": "fork", "type": "Normal", "properties": {} },
            { "id": "f-a", "from": "fork", "to": "task-a", "type": "Normal", "properties": { "branchId": "a" } },
            { "id": "f-b", "from": "fork", "to": "task-b", "type": "Normal", "properties": { "branchId": "b" } },
            { "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} },
            { "id": "b-j", "from": "task-b", "to": "join", "type": "Normal", "properties": {} },
            { "id": "j-r", "from": "join", "to": "review", "type": "Normal", "properties": {} },
            { "id": "r-e", "from": "review", "to": "end", "type": "Normal", "properties": {} }
          ] }
        """;

    // start -> fork (off) -> join -> auto -> fork : nothing in the loop waits for a human
    private const string SystemOnlyLoopSchema = """
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "fork", "name": "fork", "type": "ForkActivity",
              "properties": { "forkType": "conditional", "branches": [ { "id": "a", "name": "A", "condition": "never == true" } ] } },
            { "id": "task-a", "name": "task-a", "type": "TaskActivity", "properties": {} },
            { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "all" } },
            { "id": "auto", "name": "auto", "type": "AutoStub", "properties": {} },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-f", "from": "start", "to": "fork", "type": "Normal", "properties": {} },
            { "id": "f-a", "from": "fork", "to": "task-a", "type": "Normal", "properties": { "branchId": "a" } },
            { "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} },
            { "id": "j-x", "from": "join", "to": "auto", "type": "Normal", "properties": {} },
            { "id": "x-f", "from": "auto", "to": "fork", "type": "Normal", "properties": {} }
          ] }
        """;

    // branch A = task-a (human), branch B = fail-b (system activity that fails)
    private const string FailingSiblingSchema = """
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "fork", "name": "fork", "type": "ForkActivity",
              "properties": { "forkType": "all", "branches": [ { "id": "a", "name": "A" }, { "id": "b", "name": "B" } ] } },
            { "id": "task-a", "name": "task-a", "type": "TaskActivity", "properties": {} },
            { "id": "fail-b", "name": "fail-b", "type": "FailStub", "properties": {} },
            { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "all" } },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-f", "from": "start", "to": "fork", "type": "Normal", "properties": {} },
            { "id": "f-a", "from": "fork", "to": "task-a", "type": "Normal", "properties": { "branchId": "a" } },
            { "id": "f-b", "from": "fork", "to": "fail-b", "type": "Normal", "properties": { "branchId": "b" } },
            { "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} },
            { "id": "b-j", "from": "fail-b", "to": "join", "type": "Normal", "properties": {} },
            { "id": "j-e", "from": "join", "to": "end", "type": "Normal", "properties": {} }
          ] }
        """;

    private readonly IIntegrationEventOutbox _outbox = Substitute.For<IIntegrationEventOutbox>();

    private (WorkflowEngine Engine, WorkflowSchema Schema, WorkflowInstance Instance) Build(
        string schemaJson, Dictionary<string, object>? variables = null, INextActivityRedirector[]? redirectors = null)
    {
        var schema = JsonSerializer.Deserialize<WorkflowSchema>(schemaJson, WorkflowDefinitionSeedHelper.EngineJsonOptions)!;
        var instance = WorkflowInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "wf", "corr", "alice", variables);

        var persistence = Substitute.For<IWorkflowPersistenceService>();
        persistence.GetWorkflowInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(instance);
        persistence.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(schema);

        var dates = Substitute.For<IDateTimeProvider>();
        dates.ApplicationNow.Returns(new DateTime(2026, 12, 2, 12, 0, 0));
        dates.Now.Returns(new DateTime(2026, 12, 2, 12, 0, 0));

        var state = new WorkflowStateManager(persistence, NullLogger<WorkflowStateManager>.Instance);
        var lifecycle = new WorkflowLifecycleManager(state, Substitute.For<ISlaCalculator>(),
            _outbox, dates, NullLogger<WorkflowLifecycleManager>.Instance);

        var real = new WorkflowActivityFactory(new LoggerOnlyServiceProvider());
        var factory = Substitute.For<IWorkflowActivityFactory>();
        factory.CreateActivity(Arg.Any<string>()).Returns(ci => ci.Arg<string>() switch
        {
            ActivityTypes.TaskActivity => new RecordingHumanStub(_executed),
            "AutoStub" => new AutoStub(),
            "FailStub" => new AutoStub(fail: true),
            var t => real.CreateActivity(t)
        });

        var engine = new WorkflowEngine(factory, new FlowControlManager(NullLogger<FlowControlManager>.Instance),
            lifecycle, persistence, state, Substitute.For<IWorkflowDefinitionVersionRepository>(), dates,
            [], redirectors ?? [], NullLogger<WorkflowEngine>.Instance);
        return (engine, schema, instance);
    }

    /// <summary>EF writes Variables / ActiveBranchActivities as JSON columns; values come back as JsonElement.</summary>
    private static void ReloadFromDatabase(WorkflowInstance instance)
    {
        var variables = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(instance.Variables, Column), Column)!;
        var branches = JsonSerializer.Deserialize<List<BranchActivityState>>(
            JsonSerializer.Serialize(instance.ActiveBranchActivities, Column), Column)!;
        typeof(WorkflowInstance).GetProperty(nameof(WorkflowInstance.Variables))!.SetValue(instance, variables);
        typeof(WorkflowInstance).GetProperty(nameof(WorkflowInstance.ActiveBranchActivities))!.SetValue(instance, branches);
    }

    private static Task<WorkflowExecutionResult> Complete(WorkflowEngine engine, WorkflowInstance instance, string activityId) =>
        engine.ResumeWorkflowAsync(instance.Id, activityId, "bob", new Dictionary<string, object> { ["decisionTaken"] = "done" });

    [Fact]
    public async Task ConditionalBranchThatIsOff_JoinCompletesAfterTheActiveBranchAlone()
    {
        var (engine, schema, instance) = Build(Schema("\"runB == true\""),
            new() { ["runA"] = true, ["runB"] = false });

        var started = await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));
        started.Status.Should().Be(WorkflowExecutionStatus.Pending, started.ErrorMessage);
        instance.ActiveBranchActivities.Should().ContainSingle(b => b.BranchId == "a");
        ReloadFromDatabase(instance);

        var done = await Complete(engine, instance, "task-a");

        done.Status.Should().Be(WorkflowExecutionStatus.Completed, done.ErrorMessage);
        instance.Status.Should().Be(WorkflowStatus.Completed);
        _executed.Should().NotContain("task-b");
    }

    [Fact]
    public async Task NoBranchActive_TheForkIsSkipped_AndTheWorkflowContinuesAfterTheJoin()
    {
        var (engine, schema, instance) = Build(Schema("\"runB == true\""),
            new() { ["runA"] = false, ["runB"] = false });

        var result = await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));

        result.Status.Should().Be(WorkflowExecutionStatus.Completed, result.ErrorMessage);
        instance.Status.Should().Be(WorkflowStatus.Completed);
        _executed.Should().BeEmpty("no branch task is opened");
    }

    [Fact]
    public async Task DecisionWithNoEdgeInsideABranch_IsRefusedInsteadOfDroppingTheBranch()
    {
        var (engine, schema, instance) = Build(
            Schema("\"runB == true\"",
                """{ "id": "a-j", "from": "task-a", "to": "join", "type": "Conditional", "condition": "decision == 'ok'", "properties": {} }"""),
            new() { ["runA"] = true, ["runB"] = true });
        await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));
        ReloadFromDatabase(instance);

        var act = () => Complete(engine, instance, "task-a"); // stub emits decision 'done': no edge for it

        await act.Should().ThrowAsync<ConflictException>().WithMessage("*'done'*'task-a'*");
    }

    [Fact]
    public async Task BranchStartingWithASystemActivity_DoesNotDelayTheOtherBranchesTask()
    {
        var (engine, schema, instance) = Build(AutoFirstSchema);

        var started = await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));

        started.Status.Should().Be(WorkflowExecutionStatus.Pending, started.ErrorMessage);
        _executed.Should().BeEquivalentTo(["task-a", "task-b"], "both human tasks are open right after the fork");
        instance.ActiveBranchActivities.Should().OnlyContain(b => b.Status == "Running");
    }

    [Fact]
    public async Task SkippedFork_AfterJoinHop_GoesThroughRedirectorsAndCarriesCompletedBy()
    {
        var redirector = Substitute.For<INextActivityRedirector>();
        redirector.RedirectAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<string>(), Arg.Any<ActivityDefinition>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<ActivityDefinition>(2).Id == "review"
                ? ci.Arg<WorkflowExecutionContext>().Schema.Activities.First(a => a.Id == "end")
                : ci.ArgAt<ActivityDefinition>(2));
        var (engine, schema, instance) = Build(SkipAfterTaskSchema, redirectors: [redirector]);
        await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));
        ReloadFromDatabase(instance);

        var result = await Complete(engine, instance, "task-pre");

        await redirector.Received().RedirectAsync(Arg.Any<WorkflowExecutionContext>(), "join",
            Arg.Is<ActivityDefinition>(a => a.Id == "review"), Arg.Any<CancellationToken>());
        result.Status.Should().Be(WorkflowExecutionStatus.Completed, "the redirector sent the hop after the join to 'end'");
        _outbox.Received().Publish(Arg.Is<WorkflowTransitionedIntegrationEvent>(e =>
            e.SourceActivityId == "fork" && e.DestinationActivityId == "end" && e.CompletedBy == "bob"),
            Arg.Any<string?>(), Arg.Any<Dictionary<string, string>?>());
    }

    [Fact]
    public async Task RealJoin_AfterJoinHop_GoesThroughRedirectorsAndCarriesCompletedBy()
    {
        var redirector = Substitute.For<INextActivityRedirector>();
        redirector.RedirectAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<string>(), Arg.Any<ActivityDefinition>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<ActivityDefinition>(2).Id == "end"
                ? ci.Arg<WorkflowExecutionContext>().Schema.Activities.First(a => a.Id == "task-b") // redirect to a human task
                : ci.ArgAt<ActivityDefinition>(2));
        var (engine, schema, instance) = Build(Schema("\"runB == true\""),
            new() { ["runA"] = true, ["runB"] = false }, [redirector]);
        await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));
        ReloadFromDatabase(instance);

        var result = await Complete(engine, instance, "task-a");

        await redirector.Received().RedirectAsync(Arg.Any<WorkflowExecutionContext>(), "join",
            Arg.Is<ActivityDefinition>(a => a.Id == "end"), Arg.Any<CancellationToken>());
        // The branch hop into the join carries the actor who completed the task.
        _outbox.Received().Publish(Arg.Is<WorkflowTransitionedIntegrationEvent>(e =>
            e.SourceActivityId == "task-a" && e.DestinationActivityId == "join" && e.CompletedBy == "bob"),
            Arg.Any<string?>(), Arg.Any<Dictionary<string, string>?>());
        result.Status.Should().Be(WorkflowExecutionStatus.Pending, "the hop after the join was redirected to a task");
        instance.CurrentActivityId.Should().Be("task-b");
        _outbox.Received().Publish(Arg.Is<WorkflowTransitionedIntegrationEvent>(e =>
            e.SourceActivityId == "join" && e.DestinationActivityId == "task-b" && e.CompletedBy == "bob"),
            Arg.Any<string?>(), Arg.Any<Dictionary<string, string>?>());
    }

    [Fact]
    public async Task ForkHops_FirstBranchStartCarriesTheActor_SiblingStartDoesNot()
    {
        var (engine, schema, instance) = Build(SkipAfterTaskSchema.Replace("never == true", "always == true"),
            new() { ["always"] = true });
        await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));
        ReloadFromDatabase(instance);

        await Complete(engine, instance, "task-pre");

        _outbox.Received().Publish(Arg.Is<WorkflowTransitionedIntegrationEvent>(e =>
            e.SourceActivityId == "fork" && e.DestinationActivityId == "task-a" && e.CompletedBy == "bob"), Arg.Any<string?>(), Arg.Any<Dictionary<string, string>?>());
        _outbox.Received().Publish(Arg.Is<WorkflowTransitionedIntegrationEvent>(e =>
            e.SourceActivityId == "task-a" && e.DestinationActivityId == "task-b" && string.IsNullOrEmpty(e.CompletedBy)),
            Arg.Any<string?>(), Arg.Any<Dictionary<string, string>?>());
    }

    [Fact]
    public async Task SkippedFork_WritesAZeroBranchJoinOutput_SoNothingStaleSurvives()
    {
        var (engine, schema, instance) = Build(SkipAfterTaskSchema,
            new() { ["lastJoinResult"] = "stale", ["fork_fork"] = "stale", ["branchIds"] = new List<string> { "a" }, ["fork_fork_branches"] = "stale" });
        await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));
        ReloadFromDatabase(instance);

        var result = await Complete(engine, instance, "task-pre");

        result.Status.Should().Be(WorkflowExecutionStatus.Pending, result.ErrorMessage);
        instance.CurrentActivityId.Should().Be("review");
        instance.Variables["completedBranches"].Should().Be(0);
        instance.Variables["totalBranches"].Should().Be(0);
        instance.Variables["lastJoinResult"].Should().BeOfType<Dictionary<string, object>>()
            .Which["completedBranches"].Should().Be(0);
        instance.Variables["fork_fork"].Should().BeNull();
        instance.Variables["fork_fork_branches"].Should().BeNull();
        ((List<string>)instance.Variables["branchIds"]).Should().BeEmpty();
        var serialise = () => JsonSerializer.Serialize(instance.Variables, Column);
        serialise.Should().NotThrow();
    }

    [Fact]
    public async Task ForkSkippedTwiceInOneRun_FailsTheWorkflowInsteadOfLoopingForever()
    {
        var (engine, schema, instance) = Build(SystemOnlyLoopSchema);

        var result = await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));

        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain("'fork'").And.Contain("loop");
        instance.Status.Should().Be(WorkflowStatus.Failed);
    }

    [Fact]
    public async Task SiblingBranchSystemActivityFails_TheInstanceEndsFailed_NotRunning()
    {
        var (engine, schema, instance) = Build(FailingSiblingSchema);

        var result = await engine.ExecuteWorkflowAsync(schema, instance, schema.Activities.First(a => a.Id == "start"));

        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain("boom");
        instance.Status.Should().Be(WorkflowStatus.Failed);
    }

    private sealed class RecordingHumanStub(List<string> executed) : IWorkflowActivity
    {
        public string ActivityType => ActivityTypes.TaskActivity;
        public string Name => "stub";
        public string Description => "stub";

        public Task<ActivityResult> ExecuteAsync(ActivityContext context, CancellationToken cancellationToken = default)
        {
            executed.Add(context.ActivityId);
            return Task.FromResult(ActivityResult.Pending());
        }

        public Task<ActivityResult> ResumeAsync(ActivityContext context, Dictionary<string, object> resumeInput,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ActivityResult.Success(new Dictionary<string, object> { ["decision"] = resumeInput["decisionTaken"] }));

        public Task<ValidationResult> ValidateAsync(ActivityContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(ValidationResult.Success());
    }

    private sealed class AutoStub(bool fail = false) : IWorkflowActivity
    {
        public string ActivityType => "AutoStub";
        public string Name => "auto";
        public string Description => "auto";

        public Task<ActivityResult> ExecuteAsync(ActivityContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(fail ? ActivityResult.Failed("boom") : ActivityResult.Success(new Dictionary<string, object>()));

        public Task<ActivityResult> ResumeAsync(ActivityContext context, Dictionary<string, object> resumeInput,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ActivityResult.Success(new Dictionary<string, object>()));

        public Task<ValidationResult> ValidateAsync(ActivityContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(ValidationResult.Success());
    }
}
