using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Carter;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Shared.Identity;

namespace Workflow.Workflow.Features.UpdateWorkflowDefinition;

public class UpdateWorkflowDefinitionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut("/api/workflows/definitions/{definitionId:guid}", async (
                Guid definitionId,
                UpdateWorkflowDefinitionRequest request,
                ISender sender,
                ICurrentUserService currentUser,
                CancellationToken cancellationToken) =>
            {
                var command = new UpdateWorkflowDefinitionCommand
                {
                    DefinitionId = definitionId,
                    Description = request.Description,
                    Category = request.Category,
                    IsActive = request.IsActive,
                    UpdatedBy = currentUser.UserCode ?? "system"
                };

                return Results.Ok(await sender.Send(command, cancellationToken));
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("UpdateWorkflowDefinition")
            .WithTags("Workflows");
    }
}

/// <summary>
/// Metadata-only update. <c>Name</c> is deliberately absent: the engine resolves the definition to run
/// by <c>WorkflowDefinition.Name</c> (RequestSubmittedIntegrationEventConsumer), so a rename would make
/// every new request fail with "Workflow definition not found". A <c>name</c> sent by an older client
/// is ignored by System.Text.Json.
/// </summary>
public record UpdateWorkflowDefinitionRequest
{
    public string Description { get; init; } = default!;
    public string Category { get; init; } = default!;
    public bool IsActive { get; init; }
}

public record UpdateWorkflowDefinitionCommand : IRequest<UpdateWorkflowDefinitionResponse>
{
    public Guid DefinitionId { get; init; }
    public string Description { get; init; } = default!;
    public string Category { get; init; } = default!;
    public bool IsActive { get; init; }
    public string UpdatedBy { get; init; } = default!;
}

/// <summary>Failures are exceptions (NotFoundException 404, ConflictException 409), not a flag.</summary>
public record UpdateWorkflowDefinitionResponse
{
    public bool IsSuccess { get; init; }
    public string? ErrorMessage { get; init; }
}

public class UpdateWorkflowDefinitionCommandHandler : IRequestHandler<UpdateWorkflowDefinitionCommand, UpdateWorkflowDefinitionResponse>
{
    private readonly IWorkflowDefinitionRepository _repository;

    public UpdateWorkflowDefinitionCommandHandler(IWorkflowDefinitionRepository repository)
    {
        _repository = repository;
    }

    public async Task<UpdateWorkflowDefinitionResponse> Handle(UpdateWorkflowDefinitionCommand request,
        CancellationToken cancellationToken)
    {
        var definition = await _repository.GetByIdAsync(request.DefinitionId, cancellationToken);
        if (definition is null)
            throw new NotFoundException("Workflow definition", request.DefinitionId);

        // Only the transition is refused: a legacy system row already at 0 can still be edited or re-activated.
        if (!request.IsActive && definition.IsActive && SystemWorkflows.IsSystem(definition.Name))
            throw new ConflictException(
                $"'{definition.Name}' is a system workflow started by the application and can't be deactivated.");

        // UpdateDefinition bumps Version, so an IsActive-only toggle must not go through it.
        if (request.Description != definition.Description || request.Category != definition.Category)
            definition.UpdateDefinition(
                description: request.Description,
                jsonDefinition: definition.JsonDefinition, // Keep existing schema
                category: request.Category,
                updatedBy: request.UpdatedBy);

        definition.SetActive(request.IsActive, request.UpdatedBy);

        await _repository.SaveChangesAsync(cancellationToken);

        return new UpdateWorkflowDefinitionResponse { IsSuccess = true };
    }
}
