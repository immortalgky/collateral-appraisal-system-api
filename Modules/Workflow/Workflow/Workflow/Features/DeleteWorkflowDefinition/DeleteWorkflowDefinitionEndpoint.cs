using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;

namespace Workflow.Workflow.Features.DeleteWorkflowDefinition;

public class DeleteWorkflowDefinitionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapDelete("/api/workflows/definitions/{definitionId:guid}", async (
                Guid definitionId,
                ISender sender,
                CancellationToken cancellationToken) =>
            {
                await sender.Send(new DeleteWorkflowDefinitionCommand(definitionId), cancellationToken);
                return Results.NoContent();
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("DeleteWorkflowDefinition")
            .WithTags("Workflows");
    }
}

public record DeleteWorkflowDefinitionCommand(Guid DefinitionId) : IRequest;

/// <summary>
/// Deletes a definition that was never published. Failures are exceptions: NotFoundException (404) and
/// ConflictException (409). The never-published / no-instances check and the delete are atomic in the repository.
/// </summary>
public class DeleteWorkflowDefinitionCommandHandler(IWorkflowDefinitionRepository definitions)
    : IRequestHandler<DeleteWorkflowDefinitionCommand>
{
    public async Task Handle(DeleteWorkflowDefinitionCommand request, CancellationToken cancellationToken)
    {
        var definition = await definitions.GetByIdAsync(request.DefinitionId, cancellationToken)
                         ?? throw new NotFoundException("Workflow definition", request.DefinitionId);

        if (SystemWorkflows.IsSystem(definition.Name))
            throw new ConflictException(
                $"'{definition.Name}' is a system workflow started by the application and can't be deleted.");

        // Archived was Published once too, so only Draft-only definitions without instances are deletable.
        if (!await definitions.DeleteNeverPublishedAsync(request.DefinitionId, cancellationToken))
            throw new ConflictException(
                $"'{definition.Name}' has been published or has workflow instances and can't be deleted. Deactivate it instead.");
    }
}
