using Workflow.Workflow.Services;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Carter;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shared.Exceptions;
using Shared.Identity;

namespace Workflow.Workflow.Features.CreateWorkflowDefinition;

public class CreateWorkflowDefinitionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/workflows/definitions", async (
                CreateWorkflowDefinitionRequest request,
                ISender sender,
                ICurrentUserService currentUser,
                CancellationToken cancellationToken) =>
            {
                var command = new CreateWorkflowDefinitionCommand
                {
                    Name = request.Name,
                    Description = request.Description,
                    Category = request.Category,
                    WorkflowSchema = request.WorkflowSchema,
                    CreatedBy = currentUser.UserCode ?? "system"
                };

                var result = await sender.Send(command, cancellationToken);
                if (result.Id == Guid.Empty)
                    return Results.UnprocessableEntity(result); // structurally unloadable — nothing was created

                return Results.Created($"/api/workflows/definitions/{result.Id}", result);
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("CreateWorkflowDefinition")
            .WithTags("Workflows");
    }
}

public record CreateWorkflowDefinitionRequest
{
    public string Name { get; init; } = default!;
    public string Description { get; init; } = default!;
    public string Category { get; init; } = default!;
    public WorkflowSchema WorkflowSchema { get; init; } = default!;
}

public record CreateWorkflowDefinitionCommand : IRequest<CreateWorkflowDefinitionResponse>
{
    public string Name { get; init; } = default!;
    public string Description { get; init; } = default!;
    public string Category { get; init; } = default!;
    public WorkflowSchema WorkflowSchema { get; init; } = default!;
    public string CreatedBy { get; init; } = default!;
}

public record CreateWorkflowDefinitionResponse
{
    public Guid Id { get; init; }
    public Guid VersionId { get; init; }
    public string Name { get; init; } = default!;
    public int Version { get; init; }

    /// <summary>True when the schema has no validation problems. The draft is still created when the
    /// problems are semantic (unreachable node, uncovered decision…); only structural problems block.</summary>
    public bool IsValid { get; init; }

    public List<WorkflowValidationError> ValidationErrors { get; init; } = new();
}

public class
    CreateWorkflowDefinitionCommandHandler : IRequestHandler<CreateWorkflowDefinitionCommand,
    CreateWorkflowDefinitionResponse>
{
    private readonly IWorkflowDefinitionRepository _repository;
    private readonly IWorkflowDefinitionVersionRepository _versionRepository;
    private readonly IWorkflowService _workflowService;

    public CreateWorkflowDefinitionCommandHandler(
        IWorkflowDefinitionRepository repository,
        IWorkflowDefinitionVersionRepository versionRepository,
        IWorkflowService workflowService)
    {
        _repository = repository;
        _versionRepository = versionRepository;
        _workflowService = workflowService;
    }

    public async Task<CreateWorkflowDefinitionResponse> Handle(CreateWorkflowDefinitionCommand request,
        CancellationToken cancellationToken)
    {
        // Validate workflow definition. A draft may carry semantic problems (the builder shows them and
        // publish refuses them); only a schema the runtime could not load back is rejected outright.
        var validation = await _workflowService.ValidateWorkflowDefinitionAsync(request.WorkflowSchema, cancellationToken);
        if (validation.HasStructuralErrors)
        {
            return new CreateWorkflowDefinitionResponse
            {
                IsValid = false,
                ValidationErrors = validation.Errors
            };
        }

        // Serialize workflow schema with camelCase to match frontend expectations
        var jsonDefinition = JsonSerializer.Serialize(request.WorkflowSchema, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });

        // Create workflow definition (header + execution copy)
        var workflowDefinition = WorkflowDefinition.Create(
            request.Name,
            request.Description,
            jsonDefinition,
            request.Category,
            request.CreatedBy);

        // Names are unique (index on Name+Version). Check first for a clean 409; the catch covers the race.
        if (await _repository.ExistsWithName(request.Name, cancellationToken))
            throw new ConflictException($"A workflow named '{request.Name}' already exists");

        await _repository.AddAsync(workflowDefinition, cancellationToken);

        // Create v1 Draft version (source of truth for the builder)
        var draftVersion = WorkflowDefinitionVersion.Create(
            definitionId: workflowDefinition.Id,
            version: 1,
            name: request.Name,
            description: request.Description,
            jsonSchema: jsonDefinition,
            category: request.Category,
            createdBy: request.CreatedBy);

        try
        {
            await _versionRepository.AddAsync(draftVersion, cancellationToken); // saves the header too
        }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException
                                           {
                                               Number: 2601 or 2627
                                           })
        {
            throw new ConflictException($"A workflow named '{request.Name}' already exists");
        }

        return new CreateWorkflowDefinitionResponse
        {
            Id = workflowDefinition.Id,
            VersionId = draftVersion.Id,
            Name = workflowDefinition.Name,
            Version = workflowDefinition.Version,
            IsValid = validation.IsValid,
            ValidationErrors = validation.Errors
        };
    }
}