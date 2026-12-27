namespace Appraisal.Application.Features.Appraisals.CorrectValuationData;

public class CorrectValuationDataEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/appraisals/{appraisalId:guid}/valuation-correction",
                async (
                    Guid appraisalId,
                    CorrectValuationDataRequest request,
                    ISender sender,
                    CancellationToken cancellationToken
                ) =>
                {
                    var result = await sender.Send(
                        new CorrectValuationDataCommand(appraisalId, request.Reason, request.Data),
                        cancellationToken);

                    return Results.Ok(result);
                }
            )
            .WithName("CorrectValuationData")
            .Produces<CorrectValuationDataResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Correct the valuation row of a Completed appraisal")
            .WithDescription(
                "Admin-only correction of any valuation field on a Completed appraisal. data holds only the " +
                "fields to change: an absent field keeps its stored value, null clears it. Requires a reason and " +
                "records a field-level audit entry in the same transaction. The correction never recomputes " +
                "valuation or touches pricing, so the other approved figures stay as they were and the admin owns " +
                "any inconsistency between them. Note this endpoint deliberately does NOT carry " +
                "RejectClosedAppraisalWriteFilter — it is the sanctioned way in.")
            .WithTags("Appraisal Data Correction")
            .RequireAuthorization("appraisal.data-correction");
    }
}
