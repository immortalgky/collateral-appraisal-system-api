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
            .WithDescription("The book layout (Full or Short), the parts the appraiser hid and the custom sections. Full, nothing hidden and no sections when nothing is saved. The intro texts (1.1 to 1.4) are not stored: the book prints the system's own wording.")
            .WithTags("Appraisal Properties");
    }
}
