using Carter;
using MediatR;

namespace Appraisal.Application.Features.Appraisals.GetAppraisalLineage;

public class GetAppraisalLineageEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/appraisals/{appraisalId:guid}/lineage",
                async (Guid appraisalId, ISender sender, CancellationToken cancellationToken) =>
                {
                    var result = await sender.Send(new GetAppraisalLineageQuery(appraisalId), cancellationToken);
                    return Results.Ok(result);
                })
            .WithName("GetAppraisalLineage")
            .Produces<GetAppraisalLineageResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Get the Appraisal Lineage of an appraisal")
            .WithDescription(
                "Returns every appraisal linked to this one through Previous Appraisal links, in both " +
                "directions and across the block / unit boundary, as a flat list of nodes with parent ids. " +
                "Internal callers only: external company callers get 403.")
            .WithTags("Appraisal")
            .RequireAuthorization("appraisal.browse");
    }
}
