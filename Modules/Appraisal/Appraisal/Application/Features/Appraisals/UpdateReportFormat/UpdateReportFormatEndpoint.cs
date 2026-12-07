namespace Appraisal.Application.Features.Appraisals.UpdateReportFormat;

public class UpdateReportFormatEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/appraisals/{appraisalId:guid}/report-format",
                async (
                    Guid appraisalId,
                    UpdateReportFormatRequest request,
                    ISender sender,
                    CancellationToken cancellationToken
                ) =>
                {
                    await sender.Send(
                        new UpdateReportFormatCommand(appraisalId, request.ReportFormat),
                        cancellationToken);

                    return Results.NoContent();
                }
            )
            .WithName("UpdateReportFormat")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Choose the appraisal book format")
            .WithDescription("Sets the book layout to Full or Short. Not allowed once the appraisal is approved.")
            .AddEndpointFilter<RejectClosedAppraisalWriteFilter>()
            .WithTags("Appraisal")
            .RequireAuthorization();
    }
}
