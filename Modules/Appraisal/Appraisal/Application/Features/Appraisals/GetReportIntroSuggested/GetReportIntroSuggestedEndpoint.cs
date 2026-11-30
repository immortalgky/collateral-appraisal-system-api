namespace Appraisal.Application.Features.Appraisals.GetReportIntroSuggested;

public class GetReportIntroSuggestedEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/appraisals/{appraisalId:guid}/report-intro/suggested",
                async (
                    Guid appraisalId,
                    ISender sender,
                    CancellationToken cancellationToken
                ) =>
                {
                    var query = new GetReportIntroSuggestedQuery(appraisalId);

                    var result = await sender.Send(query, cancellationToken);

                    var response = result.Adapt<GetReportIntroSuggestedResponse>();

                    return Results.Ok(response);
                }
            )
            .WithName("GetReportIntroSuggested")
            .Produces<GetReportIntroSuggestedResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Get suggested report intro text")
            .WithDescription(
                "Fills the report intro 1.1 (assignment) and 1.2 (valuation purpose) templates from the "
                + "appraisal's assignment and customers. "
                + "Suggestions only: nothing is stored. Internal (or no) assignments get the bank's appraisal-department wording; external ones name the company.")
            .WithTags("Appraisal Properties");
    }
}
