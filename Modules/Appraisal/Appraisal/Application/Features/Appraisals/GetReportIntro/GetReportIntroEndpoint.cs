using Carter;
using Mapster;
using MediatR;

namespace Appraisal.Application.Features.Appraisals.GetReportIntro;

public class GetReportIntroEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/appraisals/{appraisalId:guid}/report-intro",
                async (Guid appraisalId, ISender sender, CancellationToken cancellationToken) =>
                {
                    var result = await sender.Send(new GetReportIntroQuery(appraisalId), cancellationToken);
                    return Results.Ok(result.Adapt<GetReportIntroResponse>());
                }
            )
            .WithName("GetReportIntro")
            .Produces<GetReportIntroResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Get the report intro texts")
            .WithDescription("The stored 1.1 assignment, 1.2 valuation purpose and 1.4 property characteristics of the report intro page. All null when nothing is saved.")
            .WithTags("Appraisal Properties");
    }
}
