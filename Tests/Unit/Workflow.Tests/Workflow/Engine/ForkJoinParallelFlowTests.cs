using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shared.Data.Outbox;
using Shared.Time;
using Workflow.Sla.Services;
using Workflow.Workflow.Activities;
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
/// Whole parallel path with the REAL engine, FlowControlManager, lifecycle/state managers and the real
/// Start/Fork/Join/End activities. Only the human task is a stub (pending on execute, completes on resume),
/// and between turns the instance goes through the same JSON conversion EF applies to its columns.
/// </summary>
public class ForkJoinParallelFlowTests
{
    private const string Schema = """
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "fork", "name": "fork", "type": "ForkActivity",
              "properties": { "forkType": "all", "branches": [ { "id": "a", "name": "A" }, { "id": "b", "name": "B" } ] } },
            { "id": "task-a", "name": "task-a", "type": "TaskActivity", "properties": {} },
            { "id": "task-b", "name": "task-b", "type": "TaskActivity", "properties": {} },
            { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "all" } },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-f", "from": "start", "to": "fork", "type": "Normal", "properties": {} },
            { "id": "f-a", "from": "fork", "to": "task-a", "type": "Normal", "properties": { "branchId": "a" } },
            { "id": "f-b", "from": "fork", "to": "task-b", "type": "Normal", "properties": { "branchId": "b" } },
            { "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} },
            { "id": "b-j", "from": "task-b", "to": "join", "type": "Normal", "properties": {} },
            { "id": "j-e", "from": "join", "to": "end", "type": "Normal", "properties": {} }
          ] }
        """;

    private static readonly JsonSerializerOptions Column = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly WorkflowSchema _schema =
        JsonSerializer.Deserialize<WorkflowSchema>(Schema, WorkflowDefinitionSeedHelper.EngineJsonOptions)!;
    private readonly WorkflowInstance _instance =
        WorkflowInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "wf", "corr", "alice");
    private readonly WorkflowEngine _engine;

    public ForkJoinParallelFlowTests()
    {
        var persistence = Substitute.For<IWorkflowPersistenceService>();
        persistence.GetWorkflowInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_instance);
        persistence.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_schema);

        var dates = Substitute.For<IDateTimeProvider>();
        dates.ApplicationNow.Returns(new DateTime(2026, 12, 2, 12, 0, 0));
        dates.Now.Returns(new DateTime(2026, 12, 2, 12, 0, 0));

        var stateManager = new WorkflowStateManager(persistence, NullLogger<WorkflowStateManager>.Instance);
        var lifecycle = new WorkflowLifecycleManager(stateManager, Substitute.For<ISlaCalculator>(),
            Substitute.For<IIntegrationEventOutbox>(), dates, NullLogger<WorkflowLifecycleManager>.Instance);

        var realFactory = new WorkflowActivityFactory(new NoDependenciesServiceProvider());
        var factory = Substitute.For<IWorkflowActivityFactory>();
        factory.CreateActivity(Arg.Any<string>()).Returns(ci =>
            ci.Arg<string>() == ActivityTypes.TaskActivity ? new HumanTaskStub() : realFactory.CreateActivity(ci.Arg<string>()));

        _engine = new WorkflowEngine(factory, new FlowControlManager(NullLogger<FlowControlManager>.Instance),
            lifecycle, persistence, stateManager, Substitute.For<IWorkflowDefinitionVersionRepository>(), dates,
            [], [], NullLogger<WorkflowEngine>.Instance);
    }

    [Fact]
    public async Task StartForkTwoTasksJoinEnd_CompletingBothTasks_ReachesEnd()
    {
        var start = _schema.Activities.First(a => a.Id == "start");

        var started = await _engine.ExecuteWorkflowAsync(_schema, _instance, start);

        started.Status.Should().Be(WorkflowExecutionStatus.Pending, started.ErrorMessage);
        _instance.Status.Should().Be(WorkflowStatus.Suspended);
        _instance.ActiveBranchActivities.Should().HaveCount(2, "both branches are registered at the fork");
        ReloadFromDatabase();

        var first = await Complete("task-a");
        first.Status.Should().Be(WorkflowExecutionStatus.Pending, first.ErrorMessage);
        _instance.Status.Should().Be(WorkflowStatus.Suspended, "the join still waits for task-b");
        ReloadFromDatabase();

        var second = await Complete("task-b");

        second.Status.Should().Be(WorkflowExecutionStatus.Completed, second.ErrorMessage);
        _instance.Status.Should().Be(WorkflowStatus.Completed);
        _instance.ActiveBranchActivities.Should().BeEmpty();
        // The Variables column must still serialise after the join's outputs are merged in.
        var serialise = () => JsonSerializer.Serialize(_instance.Variables, Column);
        serialise.Should().NotThrow();
    }

    [Fact]
    public async Task BothTasksCanBeCompletedInEitherOrder()
    {
        await _engine.ExecuteWorkflowAsync(_schema, _instance, _schema.Activities.First(a => a.Id == "start"));
        ReloadFromDatabase();

        (await Complete("task-b")).Status.Should().Be(WorkflowExecutionStatus.Pending);
        ReloadFromDatabase();
        var last = await Complete("task-a");

        last.Status.Should().Be(WorkflowExecutionStatus.Completed, last.ErrorMessage);
    }

    [Fact]
    public async Task RouteBackLoopThroughTheFork_RunsTheWholeParallelPhaseAgain()
    {
        // start -> fork(a,b) -> task-a/task-b -> join -> review ; review 'again' -> fork, 'done' -> end
        var schema = JsonSerializer.Deserialize<WorkflowSchema>(LoopSchema, WorkflowDefinitionSeedHelper.EngineJsonOptions)!;
        var h = new Harness(schema, _instance);

        await h.Engine.ExecuteWorkflowAsync(schema, _instance, schema.Activities.First(a => a.Id == "start"));
        ReloadFromDatabase();
        await h.Resume("task-a", new() { ["decisionTaken"] = "done" });
        ReloadFromDatabase();
        var joined = await h.Resume("task-b", new() { ["decisionTaken"] = "done" });
        joined.Status.Should().Be(WorkflowExecutionStatus.Pending, joined.ErrorMessage);
        _instance.CurrentActivityId.Should().Be("review");
        ReloadFromDatabase();

        // review sends it back: the Fork runs again and both branches reopen
        var again = await h.Resume("review", new() { ["decisionTaken"] = "again" });
        again.Status.Should().Be(WorkflowExecutionStatus.Pending, again.ErrorMessage);
        _instance.ActiveBranchActivities.Should().HaveCount(2);
        ReloadFromDatabase();

        // one branch finishing must NOT release the join with last round's results
        var first = await h.Resume("task-a", new() { ["decisionTaken"] = "done" });
        first.Status.Should().Be(WorkflowExecutionStatus.Pending, first.ErrorMessage);
        _instance.CurrentActivityId.Should().NotBe("review");
        ReloadFromDatabase();
        var second = await h.Resume("task-b", new() { ["decisionTaken"] = "done" });
        second.Status.Should().Be(WorkflowExecutionStatus.Pending, second.ErrorMessage);
        _instance.CurrentActivityId.Should().Be("review");
        ReloadFromDatabase();

        var end = await h.Resume("review", new() { ["decisionTaken"] = "done" });
        end.Status.Should().Be(WorkflowExecutionStatus.Completed, end.ErrorMessage);
    }

    private const string LoopSchema = """
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "fork", "name": "fork", "type": "ForkActivity",
              "properties": { "forkType": "all", "branches": [ { "id": "a", "name": "A" }, { "id": "b", "name": "B" } ] } },
            { "id": "task-a", "name": "task-a", "type": "TaskActivity", "properties": {} },
            { "id": "task-b", "name": "task-b", "type": "TaskActivity", "properties": {} },
            { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "fork", "joinType": "all" } },
            { "id": "review", "name": "review", "type": "TaskActivity", "properties": {} },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-f", "from": "start", "to": "fork", "type": "Normal", "properties": {} },
            { "id": "f-a", "from": "fork", "to": "task-a", "type": "Normal", "properties": { "branchId": "a" } },
            { "id": "f-b", "from": "fork", "to": "task-b", "type": "Normal", "properties": { "branchId": "b" } },
            { "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} },
            { "id": "b-j", "from": "task-b", "to": "join", "type": "Normal", "properties": {} },
            { "id": "j-r", "from": "join", "to": "review", "type": "Normal", "properties": {} },
            { "id": "r-f", "from": "review", "to": "fork", "type": "Conditional", "condition": "decision == 'again'", "properties": {} },
            { "id": "r-e", "from": "review", "to": "end", "type": "Conditional", "condition": "decision == 'done'", "properties": {} }
          ] }
        """;

    private Task<WorkflowExecutionResult> Complete(string activityId) =>
        _engine.ResumeWorkflowAsync(_instance.Id, activityId, "bob",
            new Dictionary<string, object> { ["decisionTaken"] = "done" });

    /// <summary>EF writes Variables / ActiveBranchActivities as JSON columns; values come back as JsonElement.</summary>
    private void ReloadFromDatabase()
    {
        var variables = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(_instance.Variables, Column), Column)!;
        var branches = JsonSerializer.Deserialize<List<BranchActivityState>>(
            JsonSerializer.Serialize(_instance.ActiveBranchActivities, Column), Column)!;
        typeof(WorkflowInstance).GetProperty(nameof(WorkflowInstance.Variables))!.SetValue(_instance, variables);
        typeof(WorkflowInstance).GetProperty(nameof(WorkflowInstance.ActiveBranchActivities))!.SetValue(_instance, branches);
    }

    private sealed class HumanTaskStub : IWorkflowActivity
    {
        public string ActivityType => ActivityTypes.TaskActivity;
        public string Name => "stub";
        public string Description => "stub";

        public Task<ActivityResult> ExecuteAsync(ActivityContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(ActivityResult.Pending());

        public Task<ActivityResult> ResumeAsync(ActivityContext context, Dictionary<string, object> resumeInput,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ActivityResult.Success(new Dictionary<string, object> { ["decision"] = resumeInput["decisionTaken"] }));

        public Task<ValidationResult> ValidateAsync(ActivityContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(ValidationResult.Success());
    }

    /// <summary>Start/End/Fork/Join have no dependencies besides loggers.</summary>
    private sealed class NoDependenciesServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>)
                ? Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(serviceType.GetGenericArguments()))
                : null;
    }
}
