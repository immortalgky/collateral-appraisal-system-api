using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shared.Exceptions;
using Workflow.Data;
using Workflow.Data.Repository;
using Workflow.Tasks.Models;
using Workflow.Workflow.Features.MigrateInstances;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Workflow.Workflow.Versioning;
using Workflow.Workflow.Versioning.SchemaDiffing;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>
/// A manual remap must move the whole "where is this instance" triple — instance.CurrentActivityId, the
/// open PendingTask and the open ActivityExecution — or the task can never be completed afterwards
/// (the resume check compares CurrentActivityId with the task's activity id).
/// </summary>
public class MigrateInstancesCommandHandlerTests : IDisposable
{
    private readonly WorkflowDbContext _dbContext;
    private readonly IWorkflowDefinitionVersionRepository _versions = Substitute.For<IWorkflowDefinitionVersionRepository>();
    private readonly IWorkflowInstanceRepository _instances = Substitute.For<IWorkflowInstanceRepository>();
    private readonly IWorkflowPersistenceService _persistence = Substitute.For<IWorkflowPersistenceService>();
    private readonly IInstanceImpactAnalyzer _analyzer = Substitute.For<IInstanceImpactAnalyzer>();
    private readonly MigrateInstancesCommandHandler _handler;

    private readonly Guid _definitionId = Guid.NewGuid();
    private readonly Guid _oldVersionId = Guid.NewGuid();
    private readonly WorkflowDefinitionVersion _target;

    public MigrateInstancesCommandHandlerTests()
    {
        var options = new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _dbContext = new WorkflowDbContext(options);

        _target = WorkflowDefinitionVersion.Create(_definitionId, 2, "wf", "d", "{}", "c", "alice");
        _target.Publish("alice");
        _versions.GetByIdAsync(_target.Id, Arg.Any<CancellationToken>()).Returns(_target);

        var targetSchema = new WorkflowSchema
        {
            Id = "wf", Name = "wf",
            Activities =
            [
                new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity }, // no flag: typed start rule
                new ActivityDefinition
                {
                    Id = "review-v2", Type = ActivityTypes.TaskActivity, Name = "Review v2",
                    Properties = new Dictionary<string, object> { ["activityName"] = "Review (v2)" }
                },
                new ActivityDefinition { Id = "approval-v2", Type = ActivityTypes.ApprovalActivity, Name = "Approval v2" },
                new ActivityDefinition { Id = "shared", Type = ActivityTypes.TaskActivity }, // was an Approval in the source
                new ActivityDefinition { Id = "fanout-v2", Type = ActivityTypes.FanOutTaskActivity },
                new ActivityDefinition { Id = "await-v2", Type = ActivityTypes.AwaitSignalActivity },
                new ActivityDefinition { Id = "named", Type = ActivityTypes.TaskActivity, Properties = new() { ["activityName"] = "New name" } },
                new ActivityDefinition { Id = "meeting-v2", Type = ActivityTypes.MeetingActivity },
                new ActivityDefinition { Id = "stop", Type = ActivityTypes.EndActivity, Name = "Stop" }, // End by type, no flag
                new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, Name = "End", IsEndActivity = true }
            ],
            Transitions =
            [
                new TransitionDefinition { Id = "t1", From = "start", To = "review-v2" },
                new TransitionDefinition { Id = "t2", From = "review-v2", To = "end" }
            ]
        };
        var sourceSchema = new WorkflowSchema
        {
            Id = "wf", Name = "wf",
            Activities =
            [
                new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
                new ActivityDefinition
                {
                    Id = "review-v1", Type = ActivityTypes.TaskActivity,
                    Properties = new Dictionary<string, object> { ["activityName"] = "Review (v1)" }
                },
                new ActivityDefinition { Id = "review-v2", Type = ActivityTypes.TaskActivity, Properties = new() { ["activityName"] = "Review (v2)" } },
                new ActivityDefinition { Id = "shared", Type = ActivityTypes.ApprovalActivity },
                new ActivityDefinition { Id = "approval-v1", Type = ActivityTypes.ApprovalActivity },
                new ActivityDefinition { Id = "fanout-v1", Type = ActivityTypes.FanOutTaskActivity },
                new ActivityDefinition { Id = "await-v1", Type = ActivityTypes.AwaitSignalActivity },
                new ActivityDefinition { Id = "named", Type = ActivityTypes.TaskActivity, Properties = new() { ["activityName"] = "Old name" } },
                new ActivityDefinition { Id = "meeting-v1", Type = ActivityTypes.MeetingActivity },
                new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
            ]
        };
        _persistence.GetSchemaByVersionIdAsync(_target.Id, Arg.Any<CancellationToken>()).Returns(targetSchema);
        _persistence.GetSchemaByVersionIdAsync(_oldVersionId, Arg.Any<CancellationToken>()).Returns(sourceSchema);

        // Explicit "everything is Safe"; tests that need Unsafe use the real analyzer.
        _analyzer.ClassifyActivities(Arg.Any<IEnumerable<string>>(), Arg.Any<WorkflowSchema>(),
                Arg.Any<IReadOnlyList<global::Workflow.Workflow.Models.BreakingChange>>())
            .Returns(ci => ci.Arg<IEnumerable<string>>().Distinct()
                .ToDictionary(a => a, _ => InstanceImpactClassification.Safe));

        _handler = new MigrateInstancesCommandHandler(_versions, _instances, _persistence, _analyzer, new WorkflowSchemaDiffer(),
            _dbContext, Substitute.For<ILogger<MigrateInstancesCommandHandler>>());
    }

    public void Dispose() => _dbContext.Dispose();

    private MigrateInstancesCommand Command(Guid[] safe, Dictionary<Guid, string>? remaps = null, Guid? target = null) =>
        new(_definitionId, target ?? _target.Id, safe, remaps ?? new Dictionary<Guid, string>(), "migrator");

    private WorkflowInstance SuspendedInstanceAt(string activityId, Guid? versionId = null)
    {
        var instance = WorkflowInstance.Create(_definitionId, versionId ?? _oldVersionId, "wf", Guid.NewGuid().ToString(), "tester");
        instance.SetCurrentActivity(activityId, "bob");
        instance.UpdateStatus(WorkflowStatus.Suspended, "Waiting");
        _instances.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        return instance;
    }

    [Theory]
    [InlineData("review-v1", "review-v2")]   // plain task
    [InlineData("approval-v1", "approval-v2")]
    [InlineData("fanout-v1", "fanout-v2")]
    [InlineData("await-v1", "await-v2")]
    [InlineData("meeting-v1", "meeting-v2")]
    [InlineData("review-v1", "does-not-exist")]
    public async Task ManualRemap_ToAnotherActivity_IsNeverSupported(string source, string target)
    {
        var instance = SuspendedInstanceAt(source);

        var response = await _handler.Handle(
            Command([], new Dictionary<Guid, string> { [instance.Id] = target }),
            TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.FailedCount.Should().Be(1);
        response.Results.Single().Error.Should().Contain("not supported").And.Contain("pin the instance");
        instance.CurrentActivityId.Should().Be(source);
        instance.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    [Fact]
    public async Task ManualRemap_ToAnotherActivityOfATaskInsideABranch_IsAlsoRefused()
    {
        var instance = SuspendedInstanceAt("review-v1");
        instance.AddBranchActivity(new BranchActivityState { ForkId = "fork", BranchId = "a", ActivityId = "review-v1" });

        var response = await _handler.Handle(
            Command([], new Dictionary<Guid, string> { [instance.Id] = "review-v2" }),
            TestContext.Current.CancellationToken);

        response.FailedCount.Should().Be(1);
        instance.CurrentActivityId.Should().Be("review-v1");
    }

    [Fact]
    public async Task SafePath_RefusesAnInstanceInsideAParallelForkJoinSection()
    {
        var instance = SuspendedInstanceAt("review-v2"); // would be migratable if it were not inside a fork
        instance.AddBranchActivity(new BranchActivityState { ForkId = "fork", BranchId = "a", ActivityId = "review-v2" });
        instance.AddBranchActivity(new BranchActivityState { ForkId = "fork", BranchId = "b", ActivityId = "other-branch-task" });

        var response = await _handler.Handle(Command([instance.Id]), TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.Results.Single().Error.Should().Contain("parallel").And.Contain("pin the instance");
        instance.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    /// <summary>A remap to the instance's OWN id is just "migrate this one": same checks, same outcome as a safe one.</summary>
    [Fact]
    public async Task ManualRemap_ToTheOwnId_MigratesLikeASafeOne()
    {
        var instance = SuspendedInstanceAt("review-v2");

        var response = await _handler.Handle(
            Command([], new Dictionary<Guid, string> { [instance.Id] = "review-v2" }),
            TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(1);
        instance.WorkflowDefinitionVersionId.Should().Be(_target.Id);
        instance.CurrentActivityId.Should().Be("review-v2");
    }

    /// <summary>The open task is named after the activity; a changed effective name would strand it.</summary>
    [Fact]
    public async Task SafePath_RefusesWhenTheActivitysEffectiveNameChanged()
    {
        var instance = SuspendedInstanceAt("named");

        var response = await _handler.Handle(Command([instance.Id]), TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.Results.Single().Error.Should().Contain("name changed").And.Contain("'Old name' -> 'New name'");
        instance.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    [Fact]
    public async Task SameIdRemap_StillRefusesAnActivityThatChangedType()
    {
        var instance = SuspendedInstanceAt("shared"); // Approval in the source, Task in the target

        var response = await _handler.Handle(
            Command([], new Dictionary<Guid, string> { [instance.Id] = "shared" }),
            TestContext.Current.CancellationToken);

        response.Results.Single().Error.Should().Contain("the type must match");
    }

    /// <summary>v6 drops the 'approve' edge out of review-v2; returns (handler with the REAL analyzer, instance at review-v2 on the old version, v6).</summary>
    private (MigrateInstancesCommandHandler Handler, WorkflowInstance Instance, WorkflowDefinitionVersion V6, Guid SourceId) UnsafeSetup()
    {
        var sourceId = Guid.NewGuid();
        var sourceSchema = new WorkflowSchema
        {
            Id = "wf", Name = "wf",
            Activities =
            [
                new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
                new ActivityDefinition { Id = "review-v2", Type = ActivityTypes.TaskActivity },
                new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
            ],
            Transitions =
            [
                new TransitionDefinition { Id = "t1", From = "start", To = "review-v2" },
                new TransitionDefinition { Id = "approve", From = "review-v2", To = "end", Type = TransitionType.Conditional, Condition = "decision == 'approve'" }
            ]
        };
        var v6 = WorkflowDefinitionVersion.Create(_definitionId, 6, "wf", "d", "{}", "c", "alice");
        v6.Publish("alice");
        _versions.GetByIdAsync(v6.Id, Arg.Any<CancellationToken>()).Returns(v6);
        var v6Schema = new WorkflowSchema
        {
            Id = "wf", Name = "wf",
            Activities = sourceSchema.Activities.ToList(),
            Transitions = [new TransitionDefinition { Id = "t1", From = "start", To = "review-v2" }] // 'approve' edge gone
        };
        _persistence.GetSchemaByVersionIdAsync(sourceId, Arg.Any<CancellationToken>()).Returns(sourceSchema);
        _persistence.GetSchemaByVersionIdAsync(v6.Id, Arg.Any<CancellationToken>()).Returns(v6Schema);
        var instance = SuspendedInstanceAt("review-v2", sourceId);
        var handler = new MigrateInstancesCommandHandler(_versions, _instances, _persistence, new InstanceImpactAnalyzer(),
            new WorkflowSchemaDiffer(), _dbContext, Substitute.For<ILogger<MigrateInstancesCommandHandler>>());
        return (handler, instance, v6, sourceId);
    }

    /// <summary>A stale client that still sends the instance as "safe" is refused server-side.</summary>
    [Fact]
    public async Task SafePath_ReclassifiesServerSide_AndRefusesAnUnsafeInstance()
    {
        var (handler, instance, v6, sourceId) = UnsafeSetup();

        var response = await handler.Handle(Command([instance.Id], target: v6.Id), TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.Results.Single().Error.Should().Contain("Unsafe").And.Contain("pin the instance");
        instance.WorkflowDefinitionVersionId.Should().Be(sourceId);
    }

    /// <summary>A "remap" to the instance's OWN id is not an escape hatch from the Unsafe check.</summary>
    [Fact]
    public async Task ManualRemapToTheOwnId_StillGoesThroughTheUnsafeCheck()
    {
        var (handler, instance, v6, sourceId) = UnsafeSetup();

        var response = await handler.Handle(
            Command([], new Dictionary<Guid, string> { [instance.Id] = "review-v2" }, v6.Id),
            TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.Results.Single().Error.Should().Contain("Unsafe");
        instance.WorkflowDefinitionVersionId.Should().Be(sourceId);
    }

    [Fact]
    public async Task AnInstanceOfAnotherDefinition_IsRefused()
    {
        var foreign = WorkflowInstance.Create(Guid.NewGuid(), _oldVersionId, "wf", Guid.NewGuid().ToString(), "tester");
        foreign.SetCurrentActivity("review-v2", "bob");
        foreign.UpdateStatus(WorkflowStatus.Suspended, "Waiting");
        _instances.GetByIdAsync(foreign.Id, Arg.Any<CancellationToken>()).Returns(foreign);

        var response = await _handler.Handle(Command([foreign.Id]), TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.Results.Single().Error.Should().Contain("different workflow definition");
        foreign.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    /// <summary>One batch (100) loses an optimistic-concurrency race: it fails as a unit, the next batch still commits, no 500.</summary>
    [Fact]
    public async Task AConcurrencyConflictInOneBatch_FailsThatBatchOnly()
    {
        var instances = Enumerable.Range(0, 101).Select(_ => SuspendedInstanceAt("review-v2")).ToList();
        var calls = 0;
        _instances.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            ++calls == 1 ? throw new DbUpdateConcurrencyException("lost the race") : System.Threading.Tasks.Task.CompletedTask);

        var response = await _handler.Handle(Command(instances.Select(i => i.Id).ToArray()), TestContext.Current.CancellationToken);

        response.Results.Should().HaveCount(101);
        response.FailedCount.Should().Be(100);
        response.MigratedCount.Should().Be(1);
        response.Results.Count(r => r.Error?.Contains("changed concurrently") == true).Should().Be(100);
    }

    [Fact]
    public async Task SafePath_RefusesWhenTheSourceSchemaIsMissing()
    {
        var missing = Guid.NewGuid(); // _persistence returns null for it
        var instance = SuspendedInstanceAt("review-v2", missing);

        var response = await _handler.Handle(Command([instance.Id]), TestContext.Current.CancellationToken);

        response.Results.Single().Error.Should().Contain("missing or unreadable");
    }

    [Fact]
    public async Task SafePath_RefusesWhenTheSameIdChangedType()
    {
        var instance = SuspendedInstanceAt("shared"); // Approval in the source, Task in the target

        var response = await _handler.Handle(Command([instance.Id]), TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.Results.Single().Error.Should().Contain("the type must match");
    }

    [Fact]
    public async Task SafePath_RefusesWhenTheSourceActivityCannotBeFound()
    {
        var orphan = SuspendedInstanceAt("stop"); // exists in the target schema but not in the instance's own version

        var response = await _handler.Handle(Command([orphan.Id]), TestContext.Current.CancellationToken);

        response.Results.Single().Error.Should().Contain("Cannot verify");
        orphan.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    [Fact]
    public async Task SafeMigrationWithoutRemap_LeavesTasksAlone()
    {
        var instance = SuspendedInstanceAt("review-v2");

        var response = await _handler.Handle(Command([instance.Id]), TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(1);
        instance.WorkflowDefinitionVersionId.Should().Be(_target.Id);
        instance.CurrentActivityId.Should().Be("review-v2");
    }

    [Fact]
    public async Task SafeInstance_WhoseCurrentActivityIsMissingFromTarget_FailsWithAClearMessage()
    {
        var instance = SuspendedInstanceAt("review-v1"); // not in the v2 schema, and no remap given

        var response = await _handler.Handle(Command([instance.Id]), TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(0);
        response.FailedCount.Should().Be(1);
        response.Results.Single().Error.Should().Be(
            "Current activity 'review-v1' does not exist in the target version; remapping to another activity is not supported, pin the instance instead");
        instance.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    [Fact]
    public async Task OneBadInstance_DoesNotAffectTheOthers_AndAlreadyMigratedIsSkipped()
    {
        var good = SuspendedInstanceAt("review-v2");
        var completed = SuspendedInstanceAt("review-v1");
        completed.UpdateStatus(WorkflowStatus.Completed);
        var alreadyThere = SuspendedInstanceAt("review-v2", _target.Id);
        var missing = Guid.NewGuid();

        var response = await _handler.Handle(
            Command([completed.Id, alreadyThere.Id, missing], new Dictionary<Guid, string> { [good.Id] = "review-v2" }),
            TestContext.Current.CancellationToken);

        response.MigratedCount.Should().Be(1);
        response.FailedCount.Should().Be(2);
        response.SkippedCount.Should().Be(1);
        response.Results.Should().HaveCount(4);
        response.Results.Single(r => r.InstanceId == good.Id).Success.Should().BeTrue();
        response.Results.Single(r => r.InstanceId == completed.Id).Error.Should().Contain("not in flight");
        response.Results.Single(r => r.InstanceId == missing).Error.Should().Be("Instance not found");
        var skipped = response.Results.Single(r => r.InstanceId == alreadyThere.Id);
        skipped.Skipped.Should().BeTrue();
        skipped.Success.Should().BeFalse();

        good.WorkflowDefinitionVersionId.Should().Be(_target.Id);
        good.CurrentActivityId.Should().Be("review-v2");
        completed.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    [Fact]
    public async Task TargetNotPublished_IsRefusedWith409()
    {
        var draft = WorkflowDefinitionVersion.Create(_definitionId, 3, "wf", "d", "{}", "c", "alice");
        _versions.GetByIdAsync(draft.Id, Arg.Any<CancellationToken>()).Returns(draft);
        var instance = SuspendedInstanceAt("review-v2");

        var act = () => _handler.Handle(Command([instance.Id], target: draft.Id), TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<ConflictException>()).WithMessage("*must be Published*Draft*");
        instance.WorkflowDefinitionVersionId.Should().Be(_oldVersionId);
    }

    [Fact]
    public async Task UnknownTarget_Is404()
    {
        var act = () => _handler.Handle(Command([], target: Guid.NewGuid()), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
