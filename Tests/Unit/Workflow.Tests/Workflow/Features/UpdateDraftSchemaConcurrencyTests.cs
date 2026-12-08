using FluentAssertions;
using NSubstitute;
using Workflow.Workflow.Features.UpdateDraftSchema;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>
/// Optimistic concurrency for draft saves without a DB column: the client echoes the <c>updatedOn</c>
/// it last read; a stale value is refused (409) so two editors cannot overwrite each other.
/// </summary>
public class UpdateDraftSchemaConcurrencyTests
{
    private readonly IWorkflowDefinitionVersionRepository _versions = Substitute.For<IWorkflowDefinitionVersionRepository>();
    private readonly IWorkflowService _workflowService = Substitute.For<IWorkflowService>();
    private readonly UpdateDraftSchemaCommandHandler _handler;
    private readonly WorkflowDefinitionVersion _version;

    public UpdateDraftSchemaConcurrencyTests()
    {
        _version = WorkflowDefinitionVersion.Create(Guid.NewGuid(), 1, "wf", "d", "{}", "c", "alice");
        _version.UpdateSchema("{}", "bob"); // stamps UpdatedAt/UpdatedBy like a previous save would
        _versions.GetByIdAsync(_version.Id, Arg.Any<CancellationToken>()).Returns(_version);
        _workflowService.ValidateWorkflowDefinitionAsync(Arg.Any<WorkflowSchema>(), Arg.Any<CancellationToken>())
            .Returns(WorkflowValidationResult.Valid());
        _handler = new UpdateDraftSchemaCommandHandler(_versions, _workflowService, Substitute.For<global::Workflow.Workflow.Versioning.IActivityNameLock>());
    }

    private UpdateDraftSchemaCommand Command(DateTime? expectedUpdatedOn) => new()
    {
        DefinitionId = _version.DefinitionId,
        VersionId = _version.Id,
        WorkflowSchema = new WorkflowSchema { Id = "s", Name = "s" },
        ExpectedUpdatedOn = expectedUpdatedOn,
        UpdatedBy = "carol"
    };

    [Fact]
    public async Task ARenamedLockedActivityName_IsReportedAlongsideTheSave()
    {
        var lockedNames = Substitute.For<global::Workflow.Workflow.Versioning.IActivityNameLock>();
        lockedNames.GetLockedNamesAsync(_version.DefinitionId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, string> { ["a"] = "Original" });
        var handler = new UpdateDraftSchemaCommandHandler(_versions, _workflowService, lockedNames);
        var command = Command(_version.UpdatedAt) with
        {
            WorkflowSchema = new WorkflowSchema
            {
                Id = "s", Name = "s",
                Activities = [new ActivityDefinition { Id = "a", Properties = new Dictionary<string, object> { ["activityName"] = "Renamed" } }]
            }
        };

        var result = await handler.Handle(command, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue("semantic problems are saved with the draft, like every other rule");
        result.ValidationErrors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ActivityNameLocked);
    }

    [Theory]
    [InlineData(VersionStatus.Published)]
    [InlineData(VersionStatus.Deprecated)]
    public async Task OnlyADraftCanBeSaved(VersionStatus status)
    {
        var version = WorkflowDefinitionVersion.Create(Guid.NewGuid(), 1, "wf", "d", "{}", "c", "alice");
        version.Publish("alice");
        if (status == VersionStatus.Deprecated) version.Deprecate("alice", "superseded");
        _versions.GetByIdAsync(version.Id, Arg.Any<CancellationToken>()).Returns(version);

        var result = await _handler.Handle(
            new UpdateDraftSchemaCommand
            {
                DefinitionId = version.DefinitionId, VersionId = version.Id,
                WorkflowSchema = new WorkflowSchema { Id = "s", Name = "s" }, UpdatedBy = "carol"
            }, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Only a Draft").And.Contain(status.ToString());
        await _versions.DidNotReceive().UpdateAsync(version, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MatchingExpectedUpdatedOn_SavesAndReturnsNewUpdatedOn()
    {
        var before = _version.UpdatedAt;

        var result = await _handler.Handle(Command(before), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.IsConcurrencyConflict.Should().BeFalse();
        result.UpdatedOn.Should().Be(_version.UpdatedAt);
        result.UpdatedOn.Should().BeOnOrAfter(before!.Value);
        await _versions.Received(1).UpdateAsync(_version, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StaleExpectedUpdatedOn_Returns409ShapeAndDoesNotSave()
    {
        var stale = _version.UpdatedAt!.Value.AddMinutes(-5);

        var result = await _handler.Handle(Command(stale), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.IsConcurrencyConflict.Should().BeTrue();
        result.CurrentUpdatedOn.Should().Be(_version.UpdatedAt);
        result.UpdatedBy.Should().Be("bob");
        result.ErrorMessage.Should().Be(
            $"Draft was modified by bob at {_version.UpdatedAt:yyyy-MM-dd HH:mm:ss}. Reload before saving.");
        await _versions.DidNotReceive().UpdateAsync(Arg.Any<WorkflowDefinitionVersion>(), Arg.Any<CancellationToken>());
        await _workflowService.DidNotReceive()
            .ValidateWorkflowDefinitionAsync(Arg.Any<WorkflowSchema>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OmittedExpectedUpdatedOn_SavesUnconditionally()
    {
        var result = await _handler.Handle(Command(null), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.IsConcurrencyConflict.Should().BeFalse();
        result.UpdatedOn.Should().NotBeNull();
        await _versions.Received(1).UpdateAsync(_version, Arg.Any<CancellationToken>());
    }

    /// <summary>A never-saved draft has no UpdatedAt; the GET DTO reports CreatedAt, so echoing that must match.</summary>
    [Fact]
    public async Task FreshDraft_ExpectedEqualToCreatedAt_Saves()
    {
        var fresh = WorkflowDefinitionVersion.Create(_version.DefinitionId, 2, "wf", "d", "{}", "c", "alice");
        _versions.GetByIdAsync(fresh.Id, Arg.Any<CancellationToken>()).Returns(fresh);

        var result = await _handler.Handle(Command(fresh.CreatedAt) with { VersionId = fresh.Id },
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.IsConcurrencyConflict.Should().BeFalse();
        result.UpdatedBy.Should().Be("carol");
    }

    /// <summary>A client that round-tripped the value through a JavaScript Date keeps only milliseconds.</summary>
    [Fact]
    public async Task ExpectedUpdatedOnTruncatedToMilliseconds_StillMatches()
    {
        var stored = _version.UpdatedAt!.Value;
        var truncated = new DateTime(stored.Ticks - stored.Ticks % TimeSpan.TicksPerMillisecond, stored.Kind);

        var result = await _handler.Handle(Command(truncated), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.IsConcurrencyConflict.Should().BeFalse();
    }
}
