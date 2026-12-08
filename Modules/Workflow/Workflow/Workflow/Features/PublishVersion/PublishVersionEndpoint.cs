using Workflow.Workflow.Repositories;
using Carter;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Shared.Identity;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Workflow.Workflow.Versioning;
using Workflow.Workflow.Versioning.SchemaDiffing;
using BreakingChange = Workflow.Workflow.Models.BreakingChange;

namespace Workflow.Workflow.Features.PublishVersion;

public class PublishVersionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/workflows/definitions/{definitionId:guid}/versions/{versionId:guid}/publish", async (
                Guid definitionId,
                Guid versionId,
                PublishVersionRequest request,
                ISender sender,
                ICurrentUserService currentUser,
                CancellationToken cancellationToken) =>
            {
                var command = new PublishVersionCommand
                {
                    DefinitionId = definitionId,
                    VersionId = versionId,
                    PublishedBy = currentUser.UserCode ?? "system",
                    ConfirmedBreakingChangeHash = request.ConfirmedBreakingChangeHash
                };

                var result = await sender.Send(command, cancellationToken);

                if (result.IsHashMismatch)
                    return Results.Conflict(new
                    {
                        error = "Breaking change hash mismatch — re-preview required",
                        impactReport = result.ImpactReport
                    });

                if (!result.IsSuccess)
                    return result.ValidationErrors.Count > 0
                        ? Results.UnprocessableEntity(result)
                        : Results.BadRequest(new { error = result.ErrorMessage });

                return Results.Ok(result);
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("PublishVersion")
            .WithTags("Workflows");
    }
}

public record PublishVersionRequest
{
    public string? ConfirmedBreakingChangeHash { get; init; }
}

public record PublishVersionCommand : IRequest<PublishVersionResponse>
{
    public Guid DefinitionId { get; init; }
    public Guid VersionId { get; init; }
    public string PublishedBy { get; init; } = default!;
    public string? ConfirmedBreakingChangeHash { get; init; }
}

public record PublishVersionResponse
{
    public bool IsSuccess { get; init; }
    public bool IsHashMismatch { get; init; }
    public int Version { get; init; }
    public Guid VersionId { get; init; }

    /// <summary>The version that was Published before this call and is now Deprecated; null on a first publish.
    /// Its in-flight instances are the ones to migrate (GET …/instances?versionId=).</summary>
    public Guid? PreviousPublishedVersionId { get; init; }
    public string? ErrorMessage { get; init; }
    public PublishImpactReport? ImpactReport { get; init; }

    /// <summary>Non-empty when publish was refused because the draft does not validate (HTTP 422).</summary>
    public List<WorkflowValidationError> ValidationErrors { get; init; } = new();
}

public class PublishVersionCommandHandler : IRequestHandler<PublishVersionCommand, PublishVersionResponse>
{
    private readonly IWorkflowDefinitionRepository _definitionRepository;
    private readonly IWorkflowDefinitionVersionRepository _versionRepository;
    private readonly IInstanceImpactReader _impactReader;
    private readonly IWorkflowPersistenceService _persistenceService;
    private readonly IWorkflowSchemaDiffer _differ;
    private readonly IInstanceImpactAnalyzer _analyzer;
    private readonly IWorkflowService _workflowService;
    private readonly IActivityNameLock _activityNameLock;

    public PublishVersionCommandHandler(
        IWorkflowDefinitionRepository definitionRepository,
        IWorkflowDefinitionVersionRepository versionRepository,
        IInstanceImpactReader impactReader,
        IWorkflowPersistenceService persistenceService,
        IWorkflowSchemaDiffer differ,
        IInstanceImpactAnalyzer analyzer,
        IWorkflowService workflowService,
        IActivityNameLock activityNameLock)
    {
        _activityNameLock = activityNameLock;
        _definitionRepository = definitionRepository;
        _versionRepository = versionRepository;
        _impactReader = impactReader;
        _persistenceService = persistenceService;
        _differ = differ;
        _analyzer = analyzer;
        _workflowService = workflowService;
    }

    public async Task<PublishVersionResponse> Handle(PublishVersionCommand request,
        CancellationToken cancellationToken)
    {
        var version = await _versionRepository.GetByIdAsync(request.VersionId, cancellationToken);
        if (version is null || version.DefinitionId != request.DefinitionId)
            return new PublishVersionResponse { IsSuccess = false, ErrorMessage = "Version not found" };

        var draftSchema = await _persistenceService.GetSchemaByVersionIdAsync(version.Id, cancellationToken);
        if (draftSchema is null)
            return new PublishVersionResponse { IsSuccess = false, ErrorMessage = "Draft schema could not be loaded" };

        // Drafts may be saved with problems; publishing is the gate where every one of them must be fixed.
        var validation = await _workflowService.ValidateWorkflowDefinitionAsync(draftSchema, cancellationToken);
        validation.Errors.AddRange(ActivityNameLock.Violations(draftSchema,
            await _activityNameLock.GetLockedNamesAsync(request.DefinitionId, cancellationToken)));
        if (!validation.IsValid)
            return new PublishVersionResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Workflow schema has {validation.Errors.Count} validation problem(s); fix them before publishing",
                ValidationErrors = validation.Errors
            };

        // Resolve the currently Published version BEFORE we mutate state — needed for both the diff
        // and (later) to deprecate it.
        var priorPublished = await _versionRepository.GetCurrentPublishedAsync(request.DefinitionId, cancellationToken);

        IReadOnlyList<BreakingChange> changes = Array.Empty<BreakingChange>();
        PublishImpactReport? impactReport = null;

        if (priorPublished is not null && priorPublished.Id != version.Id)
        {
            var oldSchema =
                await _persistenceService.GetSchemaByVersionIdAsync(priorPublished.Id, cancellationToken);
            if (oldSchema is null)
                return new PublishVersionResponse
                {
                    IsSuccess = false,
                    ErrorMessage = "Prior published schema could not be loaded"
                };

            changes = _differ.Diff(oldSchema, draftSchema);
            var counts = await _impactReader.CountActiveByActivityAsync(priorPublished.Id, cancellationToken);
            var sample = await _impactReader.ListFirstActiveAsync(priorPublished.Id, InstanceImpactAnalyzer.SampleLimit, cancellationToken);
            impactReport = _analyzer.Analyze(counts, sample, oldSchema, draftSchema, changes) with
            {
                PreviousPublishedVersionId = priorPublished.Id
            };

            // Concurrency gate — the operator must have confirmed the current hash. "No breaking change" is
            // the empty hash on the report and null/absent on the wire; they mean the same thing.
            if (!string.Equals(impactReport.BreakingChangeHash ?? "", request.ConfirmedBreakingChangeHash ?? "",
                    StringComparison.Ordinal))
            {
                return new PublishVersionResponse
                {
                    IsSuccess = false,
                    IsHashMismatch = true,
                    ErrorMessage = "Breaking change hash mismatch — re-preview required",
                    ImpactReport = impactReport
                };
            }
        }

        // Stamp the (possibly empty) breaking-change list onto the version, then publish.
        try
        {
            version.SetBreakingChanges(changes.ToList());
            version.Publish(request.PublishedBy);
        }
        catch (InvalidOperationException ex)
        {
            return new PublishVersionResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }

        // Deprecate the prior Published version so UI / listings reflect lifecycle.
        // Running instances continue to resolve their schema by version id, so resume keeps working.
        if (priorPublished is not null && priorPublished.Id != version.Id)
        {
            try
            {
                priorPublished.Deprecate(request.PublishedBy, reason: $"Superseded by v{version.Version}");
            }
            catch (InvalidOperationException)
            {
                // Already deprecated / archived — non-fatal.
            }
        }

        // Sync to WorkflowDefinition for legacy lookups. The header JsonDefinition is NOT the runtime's
        // schema source: the engine and every per-instance reader resolve the version pinned on the
        // instance (WorkflowDefinitionVersions.JsonSchema). Nothing at runtime may read this column.
        var definition = await _definitionRepository.GetByIdAsync(request.DefinitionId, cancellationToken);
        if (definition is null)
            return new PublishVersionResponse { IsSuccess = false, ErrorMessage = "Workflow definition not found" };

        definition.UpdateDefinition(
            description: version.Description,
            jsonDefinition: version.JsonSchema,
            category: version.Category,
            updatedBy: request.PublishedBy);

        await _definitionRepository.SaveChangesAsync(cancellationToken);

        return new PublishVersionResponse
        {
            IsSuccess = true,
            Version = version.Version,
            VersionId = version.Id,
            PreviousPublishedVersionId = priorPublished is not null && priorPublished.Id != version.Id ? priorPublished.Id : null,
            ImpactReport = impactReport
        };
    }
}
