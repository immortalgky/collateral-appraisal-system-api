using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shared.Exceptions;
using Workflow.Data;
using Workflow.Workflow.Features.ListRunningInstances;
using Workflow.Workflow.Models;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Workflow.Workflow.Versioning;
using Workflow.Workflow.Versioning.SchemaDiffing;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>One version can pin 100k+ Suspended instances; the list endpoint must always be bounded.</summary>
public class ListRunningInstancesQueryHandlerTests : IDisposable
{
    private readonly WorkflowDbContext _db = new(new DbContextOptionsBuilder<WorkflowDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly ListRunningInstancesQueryHandler _handler;
    private readonly Guid _definitionId = Guid.NewGuid();
    private readonly WorkflowDefinitionVersion _version;
    private readonly IWorkflowPersistenceService _persistence = Substitute.For<IWorkflowPersistenceService>();

    public ListRunningInstancesQueryHandlerTests()
    {
        _version = WorkflowDefinitionVersion.Create(_definitionId, 1, "wf", "d", "{}", "c", "tester");
        _db.WorkflowDefinitionVersions.Add(_version);
        _db.SaveChanges();
        _handler = new ListRunningInstancesQueryHandler(_db, _persistence, new WorkflowSchemaDiffer(), new InstanceImpactAnalyzer());
    }

    public void Dispose() => _db.Dispose();

    private WorkflowInstance Seed(WorkflowStatus status, Guid? versionId = null, string activity = "review")
    {
        var instance = WorkflowInstance.Create(_definitionId, versionId ?? _version.Id, "wf", null, "tester");
        instance.SetCurrentActivity(activity);
        instance.UpdateStatus(status);
        _db.WorkflowInstances.Add(instance);
        _db.SaveChanges();
        return instance;
    }

    [Theory]
    [InlineData(200, 200)]
    [InlineData(5000, 1000)]
    [InlineData(0, 1)]
    [InlineData(-7, 1)]
    public async Task Take_IsClampedToOneThroughOneThousand(int requested, int expected)
    {
        Seed(WorkflowStatus.Suspended);

        var result = await _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, requested),
            TestContext.Current.CancellationToken);

        result.Take.Should().Be(expected);
    }

    [Fact]
    public async Task Page_IsCapped_ButTheCountIsExact_AndOnlyInFlightInstancesCount()
    {
        for (var i = 0; i < 3; i++) Seed(WorkflowStatus.Suspended);
        Seed(WorkflowStatus.Running);
        Seed(WorkflowStatus.Completed);
        Seed(WorkflowStatus.Suspended, versionId: Guid.NewGuid());

        var result = await _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, 2),
            TestContext.Current.CancellationToken);

        result.Items.Should().HaveCount(2);
        result.TotalCount.Should().Be(4, "3 suspended + 1 running on this version; completed and other versions excluded");
    }

    [Fact]
    public async Task ProjectsTheRowsItGets()
    {
        var instance = Seed(WorkflowStatus.Suspended);

        var result = await _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, 200),
            TestContext.Current.CancellationToken);

        result.Items.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new RunningInstanceDto(instance.Id, "wf", "review", instance.StartedOn, _version.Id, "Suspended"));
    }

    [Fact]
    public async Task AVersionOfAnotherDefinition_Is404_NotThatDefinitionsInstances()
    {
        var otherDefinition = Guid.NewGuid();
        Seed(WorkflowStatus.Suspended);

        var act = () => _handler.Handle(new ListRunningInstancesQuery(otherDefinition, _version.Id, 200),
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task AnUnknownVersion_Is404()
    {
        var act = () => _handler.Handle(new ListRunningInstancesQuery(_definitionId, Guid.NewGuid(), 200),
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    // ── per-row impact of moving to a target version ───────────────────────

    private static WorkflowSchema Chain(params string[] ids) => new()
    {
        Id = "wf", Name = "wf", Description = "d", Category = "c",
        Activities = ids.Select(i => new ActivityDefinition { Id = i, Name = i, Type = "TaskActivity", Description = i }).ToList(),
        Transitions = ids.Zip(ids.Skip(1), (a, b) => new TransitionDefinition { Id = $"{a}->{b}", From = a, To = b }).ToList()
    };

    private WorkflowDefinitionVersion SeedTarget(WorkflowSchema schema)
    {
        var target = WorkflowDefinitionVersion.Create(_definitionId, 2, "wf", "d", "{}", "c", "tester");
        _db.WorkflowDefinitionVersions.Add(target);
        _db.SaveChanges();
        _persistence.GetSchemaByVersionIdAsync(_version.Id, Arg.Any<CancellationToken>()).Returns(Chain("a", "b", "c"));
        _persistence.GetSchemaByVersionIdAsync(target.Id, Arg.Any<CancellationToken>()).Returns(schema);
        return target;
    }

    [Fact]
    public async Task WithATargetVersion_EveryRowCarriesItsImpact_PerCurrentActivity()
    {
        var target = SeedTarget(Chain("a", "b")); // c removed
        Seed(WorkflowStatus.Suspended, activity: "a"); // reaches c -> Unsafe
        Seed(WorkflowStatus.Suspended, activity: "c"); // sits on c -> Unsafe
        Seed(WorkflowStatus.Suspended, activity: "a");

        var result = await _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, 200, target.Id),
            TestContext.Current.CancellationToken);

        result.Items.Should().HaveCount(3).And.OnlyContain(i => i.Impact == "Unsafe");
    }

    [Fact]
    public async Task WithATargetVersion_AnUnaffectedActivityIsSafe()
    {
        var target = SeedTarget(Chain("a", "b", "c", "d")); // pure addition
        Seed(WorkflowStatus.Suspended, activity: "b");

        var result = await _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, 200, target.Id),
            TestContext.Current.CancellationToken);

        result.Items.Single().Impact.Should().Be("Safe");
    }

    [Fact]
    public async Task WithATargetVersion_AnInstanceInsideAForkJoinSection_IsUnsafeEvenAtAnUnaffectedActivity()
    {
        var target = SeedTarget(Chain("a", "b", "c", "d")); // pure addition: "b" alone would be Safe
        var parallel = WorkflowInstance.Create(_definitionId, _version.Id, "wf", null, "tester");
        parallel.SetCurrentActivity("b");
        parallel.UpdateStatus(WorkflowStatus.Suspended);
        parallel.AddBranchActivity(new BranchActivityState { ForkId = "fork", BranchId = "x", ActivityId = "b" });
        _db.WorkflowInstances.Add(parallel);
        _db.SaveChanges();
        Seed(WorkflowStatus.Suspended, activity: "b");

        var result = await _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, 200, target.Id),
            TestContext.Current.CancellationToken);

        result.Items.Single(i => i.Id == parallel.Id).Impact.Should().Be("Unsafe");
        result.Items.Single(i => i.Id != parallel.Id).Impact.Should().Be("Safe");
    }

    [Fact]
    public async Task WithoutATargetVersion_ImpactIsNull()
    {
        Seed(WorkflowStatus.Suspended);

        var result = await _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, 200),
            TestContext.Current.CancellationToken);

        result.Items.Single().Impact.Should().BeNull();
        await _persistence.DidNotReceiveWithAnyArgs().GetSchemaByVersionIdAsync(default, default);
    }

    [Fact]
    public async Task ATargetVersionOfAnotherDefinition_Is404()
    {
        var foreign = WorkflowDefinitionVersion.Create(Guid.NewGuid(), 1, "other", "d", "{}", "c", "tester");
        _db.WorkflowDefinitionVersions.Add(foreign);
        _db.SaveChanges();
        Seed(WorkflowStatus.Suspended);

        var act = () => _handler.Handle(new ListRunningInstancesQuery(_definitionId, _version.Id, 200, foreign.Id),
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
