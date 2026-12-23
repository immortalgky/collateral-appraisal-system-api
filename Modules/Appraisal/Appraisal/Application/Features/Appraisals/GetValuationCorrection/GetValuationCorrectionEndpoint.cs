namespace Appraisal.Application.Features.Appraisals.GetValuationCorrection;

public class GetValuationCorrectionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/appraisals/{appraisalId:guid}/valuation-correction",
                async (
                    Guid appraisalId,
                    ISender sender,
                    CancellationToken cancellationToken
                ) =>
                {
                    var result = await sender.Send(
                        new GetValuationCorrectionQuery(appraisalId), cancellationToken);

                    return Results.Ok(result);
                }
            )
            .WithName("GetValuationCorrection")
            .Produces<GetValuationCorrectionResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Current valuation row for the data-correction page")
            .WithDescription(
                "Read-only. Returns data for any appraisal status; only the correction (PUT) requires Completed. " +
                "The valuation columns are null when the appraisal has no valuation row yet. hasMachinery is true when " +
                "the appraisal has a machinery property (MAC / VEH / VES); the page uses it to decide whether to offer " +
                "machineryInsuranceValue. The PUT does not enforce it.")
            .WithTags("Appraisal Data Correction")
            .RequireAuthorization("appraisal.data-correction");
    }
}
