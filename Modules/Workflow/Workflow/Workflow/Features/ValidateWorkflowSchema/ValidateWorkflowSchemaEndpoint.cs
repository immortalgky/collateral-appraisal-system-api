using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Workflow.Workflow.Versioning;

namespace Workflow.Workflow.Features.ValidateWorkflowSchema;

/// <summary>
/// Stateless validation for the builder: same rules as save-draft and publish, nothing persisted.
/// Body: <c>{ workflowSchema }</c>. Response: <c>{ isValid, errors: [{ code, message, activityId?, transitionId? }] }</c>.
/// </summary>
public class ValidateWorkflowSchemaEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/workflows/definitions/validate", async (
                ValidateWorkflowSchemaRequest? request,
                IWorkflowService workflowService,
                IActivityNameLock activityNameLock,
                CancellationToken cancellationToken) =>
            {
                if (request?.WorkflowSchema is null)
                    return Results.Problem("workflowSchema is required", statusCode: StatusCodes.Status400BadRequest);

                var result = await workflowService.ValidateWorkflowDefinitionAsync(request.WorkflowSchema, cancellationToken);
                // Same rule as save-draft/publish when the builder says which definition this is.
                if (request.DefinitionId is { } definitionId)
                    result.Errors.AddRange(ActivityNameLock.Violations(request.WorkflowSchema,
                        await activityNameLock.GetLockedNamesAsync(definitionId, cancellationToken)));
                return Results.Ok(result);
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("ValidateWorkflowSchema")
            .WithTags("Workflows");
    }
}

public record ValidateWorkflowSchemaRequest
{
    public WorkflowSchema WorkflowSchema { get; init; } = default!;

    /// <summary>Optional: when present, activityName locks of this definition's non-draft versions are enforced too.</summary>
    public Guid? DefinitionId { get; init; }
}
