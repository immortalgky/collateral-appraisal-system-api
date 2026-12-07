using Workflow.Workflow.Activities.Approval;
using Workflow.Workflow.Services;

namespace Workflow.Workflow.Features.GetApprovalTierCriterion;

public class GetApprovalTierCriterionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workflows/instances/{workflowInstanceId:guid}/approval-tier-criterion",
                async (Guid workflowInstanceId, ISender sender, CancellationToken ct) =>
                    Results.Ok(await sender.Send(new GetApprovalTierCriterionQuery(workflowInstanceId), ct)))
            .WithName("GetApprovalTierCriterion")
            .WithTags("Workflows")
            .RequireAuthorization()
            .Produces<ApprovalTierCriterionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}

public record GetApprovalTierCriterionQuery(Guid WorkflowInstanceId) : IQuery<ApprovalTierCriterionDto>;

/// <summary>
/// <paramref name="AppraisalValue"/> is the value the criterion was computed from (facilityLimit on
/// older pinned versions). An instance that has not recorded it yet has no criterion (404).
/// <paramref name="ValueField"/> names that number ("appraisalValue" | "facilityLimit" | ...), so the UI can
/// label it. <paramref name="CriterionTier"/> is 1 = SUB_COMMITTEE, 2 = COMMITTEE, 3 = COMMITTEE_WITH_MEETING: the lowest tier a verifier may pick.
/// </summary>
public record ApprovalTierCriterionDto(decimal AppraisalValue, int CriterionTier, string ValueField);

public class GetApprovalTierCriterionQueryHandler(
    WorkflowDbContext dbContext,
    IWorkflowPersistenceService persistenceService)
    : IQueryHandler<GetApprovalTierCriterionQuery, ApprovalTierCriterionDto>
{
    public async Task<ApprovalTierCriterionDto> Handle(
        GetApprovalTierCriterionQuery query, CancellationToken ct)
    {
        var instance = await dbContext.WorkflowInstances
            .AsNoTracking()
            .Where(i => i.Id == query.WorkflowInstanceId)
            .Select(i => new { i.WorkflowDefinitionVersionId, i.Variables })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Workflow instance {query.WorkflowInstanceId} not found");

        var schema = await persistenceService.GetSchemaByVersionIdAsync(instance.WorkflowDefinitionVersionId, ct)
            ?? throw new NotFoundException($"Workflow version {instance.WorkflowDefinitionVersionId} not found");

        var criterion = ApprovalTierRule.GetCriterion(schema, instance.Variables)
            ?? throw new NotFoundException(
                $"Workflow instance {query.WorkflowInstanceId} has no approval tier criterion");

        return new ApprovalTierCriterionDto(
            criterion.Value,
            criterion.Tier,
            criterion.ValueKey);
    }
}
