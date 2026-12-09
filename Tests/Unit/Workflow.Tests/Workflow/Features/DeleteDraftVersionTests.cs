using FluentAssertions;
using NSubstitute;
using Workflow.Workflow.Features.DeleteDraftVersion;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>
/// Only a Draft may be deleted. Published is live; Deprecated/Archived versions can still be pinned by
/// in-flight instances and deleting them used to surface as an FK 500.
/// </summary>
public class DeleteDraftVersionTests
{
    private readonly IWorkflowDefinitionVersionRepository _versions = Substitute.For<IWorkflowDefinitionVersionRepository>();
    private readonly DeleteDraftVersionCommandHandler _handler;

    public DeleteDraftVersionTests()
    {
        _versions.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        _handler = new DeleteDraftVersionCommandHandler(_versions);
    }

    private WorkflowDefinitionVersion Arrange(VersionStatus status)
    {
        var version = WorkflowDefinitionVersion.Create(Guid.NewGuid(), 2, "wf", "d", "{}", "c", "alice");
        if (status is VersionStatus.Published or VersionStatus.Deprecated) version.Publish("alice");
        if (status == VersionStatus.Deprecated) version.Deprecate("alice");
        if (status == VersionStatus.Archived) version.Archive("alice");
        version.Status.Should().Be(status);
        _versions.GetByIdAsync(version.Id, Arg.Any<CancellationToken>()).Returns(version);
        return version;
    }

    [Fact]
    public async Task Draft_IsDeleted()
    {
        var version = Arrange(VersionStatus.Draft);

        var result = await _handler.Handle(
            new DeleteDraftVersionCommand { DefinitionId = version.DefinitionId, VersionId = version.Id },
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        await _versions.Received(1).DeleteAsync(version.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(VersionStatus.Published)]
    [InlineData(VersionStatus.Deprecated)]
    [InlineData(VersionStatus.Archived)]
    public async Task NonDraft_IsRefusedWithoutTouchingTheRepository(VersionStatus status)
    {
        var version = Arrange(status);

        var result = await _handler.Handle(
            new DeleteDraftVersionCommand { DefinitionId = version.DefinitionId, VersionId = version.Id },
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.IsNotFound.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Only Draft versions can be deleted").And.Contain(status.ToString());
        await _versions.DidNotReceive().DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownVersion_IsNotFound()
    {
        var result = await _handler.Handle(
            new DeleteDraftVersionCommand { DefinitionId = Guid.NewGuid(), VersionId = Guid.NewGuid() },
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.IsNotFound.Should().BeTrue();
    }
}
