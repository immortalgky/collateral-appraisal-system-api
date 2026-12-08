using FluentAssertions;
using NSubstitute;
using Shared.Exceptions;
using Workflow.Workflow.Features.CreateWorkflowDefinition;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

public class CreateWorkflowDefinitionDuplicateNameTests
{
    [Fact]
    public async Task Create_WithAnExistingName_ThrowsConflictAndSavesNothing()
    {
        var definitions = Substitute.For<IWorkflowDefinitionRepository>();
        var versions = Substitute.For<IWorkflowDefinitionVersionRepository>();
        var service = Substitute.For<IWorkflowService>();
        service.ValidateWorkflowDefinitionAsync(Arg.Any<WorkflowSchema>(), Arg.Any<CancellationToken>())
            .Returns(WorkflowValidationResult.Valid());
        definitions.ExistsWithName("Taken", Arg.Any<CancellationToken>()).Returns(true);

        var handler = new CreateWorkflowDefinitionCommandHandler(definitions, versions, service);
        var act = () => handler.Handle(
            new CreateWorkflowDefinitionCommand
            {
                Name = "Taken", Description = "d", Category = "c", CreatedBy = "alice",
                WorkflowSchema = new WorkflowSchema { Id = "wf", Name = "Taken" }
            },
            TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<ConflictException>()).WithMessage("*'Taken' already exists*");
        await definitions.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
        await versions.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
    }
}
