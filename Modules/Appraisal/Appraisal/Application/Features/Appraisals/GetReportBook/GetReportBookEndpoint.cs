using Carter;
using Mapster;
using MediatR;

namespace Appraisal.Application.Features.Appraisals.GetReportBook;

public class GetReportBookEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/appraisals/{appraisalId:guid}/report-book",
                async (Guid appraisalId, ISender sender, CancellationToken cancellationToken) =>
                {
                    var result = await sender.Send(new GetReportBookQuery(appraisalId), cancellationToken);
                    return Results.Ok(result.Adapt<GetReportBookResponse>());
                }
            )
            .WithName("GetReportBook")
            .Produces<GetReportBookResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Get the book settings")
            .WithDescription("The book layout (Full or Short) and the stored 1.1 assignment, 1.2 valuation purpose and 1.4 property characteristics, plus the custom sections. Full, all-null and no sections when nothing is saved.")
            .WithTags("Appraisal Properties");
    }
}
