using Workflow.Workflow.Models;
using Workflow.Workflow.Versioning;
using Workflow.Workflow.Repositories;
using Carter;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System.Text.Json;
using Shared.Identity;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;

namespace Workflow.Workflow.Features.UpdateDraftSchema;

public class UpdateDraftSchemaEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut("/api/workflows/definitions/{definitionId:guid}/versions/{versionId:guid}/schema", async (
                Guid definitionId,
                Guid versionId,
                UpdateDraftSchemaRequest request,
                ISender sender,
                ICurrentUserService currentUser,
                CancellationToken cancellationToken) =>
            {
                var command = new UpdateDraftSchemaCommand
                {
                    DefinitionId = definitionId,
                    VersionId = versionId,
                    WorkflowSchema = request.WorkflowSchema,
                    ExpectedUpdatedOn = request.ExpectedUpdatedOn,
                    UpdatedBy = currentUser.UserCode ?? "system"
                };

                var result = await sender.Send(command, cancellationToken);

                if (result.IsConcurrencyConflict)
                    return Results.Conflict(result);

                if (!result.IsSuccess)
                    return result.ValidationErrors.Count > 0
                        ? Results.UnprocessableEntity(result)
                        : Results.BadRequest(result);

                return Results.Ok(result);
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("UpdateDraftSchema")
            .WithTags("Workflows");
    }
}

public record UpdateDraftSchemaRequest
{
    public WorkflowSchema WorkflowSchema { get; init; } = default!;

    /// <summary>
    /// The <c>updatedOn</c> the client last read for this version. When supplied and it no longer
    /// matches, the save is refused with 409 so two people editing the same draft cannot overwrite
    /// each other. Omit to save unconditionally (legacy clients).
    /// </summary>
    public DateTime? ExpectedUpdatedOn { get; init; }
}

public record UpdateDraftSchemaCommand : IRequest<UpdateDraftSchemaResponse>
{
    public Guid DefinitionId { get; init; }
    public Guid VersionId { get; init; }
    public WorkflowSchema WorkflowSchema { get; init; } = default!;
    public DateTime? ExpectedUpdatedOn { get; init; }
    public string UpdatedBy { get; init; } = default!;
}

public record UpdateDraftSchemaResponse
{
    public bool IsSuccess { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>True when the draft changed since the client's <c>expectedUpdatedOn</c>; mapped to 409.</summary>
    public bool IsConcurrencyConflict { get; init; }

    /// <summary>The version's stored <c>UpdatedOn</c> at the time of the conflict, so the client can reload.</summary>
    public DateTime? CurrentUpdatedOn { get; init; }

    /// <summary>Who last saved the version (conflict: the other editor; success: the caller).</summary>
    public string? UpdatedBy { get; init; }

    /// <summary>The new <c>UpdatedOn</c> after a successful save; send it back as <c>expectedUpdatedOn</c> next time.</summary>
    public DateTime? UpdatedOn { get; init; }

    /// <summary>
    /// Every problem the validator found. Populated on success too, so the builder can show a Problems
    /// strip for a saved-but-not-yet-publishable draft. Only structural problems make the save fail.
    /// </summary>
    public List<WorkflowValidationError> ValidationErrors { get; init; } = new();
}

public class UpdateDraftSchemaCommandHandler : IRequestHandler<UpdateDraftSchemaCommand, UpdateDraftSchemaResponse>
{
    private readonly IWorkflowDefinitionVersionRepository _versionRepository;
    private readonly IWorkflowService _workflowService;
    private readonly IActivityNameLock _activityNameLock;

    public UpdateDraftSchemaCommandHandler(
        IWorkflowDefinitionVersionRepository versionRepository,
        IWorkflowService workflowService,
        IActivityNameLock activityNameLock)
    {
        _versionRepository = versionRepository;
        _workflowService = workflowService;
        _activityNameLock = activityNameLock;
    }

    public async Task<UpdateDraftSchemaResponse> Handle(UpdateDraftSchemaCommand request,
        CancellationToken cancellationToken)
    {
        var version = await _versionRepository.GetByIdAsync(request.VersionId, cancellationToken);
        if (version is null || version.DefinitionId != request.DefinitionId)
            return new UpdateDraftSchemaResponse { IsSuccess = false, ErrorMessage = "Version not found" };

        // Only a Draft is editable: a Deprecated or Archived version is history that running instances may still pin.
        if (version.Status != VersionStatus.Draft)
            return new UpdateDraftSchemaResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Only a Draft version can be edited (this one is {version.Status})"
            };

        // Optimistic check is read-compare-write on the same row without a DB token: two saves racing
        // inside the few ms between this read and SaveChanges can both pass. Accepted for this phase
        // (no schema change); the upgrade path is a rowversion column mapped IsRowVersion() so EF raises
        // DbUpdateConcurrencyException and the window closes.
        // A never-saved draft has no UpdatedAt; the GET DTO falls back to CreatedAt, so compare the same way.
        var storedUpdatedOn = (version.UpdatedAt ?? version.CreatedAt).GetValueOrDefault();
        var storedUpdatedBy = version.UpdatedBy ?? version.CreatedBy;
        if (request.ExpectedUpdatedOn is { } expected && !SameInstant(expected, storedUpdatedOn))
            return new UpdateDraftSchemaResponse
            {
                IsSuccess = false,
                IsConcurrencyConflict = true,
                CurrentUpdatedOn = storedUpdatedOn,
                UpdatedBy = storedUpdatedBy,
                ErrorMessage =
                    $"Draft was modified by {storedUpdatedBy} at {storedUpdatedOn:yyyy-MM-dd HH:mm:ss}. Reload before saving."
            };

        // Validate schema. Semantic problems are returned alongside a successful save (drafts may be
        // work in progress); a schema the runtime could not load back is refused.
        var validation = await _workflowService.ValidateWorkflowDefinitionAsync(request.WorkflowSchema, cancellationToken);
        validation.Errors.AddRange(ActivityNameLock.Violations(request.WorkflowSchema,
            await _activityNameLock.GetLockedNamesAsync(request.DefinitionId, cancellationToken)));
        if (validation.HasStructuralErrors)
            return new UpdateDraftSchemaResponse
            {
                IsSuccess = false,
                ErrorMessage = "Workflow schema validation failed",
                ValidationErrors = validation.Errors
            };

        var jsonSchema = JsonSerializer.Serialize(request.WorkflowSchema, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });

        // UpdateSchema throws if version is Published
        try
        {
            version.UpdateSchema(jsonSchema, request.UpdatedBy);
        }
        catch (InvalidOperationException ex)
        {
            return new UpdateDraftSchemaResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }

        await _versionRepository.UpdateAsync(version, cancellationToken);

        return new UpdateDraftSchemaResponse
        {
            IsSuccess = true,
            UpdatedOn = version.UpdatedAt,
            UpdatedBy = version.UpdatedBy,
            ValidationErrors = validation.Errors
        };
    }

    /// <summary>
    /// The column is datetime2(7) and the entity stamps DateTime.Now, so the stored value round-trips
    /// exactly through JSON. Comparing at millisecond precision only guards against a client that
    /// parsed the value through a JavaScript Date (which drops the sub-millisecond digits).
    /// </summary>
    private static bool SameInstant(DateTime expected, DateTime stored)
        => expected.Ticks / TimeSpan.TicksPerMillisecond == stored.Ticks / TimeSpan.TicksPerMillisecond;
}
