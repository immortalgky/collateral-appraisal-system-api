using Carter;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Shared.Exceptions;
using Workflow.Data;
using Workflow.Workflow.Models;
using Workflow.Workflow.Services;
using Workflow.Workflow.Versioning;
using Workflow.Workflow.Versioning.SchemaDiffing;

namespace Workflow.Workflow.Features.ListRunningInstances;

/// <summary>
/// Lists in-flight (Running or Suspended) workflow instances pinned to one version of a definition,
/// oldest first. Used by the workflow builder migration screen. <c>versionId</c> is required (400 without
/// it) and the list is CAPPED: <c>?take=</c> defaults to 200 and is clamped to 1..1000, because a single
/// version can pin 100k+ Suspended instances. Response: <c>{ items, totalCount, take }</c> — <c>totalCount</c>
/// is the exact number in flight on that version, so the UI can show "200 of 105,294".
/// </summary>
public class ListRunningInstancesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workflows/definitions/{definitionId:guid}/instances", async (
                Guid definitionId,
                Guid? versionId,
                Guid? targetVersionId,
                int? take,
                ISender sender,
                CancellationToken cancellationToken) =>
            {
                if (versionId is null)
                    return Results.Problem("versionId is required", statusCode: StatusCodes.Status400BadRequest);

                var result = await sender.Send(
                    new ListRunningInstancesQuery(definitionId, versionId.Value, take ?? ListRunningInstancesQuery.DefaultTake, targetVersionId),
                    cancellationToken);
                return Results.Ok(result);
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("ListRunningInstances")
            .WithTags("Workflows");
    }
}

public record ListRunningInstancesQuery(Guid DefinitionId, Guid VersionId, int Take, Guid? TargetVersionId = null)
    : IRequest<ListRunningInstancesResponse>
{
    public const int DefaultTake = 200;
    public const int MaxTake = 1000;
}

public record ListRunningInstancesResponse(
    IReadOnlyList<RunningInstanceDto> Items,
    int TotalCount,
    int Take);

public record RunningInstanceDto(
    Guid Id,
    string Name,
    string CurrentActivityId,
    DateTime StartedOn,
    Guid WorkflowDefinitionVersionId,
    string Status,
    string? Impact = null);

public class ListRunningInstancesQueryHandler
    : IRequestHandler<ListRunningInstancesQuery, ListRunningInstancesResponse>
{
    private readonly WorkflowDbContext _dbContext;
    private readonly IWorkflowPersistenceService _persistenceService;
    private readonly IWorkflowSchemaDiffer _differ;
    private readonly IInstanceImpactAnalyzer _analyzer;

    public ListRunningInstancesQueryHandler(
        WorkflowDbContext dbContext,
        IWorkflowPersistenceService persistenceService,
        IWorkflowSchemaDiffer differ,
        IInstanceImpactAnalyzer analyzer)
    {
        _dbContext = dbContext;
        _persistenceService = persistenceService;
        _differ = differ;
        _analyzer = analyzer;
    }

    public async Task<ListRunningInstancesResponse> Handle(
        ListRunningInstancesQuery request, CancellationToken cancellationToken)
    {
        var take = Math.Clamp(request.Take, 1, ListRunningInstancesQuery.MaxTake);

        // A version that is not this definition's must 404, not return another definition's instances.
        if (!await _dbContext.WorkflowDefinitionVersions.AsNoTracking()
                .AnyAsync(v => v.Id == request.VersionId && v.DefinitionId == request.DefinitionId, cancellationToken))
            throw new NotFoundException("Version not found for this definition");

        if (request.TargetVersionId is { } targetId &&
            !await _dbContext.WorkflowDefinitionVersions.AsNoTracking()
                .AnyAsync(v => v.Id == targetId && v.DefinitionId == request.DefinitionId, cancellationToken))
            throw new NotFoundException("Target version not found for this definition");

        var active = _dbContext.WorkflowInstances.AsNoTracking()
            .Where(x => x.WorkflowDefinitionVersionId == request.VersionId
                        && (x.Status == WorkflowStatus.Running || x.Status == WorkflowStatus.Suspended));

        var rows = await active
            .OrderBy(x => x.StartedOn).ThenBy(x => x.Id)
            .Take(take)
            .Select(x => new { x.Id, x.Name, x.CurrentActivityId, x.StartedOn, x.WorkflowDefinitionVersionId, x.Status, x.ActiveBranchActivities })
            .ToListAsync(cancellationToken);
        var totalCount = await active.CountAsync(cancellationToken);

        // Optional per-row impact of moving to the target version: one classification per distinct current
        // activity on the page (same analyzer rules as publish preview), applied to every row.
        IReadOnlyDictionary<string, InstanceImpactClassification>? impact = null;
        if (request.TargetVersionId is { } target && rows.Count > 0)
        {
            var oldSchema = await _persistenceService.GetSchemaByVersionIdAsync(request.VersionId, cancellationToken)
                            ?? throw new ConflictException("Source schema could not be loaded");
            var newSchema = await _persistenceService.GetSchemaByVersionIdAsync(target, cancellationToken)
                            ?? throw new ConflictException("Target schema could not be loaded");
            impact = _analyzer.ClassifyActivities(
                rows.Select(r => r.CurrentActivityId), oldSchema, _differ.Diff(oldSchema, newSchema));
        }

        var items = rows
            .Select(x => new RunningInstanceDto(
                x.Id, x.Name, x.CurrentActivityId, x.StartedOn, x.WorkflowDefinitionVersionId, x.Status.ToString(),
                // An instance inside a Fork/Join section cannot be migrated (see MigrateInstances): always pinned.
                impact is null ? null
                    : x.ActiveBranchActivities.Count > 0 ? nameof(InstanceImpactClassification.Unsafe)
                    : impact[x.CurrentActivityId ?? string.Empty].ToString()))
            .ToList();

        return new ListRunningInstancesResponse(items, totalCount, take);
    }
}
