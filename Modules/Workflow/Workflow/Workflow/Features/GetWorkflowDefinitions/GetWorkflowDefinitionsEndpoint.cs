using Workflow.Workflow.Models;
using Carter;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Workflow.Workflow.Features.GetWorkflowDefinitions;

public class GetWorkflowDefinitionsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workflows/definitions", async (
            string? category,
            bool? activeOnly,
            ISender sender,
            CancellationToken cancellationToken) =>
        {
            var query = new GetWorkflowDefinitionsQuery
            {
                Category = category,
                ActiveOnly = activeOnly ?? false
            };
            
            var result = await sender.Send(query, cancellationToken);
            return Results.Ok(result);
        })
        .RequireAuthorization(WorkflowBuilderPolicy.Manage)
        .WithName("GetWorkflowDefinitions")
        .WithTags("Workflows");
    }
}

public record GetWorkflowDefinitionsQuery : IRequest<GetWorkflowDefinitionsResponse>
{
    public string? Category { get; init; }
    public bool ActiveOnly { get; init; }
}

public record GetWorkflowDefinitionsResponse
{
    public List<WorkflowDefinitionDto> Definitions { get; init; } = new();
}

public record WorkflowDefinitionDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = default!;
    public string Description { get; init; } = default!;
    public int Version { get; init; }
    public bool IsActive { get; init; }
    public string Category { get; init; } = default!;
    public DateTime CreatedOn { get; init; }
    public string CreatedBy { get; init; } = default!;

    /// <summary>Started by code by name; can't be deactivated or deleted.</summary>
    public bool IsSystem { get; init; }

    /// <summary>Any version ever left Draft (Published, Deprecated or Archived); such a definition can't be deleted.</summary>
    public bool HasPublishedVersion { get; init; }

    /// <summary>Instances Running or Suspended on any version of this definition.</summary>
    public int InFlightCount { get; init; }
}

public class GetWorkflowDefinitionsQueryHandler(WorkflowDbContext db)
    : IRequestHandler<GetWorkflowDefinitionsQuery, GetWorkflowDefinitionsResponse>
{
    public async Task<GetWorkflowDefinitionsResponse> Handle(GetWorkflowDefinitionsQuery request, CancellationToken cancellationToken)
    {
        var query = db.WorkflowDefinitions.AsNoTracking();
        if (request.Category != null) query = query.Where(d => d.Category == request.Category);
        if (request.ActiveOnly) query = query.Where(d => d.IsActive);

        // Select into the DTO so the JsonDefinition column isn't loaded.
        var rows = await query
            .OrderBy(d => d.Name).ThenByDescending(d => d.Version)
            .Select(d => new WorkflowDefinitionDto
            {
                Id = d.Id,
                Name = d.Name,
                Description = d.Description,
                Version = d.Version,
                IsActive = d.IsActive,
                Category = d.Category,
                CreatedOn = d.CreatedOn,
                CreatedBy = d.CreatedBy
            })
            .ToListAsync(cancellationToken);
        var ids = rows.Select(r => r.Id).ToList();

        // Waiting instances are Suspended, not Running. One grouped count per table, never the rows.
        var inFlight = await db.WorkflowInstances.AsNoTracking()
            .Where(i => ids.Contains(i.WorkflowDefinitionId)
                        && (i.Status == WorkflowStatus.Running || i.Status == WorkflowStatus.Suspended))
            .GroupBy(i => i.WorkflowDefinitionId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        var everPublished = (await db.WorkflowDefinitionVersions.AsNoTracking()
                .Where(v => ids.Contains(v.DefinitionId) && v.Status != VersionStatus.Draft)
                .Select(v => v.DefinitionId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var dtos = rows.Select(d => d with
        {
            IsSystem = SystemWorkflows.IsSystem(d.Name),
            HasPublishedVersion = everPublished.Contains(d.Id),
            InFlightCount = inFlight.GetValueOrDefault(d.Id)
        }).ToList();

        return new GetWorkflowDefinitionsResponse { Definitions = dtos };
    }
}
