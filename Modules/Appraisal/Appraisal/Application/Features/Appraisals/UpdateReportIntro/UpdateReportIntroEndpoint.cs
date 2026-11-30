using Carter;
using Mapster;
using MediatR;

namespace Appraisal.Application.Features.Appraisals.UpdateReportIntro;

public class UpdateReportIntroEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/appraisals/{appraisalId:guid}/report-intro",
                async (
                    Guid appraisalId,
                    UpdateReportIntroRequest request,
                    ISender sender,
                    CancellationToken cancellationToken
                ) =>
                {
                    var command = request.Adapt<UpdateReportIntroCommand>() with { AppraisalId = appraisalId };
                    var result = await sender.Send(command, cancellationToken);
                    return Results.Ok(result.Adapt<UpdateReportIntroResponse>());
                }
            )
            .WithName("UpdateReportIntro")
            .Produces<UpdateReportIntroResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Create or update the report intro texts")
            .WithDescription("Upserts the 1.1 assignment, 1.2 valuation purpose and 1.4 property characteristics of the report intro page. A null field keeps the stored text, an empty string clears it.")
            .WithTags("Appraisal Properties");
    }
}
