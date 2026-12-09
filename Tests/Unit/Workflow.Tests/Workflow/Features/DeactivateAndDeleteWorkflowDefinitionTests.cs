using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shared.Data.Outbox;
using Shared.Exceptions;
using Shared.Time;
using Workflow.Data;
using Workflow.Data.Repository;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Engine.Core;
using Workflow.Workflow.Features.DeleteWorkflowDefinition;
using Workflow.Workflow.Features.GetWorkflowDefinitions;
using Workflow.Workflow.Features.UpdateWorkflowDefinition;
using Workflow.Workflow.Infrastructure.Seed;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Services;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>
/// Inactive blocks NEW starts only (one guard in WorkflowService); system workflows can't be deactivated or
/// deleted; only never-published definitions can be deleted; the list reports isSystem / hasPublishedVersion / inFlightCount.
/// </summary>
public class DeactivateAndDeleteWorkflowDefinitionTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly WorkflowDbContext _db = new(new DbContextOptionsBuilder<WorkflowDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => _db.Dispose();

    private WorkflowDefinition AddDefinition(string name, bool active = true)
    {
        var d = WorkflowDefinition.Create(name, "d", "{}", "c", "tester");
        d.SetActive(active, "tester");
        _db.WorkflowDefinitions.Add(d);
        _db.SaveChanges();
        return d;
    }

    private WorkflowDefinitionVersion AddVersion(Guid definitionId, VersionStatus status, int number = 1)
    {
        var v = WorkflowDefinitionVersion.Create(definitionId, number, "wf", "d", "{}", "c", "tester");
        if (status is VersionStatus.Published or VersionStatus.Deprecated or VersionStatus.Archived) v.Publish("tester");
        if (status is VersionStatus.Deprecated or VersionStatus.Archived) v.Deprecate("tester");
        if (status == VersionStatus.Archived) v.Archive("tester");
        v.Status.Should().Be(status);
        _db.WorkflowDefinitionVersions.Add(v);
        _db.SaveChanges();
        return v;
    }

    private WorkflowInstance AddInstance(Guid definitionId, Guid versionId, WorkflowStatus status)
    {
        var i = WorkflowInstance.Create(definitionId, versionId, "wf", null, "tester");
        i.UpdateStatus(status);
        _db.WorkflowInstances.Add(i);
        _db.SaveChanges();
        return i;
    }

    // ---- start guard / resume ------------------------------------------------------------------------

    private (WorkflowService Service, IWorkflowEngine Engine, IWorkflowDefinitionRepository Definitions) Service()
    {
        var engine = Substitute.For<IWorkflowEngine>();
        var definitions = Substitute.For<IWorkflowDefinitionRepository>();
        var uow = Substitute.For<IWorkflowUnitOfWork>();
        uow.HasActiveTransaction.Returns(true);
        var service = new WorkflowService(engine, definitions, Substitute.For<IWorkflowPersistenceService>(),
            Substitute.For<IWorkflowEventPublisher>(), uow, Substitute.For<IIntegrationEventOutbox>(),
            Substitute.For<IAssignmentRepository>(), Substitute.For<IDateTimeProvider>(),
            NullLogger<WorkflowService>.Instance);
        return (service, engine, definitions);
    }

    [Fact]
    public async Task Start_OnInactiveDefinition_ThrowsConflict_AndNeverReachesTheEngine()
    {
        var (service, engine, definitions) = Service();
        var d = WorkflowDefinition.Create("Custom", "d", "{}", "c", "tester");
        d.SetActive(false, "tester");
        definitions.GetByIdAsync(d.Id, Arg.Any<CancellationToken>()).Returns(d);

        var act = () => service.StartWorkflowAsync(d.Id, "i", "alice", cancellationToken: Ct);

        (await act.Should().ThrowAsync<ConflictException>()).WithMessage("*'Custom' is inactive*");
        await engine.DidNotReceiveWithAnyArgs().StartWorkflowAsync(default, default!, default!);
    }

    [Fact]
    public async Task Start_OnActiveDefinition_ReachesTheEngine()
    {
        var (service, engine, definitions) = Service();
        var d = WorkflowDefinition.Create("Custom", "d", "{}", "c", "tester");
        definitions.GetByIdAsync(d.Id, Arg.Any<CancellationToken>()).Returns(d);
        engine.StartWorkflowAsync(d.Id, "i", "alice", cancellationToken: Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(WorkflowExecutionResult.Failed(null, "stop here"));

        var act = () => service.StartWorkflowAsync(d.Id, "i", "alice", cancellationToken: Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("stop here");
        await engine.ReceivedWithAnyArgs(1).StartWorkflowAsync(default, default!, default!);
    }

    [Fact]
    public async Task Start_OnAnInactiveSystemWorkflow_IsNeverBlocked()
    {
        var (service, engine, definitions) = Service();
        var d = WorkflowDefinition.Create(AppraisalWorkflowDefinitionSeeder.WorkflowName, "d", "{}", "c", "tester");
        d.SetActive(false, "tester");
        definitions.GetByIdAsync(d.Id, Arg.Any<CancellationToken>()).Returns(d);
        engine.StartWorkflowAsync(d.Id, "i", "alice", cancellationToken: Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(WorkflowExecutionResult.Failed(null, "stop here"));

        var act = () => service.StartWorkflowAsync(d.Id, "i", "alice", cancellationToken: Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("stop here");
    }

    [Fact]
    public async Task Resume_OfAnInstanceOnAnInactiveDefinition_NeverChecksIsActive()
    {
        var (service, engine, definitions) = Service();
        var instance = WorkflowInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "wf", null, "tester");
        engine.ResumeWorkflowAsync(instance.Id, "a", "alice", null, null, Arg.Any<CancellationToken>())
            .Returns(WorkflowExecutionResult.Pending(instance, "b"));

        var result = await service.ResumeWorkflowAsync(instance.Id, "a", "alice", cancellationToken: Ct);

        result.Should().BeSameAs(instance);
        await definitions.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
    }

    // ---- update ---------------------------------------------------------------------------------------

    private UpdateWorkflowDefinitionCommandHandler UpdateHandler(WorkflowDefinition? found, out IWorkflowDefinitionRepository repo)
    {
        repo = Substitute.For<IWorkflowDefinitionRepository>();
        repo.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(found);
        return new UpdateWorkflowDefinitionCommandHandler(repo);
    }

    private static UpdateWorkflowDefinitionCommand Update(Guid id, bool isActive) => new()
    {
        DefinitionId = id, Description = "d", Category = "c", IsActive = isActive, UpdatedBy = "alice"
    };

    [Theory]
    [InlineData(AppraisalWorkflowDefinitionSeeder.WorkflowName)]
    [InlineData(QuotationWorkflowDefinitionSeeder.WorkflowName)]
    [InlineData("Document Followup Workflow")]
    [InlineData("Fee Appointment Approval Workflow")]
    public async Task Deactivating_ASystemWorkflow_IsA409_AndSavesNothing(string name)
    {
        var d = WorkflowDefinition.Create(name, "d", "{}", "c", "tester");
        var handler = UpdateHandler(d, out var repo);

        var act = () => handler.Handle(Update(d.Id, false), Ct);

        (await act.Should().ThrowAsync<ConflictException>()).WithMessage("*system workflow*can't be deactivated*");
        d.IsActive.Should().BeTrue();
        await repo.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task KeepingASystemWorkflowActive_IsFine()
    {
        var d = WorkflowDefinition.Create(AppraisalWorkflowDefinitionSeeder.WorkflowName, "d", "{}", "c", "tester");
        var handler = UpdateHandler(d, out var repo);

        (await handler.Handle(Update(d.Id, true), Ct)).IsSuccess.Should().BeTrue();
        await repo.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deactivating_ThenReactivating_ACustomWorkflow_Works()
    {
        var d = WorkflowDefinition.Create("Custom", "d", "{}", "c", "tester");
        var handler = UpdateHandler(d, out _);

        await handler.Handle(Update(d.Id, false), Ct);
        d.IsActive.Should().BeFalse();
        await handler.Handle(Update(d.Id, true), Ct);
        d.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Toggling_IsActive_DoesNotBumpVersion_ButEditingMetadataDoes()
    {
        var d = WorkflowDefinition.Create("Custom", "d", "{}", "c", "tester");
        var handler = UpdateHandler(d, out _);

        await handler.Handle(Update(d.Id, false), Ct);
        await handler.Handle(Update(d.Id, true), Ct);
        d.Version.Should().Be(1);

        await handler.Handle(Update(d.Id, true) with { Description = "changed" }, Ct);
        d.Version.Should().Be(2);
        d.Description.Should().Be("changed");
    }

    [Fact]
    public async Task Toggling_IsActive_StampsUpdatedOnAndBy_WithoutTouchingVersion()
    {
        var d = WorkflowDefinition.Create("Custom", "d", "{}", "c", "tester");
        var handler = UpdateHandler(d, out _);

        await handler.Handle(Update(d.Id, false), Ct);

        (d.UpdatedBy, d.Version).Should().Be(("alice", 1));
        d.UpdatedOn.Should().NotBeNull();
    }

    [Fact]
    public async Task A_LegacyInactiveSystemRow_CanStillBeEditedOrReactivated()
    {
        var d = WorkflowDefinition.Create(AppraisalWorkflowDefinitionSeeder.WorkflowName, "d", "{}", "c", "tester");
        d.SetActive(false, "tester");
        var handler = UpdateHandler(d, out _);

        await handler.Handle(Update(d.Id, false) with { Description = "edited" }, Ct);
        d.Description.Should().Be("edited");
        d.IsActive.Should().BeFalse();

        await handler.Handle(Update(d.Id, true), Ct);
        d.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Update_OfAMissingDefinition_IsA404()
    {
        var handler = UpdateHandler(null, out _);

        var act = () => handler.Handle(Update(Guid.NewGuid(), false), Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    // ---- delete ---------------------------------------------------------------------------------------
    // The never-published / no-instances check and the delete are one SQL transaction in the repository;
    // the handler only maps its answer, so these use a substitute.

    private static DeleteWorkflowDefinitionCommandHandler DeleteHandler(
        WorkflowDefinition? found, bool repositoryDeletes, out IWorkflowDefinitionRepository repo)
    {
        repo = Substitute.For<IWorkflowDefinitionRepository>();
        repo.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(found);
        repo.DeleteNeverPublishedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(repositoryDeletes);
        return new DeleteWorkflowDefinitionCommandHandler(repo);
    }

    [Fact]
    public async Task Delete_WhenTheRepositoryDeletes_Succeeds()
    {
        var d = WorkflowDefinition.Create("Custom", "d", "{}", "c", "tester");
        var handler = DeleteHandler(d, true, out var repo);

        await handler.Handle(new DeleteWorkflowDefinitionCommand(d.Id), Ct);

        await repo.Received(1).DeleteNeverPublishedAsync(d.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_WhenPublishedOrHasInstances_IsA409()
    {
        var d = WorkflowDefinition.Create("Custom", "d", "{}", "c", "tester");
        var handler = DeleteHandler(d, false, out _);

        var act = () => handler.Handle(new DeleteWorkflowDefinitionCommand(d.Id), Ct);

        (await act.Should().ThrowAsync<ConflictException>()).WithMessage("*published or has workflow instances*");
    }

    [Fact]
    public async Task Delete_OfASystemWorkflow_IsA409_WithoutTouchingTheRepositoryDelete()
    {
        var d = WorkflowDefinition.Create(AppraisalWorkflowDefinitionSeeder.WorkflowName, "d", "{}", "c", "tester");
        var handler = DeleteHandler(d, true, out var repo);

        var act = () => handler.Handle(new DeleteWorkflowDefinitionCommand(d.Id), Ct);

        (await act.Should().ThrowAsync<ConflictException>()).WithMessage("*system workflow*");
        await repo.DidNotReceiveWithAnyArgs().DeleteNeverPublishedAsync(default, default);
    }

    [Fact]
    public async Task Delete_OfAMissingDefinition_IsA404()
    {
        var handler = DeleteHandler(null, true, out _);

        var act = () => handler.Handle(new DeleteWorkflowDefinitionCommand(Guid.NewGuid()), Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    // ---- list -----------------------------------------------------------------------------------------

    [Fact]
    public async Task List_ReportsIsSystem_HasPublishedVersion_AndInFlightCount()
    {
        var system = AddDefinition(AppraisalWorkflowDefinitionSeeder.WorkflowName);
        var sv1 = AddVersion(system.Id, VersionStatus.Deprecated, 1);
        var sv2 = AddVersion(system.Id, VersionStatus.Published, 2);
        AddInstance(system.Id, sv1.Id, WorkflowStatus.Suspended);
        AddInstance(system.Id, sv2.Id, WorkflowStatus.Suspended);
        AddInstance(system.Id, sv2.Id, WorkflowStatus.Running);
        AddInstance(system.Id, sv2.Id, WorkflowStatus.Completed);
        AddInstance(system.Id, sv2.Id, WorkflowStatus.Failed);

        var draftOnly = AddDefinition("Draft only", active: false);
        AddVersion(draftOnly.Id, VersionStatus.Draft);

        var result = await new GetWorkflowDefinitionsQueryHandler(_db).Handle(new GetWorkflowDefinitionsQuery(), Ct);

        var s = result.Definitions.Single(x => x.Id == system.Id);
        (s.IsSystem, s.HasPublishedVersion, s.InFlightCount).Should().Be((true, true, 3));
        var dr = result.Definitions.Single(x => x.Id == draftOnly.Id);
        (dr.IsSystem, dr.HasPublishedVersion, dr.InFlightCount, dr.IsActive).Should().Be((false, false, 0, false));
    }

    [Fact]
    public async Task List_KeepsTheExistingFilters()
    {
        AddDefinition("A");
        AddDefinition("B", active: false);

        var all = await new GetWorkflowDefinitionsQueryHandler(_db).Handle(new GetWorkflowDefinitionsQuery(), Ct);
        var activeOnly = await new GetWorkflowDefinitionsQueryHandler(_db)
            .Handle(new GetWorkflowDefinitionsQuery { ActiveOnly = true }, Ct);

        all.Definitions.Select(x => x.Name).Should().Equal("A", "B");
        (await new GetWorkflowDefinitionsQueryHandler(_db)
            .Handle(new GetWorkflowDefinitionsQuery { Category = "other", ActiveOnly = true }, Ct))
            .Definitions.Should().BeEmpty("category and activeOnly filter independently");
        activeOnly.Definitions.Select(x => x.Name).Should().Equal("A");
    }
}
