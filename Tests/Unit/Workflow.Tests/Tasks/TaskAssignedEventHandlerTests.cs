using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shared.Time;
using Workflow.Data;
using Workflow.Data.Repository;
using Workflow.Tasks.EventHandlers;
using Workflow.Tasks.Models;
using Workflow.Workflow.Events;
using Workflow.Workflow.Models;
using Xunit;

namespace Workflow.Tests.Tasks;

/// <summary>
/// Pins what the handler does on EVERY live assignment: the instance's existing pending task (the previous step)
/// is archived as "Reassigned" and a new pending task is created for the new step.
/// </summary>
public class TaskAssignedEventHandlerTests : IDisposable
{
    private readonly WorkflowDbContext _db = new(new DbContextOptionsBuilder<WorkflowDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => _db.Dispose();

    private readonly IAssignmentRepository _repo = Substitute.For<IAssignmentRepository>();
    private readonly IPublishEndpoint _publish = Substitute.For<IPublishEndpoint>();
    private readonly ILogger<TaskAssignedEventHandler> _logger = Substitute.For<ILogger<TaskAssignedEventHandler>>();
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly Guid _correlationId = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0);

    private TaskAssignedEventHandler Handler()
    {
        var dates = Substitute.For<IDateTimeProvider>();
        dates.ApplicationNow.Returns(Now);
        return Create(dates);
    }

    private TaskAssignedEventHandler Create(IDateTimeProvider dates) =>
        new(_repo, _db, _publish, dates, _logger);

    private TaskAssignedEvent Event(string activityId, string taskName) =>
        new(_correlationId, taskName, "bob", "1", Now, _instanceId, activityId);

    private PendingTask Pending(string activityId, string taskName) =>
        PendingTask.Create(_correlationId, taskName, "alice", "1", Now.AddHours(-1), _instanceId, activityId);

    [Fact]
    public async Task NewTaskAfterTheStepBeforeIsDone_ArchivesThePreviousTaskAsReassigned_AndCreatesTheNewOne()
    {
        var previous = Pending("step-1", "Step 1");
        _repo.GetPendingTaskByWorkflowInstanceIdAsync(_instanceId, Arg.Any<CancellationToken>()).Returns(previous);

        await Handler().Handle(Event("step-2", "Step 2"), CancellationToken.None);

        await _repo.Received(1).AddCompletedTaskAsync(
            Arg.Is<CompletedTask>(c => c.ActionTaken == "Reassigned" && c.ActivityId == "step-1"), Arg.Any<CancellationToken>());
        await _repo.Received(1).RemovePendingTaskAsync(previous, Arg.Any<CancellationToken>());
        await _repo.Received(1).AddTaskAsync(
            Arg.Is<PendingTask>(t => t.ActivityId == "step-2" && t.TaskName == "Step 2" && t.WorkflowInstanceId == _instanceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RouteBackOrReassignToTheSameActivity_StillArchivesTheOldTaskAndCreatesANewOne()
    {
        var previous = Pending("step-1", "Step 1");
        _repo.GetPendingTaskByWorkflowInstanceIdAsync(_instanceId, Arg.Any<CancellationToken>()).Returns(previous);

        await Handler().Handle(Event("step-1", "Step 1"), CancellationToken.None);

        await _repo.Received(1).AddCompletedTaskAsync(
            Arg.Is<CompletedTask>(c => c.ActionTaken == "Reassigned"), Arg.Any<CancellationToken>());
        await _repo.Received(1).RemovePendingTaskAsync(previous, Arg.Any<CancellationToken>());
        await _repo.Received(1).AddTaskAsync(Arg.Is<PendingTask>(t => t.ActivityId == "step-1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoExistingTask_JustCreatesTheNewOne()
    {
        _repo.GetPendingTaskByWorkflowInstanceIdAsync(_instanceId, Arg.Any<CancellationToken>()).Returns((PendingTask?)null);

        await Handler().Handle(Event("step-1", "Step 1"), CancellationToken.None);

        await _repo.DidNotReceiveWithAnyArgs().AddCompletedTaskAsync(default!, default);
        await _repo.DidNotReceiveWithAnyArgs().RemovePendingTaskAsync(default!, default);
        await _repo.Received(1).AddTaskAsync(Arg.Any<PendingTask>(), Arg.Any<CancellationToken>());
    }

    // ── parallel branches (Fork) ──────────────────────────────────────────

    private void InstanceInParallelMode(params string[] branchActivityIds)
    {
        var instance = WorkflowInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "wf", null, "tester");
        instance.Id = _instanceId;
        foreach (var activityId in branchActivityIds)
            instance.AddBranchActivity(new BranchActivityState { ForkId = "fork", BranchId = activityId, ActivityId = activityId });
        _db.WorkflowInstances.Add(instance);
        _db.SaveChanges();
    }

    private void PendingTasksAre(params PendingTask[] tasks) =>
        _repo.GetPendingTasksByWorkflowInstanceIdAsync(_instanceId, Arg.Any<CancellationToken>()).Returns(tasks.ToList());

    [Fact]
    public async Task TwoBranchTasks_BothStayPending_TheSecondDoesNotArchiveTheFirst()
    {
        InstanceInParallelMode("task-a", "task-b");
        PendingTasksAre(Pending("task-a", "Task A"));

        await Handler().Handle(Event("task-b", "Task B"), CancellationToken.None);

        await _repo.DidNotReceiveWithAnyArgs().AddCompletedTaskAsync(default!, default);
        await _repo.DidNotReceiveWithAnyArgs().RemovePendingTaskAsync(default!, default);
        await _repo.Received(1).AddTaskAsync(Arg.Is<PendingTask>(t => t.ActivityId == "task-b"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OtherBranchesAssignee_NeverBecomesThePreviousAssignee()
    {
        InstanceInParallelMode("task-a", "task-b");
        PendingTasksAre(Pending("task-a", "Task A")); // assigned to alice

        await Handler().Handle(Event("task-b", "Task B"), CancellationToken.None);

        await _publish.Received(1).Publish(
            Arg.Is<Shared.Messaging.Events.TaskAssignedIntegrationEvent>(e => e.CompletedBy == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InParallelMode_ReassigningTheSameBranchActivity_StillArchivesItsOldTask_ButNotTheOtherBranchs()
    {
        InstanceInParallelMode("task-a", "task-b");
        var taskA = Pending("task-a", "Task A");
        var taskB = Pending("task-b", "Task B");
        PendingTasksAre(taskA, taskB);

        await Handler().Handle(Event("task-a", "Task A"), CancellationToken.None);

        await _repo.Received(1).RemovePendingTaskAsync(taskA, Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().RemovePendingTaskAsync(taskB, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InParallelMode_AStrayTaskOutsideTheActiveBranches_IsStillArchived_AsThePreviousAssignee()
    {
        InstanceInParallelMode("task-a", "task-b");
        var stray = Pending("before-the-fork", "Before");
        var taskB = Pending("task-b", "Task B");
        PendingTasksAre(stray, taskB);

        await Handler().Handle(Event("task-a", "Task A"), CancellationToken.None);

        await _repo.Received(1).RemovePendingTaskAsync(stray, Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().RemovePendingTaskAsync(taskB, Arg.Any<CancellationToken>());
        await _publish.Received(1).Publish(
            Arg.Is<Shared.Messaging.Events.TaskAssignedIntegrationEvent>(e => e.CompletedBy == "alice"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnInstanceWithNoActiveBranches_ArchivesExactlyAsBefore_AndNeverListsAllPendingTasks()
    {
        InstanceInParallelMode(); // tracked, but not in parallel mode
        var previous = Pending("step-1", "Step 1");
        _repo.GetPendingTaskByWorkflowInstanceIdAsync(_instanceId, Arg.Any<CancellationToken>()).Returns(previous);

        await Handler().Handle(Event("step-2", "Step 2"), CancellationToken.None);

        await _repo.Received(1).RemovePendingTaskAsync(previous, Arg.Any<CancellationToken>());
        await _repo.DidNotReceiveWithAnyArgs().GetPendingTasksByWorkflowInstanceIdAsync(default, default);
    }

    /// <summary>Not tracked in this DbContext (e.g. a different scope): the stored ActiveBranchActivities decide.</summary>
    [Fact]
    public async Task UntrackedInstance_FallsBackToTheStoredBranches()
    {
        InstanceInParallelMode("task-a", "task-b");
        _db.ChangeTracker.Clear();
        PendingTasksAre(Pending("task-a", "Task A"));

        await Handler().Handle(Event("task-b", "Task B"), CancellationToken.None);

        await _repo.DidNotReceiveWithAnyArgs().RemovePendingTaskAsync(default!, default);
        await _repo.Received(1).AddTaskAsync(Arg.Is<PendingTask>(t => t.ActivityId == "task-b"), Arg.Any<CancellationToken>());
    }

    /// <summary>A failed branch-state read fails the assignment (and so rolls it back); nothing is archived or created.</summary>
    [Fact]
    public async Task WhenTheBranchesCannotBeRead_TheAssignmentFails_AndNothingIsTouched()
    {
        _db.Dispose(); // every read now throws
        PendingTasksAre(Pending("task-a", "Task A"), Pending("task-b", "Task B"));

        var act = () => Handler().Handle(Event("task-b", "Task B"), CancellationToken.None);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        await _repo.DidNotReceiveWithAnyArgs().AddCompletedTaskAsync(default!, default);
        await _repo.DidNotReceiveWithAnyArgs().RemovePendingTaskAsync(default!, default);
        await _repo.DidNotReceiveWithAnyArgs().AddTaskAsync(default!, default);
    }
}
