using Appraisal.Domain.Appraisals;

namespace Appraisal.Application.Features.Appraisals.ReportSections;

public record UpdateReportSectionCommand(Guid AppraisalId, Guid SectionId, ReportSectionRequest Section)
    : ICommand, ITransactionalCommand<IAppraisalUnitOfWork>;

public class UpdateReportSectionCommandHandler(IAppraisalReportBookRepository books) : ICommandHandler<UpdateReportSectionCommand>
{
    public async Task<MediatR.Unit> Handle(UpdateReportSectionCommand command, CancellationToken ct)
    {
        var book = await ReportBookLoader.LoadAsync(books, command.AppraisalId, createIfMissing: false, ct)
                   ?? throw new NotFoundException("Report section", command.SectionId);
        var s = command.Section;
        book.UpdateSection(command.SectionId, s.Title, s.ContentJson, s.AnchorPartKey, s.ReplacesPartKey, s.StartNewPage, s.Orientation);
        await books.SaveChangesAsync(ct);
        return MediatR.Unit.Value;
    }
}

public class UpdateReportSectionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/appraisals/{appraisalId:guid}/report-book/sections/{sectionId:guid}",
                async (Guid appraisalId, Guid sectionId, ReportSectionRequest request, ISender sender, CancellationToken ct) =>
                {
                    await sender.Send(new UpdateReportSectionCommand(appraisalId, sectionId, request), ct);
                    return Results.NoContent();
                }
            )
            .WithName("UpdateReportSection")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Update a custom section of the appraisal book")
            .WithDescription("Replaces the section's fields (same body as the POST). Not allowed once the appraisal is approved (409 APPRAISAL_CLOSED).")
            .AddEndpointFilter<RejectClosedAppraisalWriteFilter>()
            .WithTags("Appraisal")
            .RequireAuthorization();
    }
}
