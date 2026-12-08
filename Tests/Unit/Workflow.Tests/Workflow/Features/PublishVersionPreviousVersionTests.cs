using FluentAssertions;
using NSubstitute;
using Workflow.Workflow.Features.PublishVersion;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Workflow.Workflow.Versioning;
using Workflow.Workflow.Versioning.SchemaDiffing;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>
/// After publish the builder opens the migrate page for the instances still on the OLD version. Since
/// GET …/instances requires a versionId, publish (and preview) must say which version that is.
/// </summary>
public class PublishVersionPreviousVersionTests
{
    private readonly IWorkflowDefinitionRepository _definitions = Substitute.For<IWorkflowDefinitionRepository>();
    private readonly IWorkflowDefinitionVersionRepository _versions = Substitute.For<IWorkflowDefinitionVersionRepository>();
    private readonly IInstanceImpactReader _instances = Substitute.For<IInstanceImpactReader>();
    private readonly IWorkflowPersistenceService _persistence = Substitute.For<IWorkflowPersistenceService>();
    private readonly IWorkflowService _workflowService = Substitute.For<IWorkflowService>();
    private readonly WorkflowSchemaDiffer _differ = new();
    private readonly InstanceImpactAnalyzer _analyzer = new();

    private readonly Guid _definitionId = Guid.NewGuid();
    private readonly WorkflowDefinition _definition;
    private readonly WorkflowDefinitionVersion _draft;
    private readonly WorkflowSchema _schema = new()
    {
        Id = "wf", Name = "wf",
        Activities =
        [
            new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity, IsStartActivity = true },
            new ActivityDefinition { Id = "end", Type = ActivityTypes.EndActivity, IsEndActivity = true }
        ],
        Transitions = [new TransitionDefinition { Id = "t", From = "start", To = "end" }]
    };

    public PublishVersionPreviousVersionTests()
    {
        _definition = WorkflowDefinition.Create("wf", "d", "{}", "c", "alice");
        _definitions.GetByIdAsync(_definitionId, Arg.Any<CancellationToken>()).Returns(_definition);
        _draft = WorkflowDefinitionVersion.Create(_definitionId, 2, "wf", "d", "{}", "c", "alice");
        _versions.GetByIdAsync(_draft.Id, Arg.Any<CancellationToken>()).Returns(_draft);
        _persistence.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_schema);
        _workflowService.ValidateWorkflowDefinitionAsync(Arg.Any<WorkflowSchema>(), Arg.Any<CancellationToken>())
            .Returns(WorkflowValidationResult.Valid());
        _instances.CountActiveByActivityAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _instances.ListFirstActiveAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    private PublishVersionCommandHandler PublishHandler() =>
        new(_definitions, _versions, _instances, _persistence, _differ, _analyzer, _workflowService, Substitute.For<IActivityNameLock>());

    private PreviewPublishQueryHandler PreviewHandler() =>
        new(_versions, _instances, _persistence, _differ, _analyzer);

    private WorkflowDefinitionVersion ArrangePriorPublished()
    {
        var prior = WorkflowDefinitionVersion.Create(_definitionId, 1, "wf", "d", "{}", "c", "alice");
        prior.Publish("alice");
        _versions.GetCurrentPublishedAsync(_definitionId, Arg.Any<CancellationToken>()).Returns(prior);
        return prior;
    }

    [Fact]
    public async Task Publish_WithAPriorPublishedVersion_ReturnsItsIdAndDeprecatesIt()
    {
        var prior = ArrangePriorPublished();

        var response = await PublishHandler().Handle(
            new PublishVersionCommand { DefinitionId = _definitionId, VersionId = _draft.Id, PublishedBy = "bob", ConfirmedBreakingChangeHash = string.Empty },
            TestContext.Current.CancellationToken);

        response.IsSuccess.Should().BeTrue(response.ErrorMessage);
        response.PreviousPublishedVersionId.Should().Be(prior.Id);
        response.ImpactReport!.PreviousPublishedVersionId.Should().Be(prior.Id);
        prior.Status.Should().Be(VersionStatus.Deprecated);
        _draft.Status.Should().Be(VersionStatus.Published);
    }

    [Fact]
    public async Task Publish_IsBlocked_WhenAnActivityNameOfAPublishedActivityChanged()
    {
        _schema.Activities[0].Properties["activityName"] = "Renamed";
        var lockedNames = Substitute.For<IActivityNameLock>();
        lockedNames.GetLockedNamesAsync(_definitionId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, string> { ["start"] = "Original" });
        var handler = new PublishVersionCommandHandler(_definitions, _versions, _instances, _persistence, _differ, _analyzer,
            _workflowService, lockedNames);

        var response = await handler.Handle(
            new PublishVersionCommand { DefinitionId = _definitionId, VersionId = _draft.Id, PublishedBy = "bob" },
            TestContext.Current.CancellationToken);

        response.IsSuccess.Should().BeFalse();
        response.ValidationErrors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ActivityNameLocked);
        _draft.Status.Should().Be(VersionStatus.Draft);
    }

    [Fact]
    public async Task Publish_WithNoBreakingChange_AcceptsNullConfirmedHash()
    {
        // The builder sends null (not "") when the preview had no breaking change; both mean "nothing to confirm".
        ArrangePriorPublished();

        var response = await PublishHandler().Handle(
            new PublishVersionCommand { DefinitionId = _definitionId, VersionId = _draft.Id, PublishedBy = "bob", ConfirmedBreakingChangeHash = null },
            TestContext.Current.CancellationToken);

        response.IsSuccess.Should().BeTrue(response.ErrorMessage);
        response.IsHashMismatch.Should().BeFalse();
    }

    [Fact]
    public async Task Publish_FirstEver_ReturnsNull()
    {
        _versions.GetCurrentPublishedAsync(_definitionId, Arg.Any<CancellationToken>())
            .Returns((WorkflowDefinitionVersion?)null);

        var response = await PublishHandler().Handle(
            new PublishVersionCommand { DefinitionId = _definitionId, VersionId = _draft.Id, PublishedBy = "bob" },
            TestContext.Current.CancellationToken);

        response.IsSuccess.Should().BeTrue(response.ErrorMessage);
        response.PreviousPublishedVersionId.Should().BeNull();
    }

    [Fact]
    public async Task Preview_WithAPriorPublishedVersion_ReportsItsId()
    {
        var prior = ArrangePriorPublished();

        var report = await PreviewHandler().Handle(new PreviewPublishQuery(_definitionId, _draft.Id),
            TestContext.Current.CancellationToken);

        report!.PreviousPublishedVersionId.Should().Be(prior.Id);
    }

    [Fact]
    public async Task Preview_FirstEver_ReportsNull()
    {
        _versions.GetCurrentPublishedAsync(_definitionId, Arg.Any<CancellationToken>())
            .Returns((WorkflowDefinitionVersion?)null);

        var report = await PreviewHandler().Handle(new PreviewPublishQuery(_definitionId, _draft.Id),
            TestContext.Current.CancellationToken);

        report!.PreviousPublishedVersionId.Should().BeNull();
    }
}
