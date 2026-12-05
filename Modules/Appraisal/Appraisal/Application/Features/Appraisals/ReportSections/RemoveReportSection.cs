using Appraisal.Domain.Appraisals;

namespace Appraisal.Application.Features.Appraisals.ReportSections;

public record RemoveReportSectionCommand(Guid AppraisalId, Guid SectionId)
    : ICommand, ITransactionalCommand<IAppraisalUnitOfWork>;

public class RemoveReportSectionCommandHandler(IAppraisalReportBookRepository books) : ICommandHandler<RemoveReportSectionCommand>
{
    public async Task<MediatR.Unit> Handle(RemoveReportSectionCommand command, CancellationToken ct)
    {
        var book = await ReportBookLoader.LoadAsync(books, command.AppraisalId, createIfMissing: false, ct)
                   ?? throw new NotFoundException("Report section", command.SectionId);
        book.RemoveSection(command.SectionId);
        await books.SaveChangesAsync(ct);
        return MediatR.Unit.Value;
    }
}

public class RemoveReportSectionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/appraisals/{appraisalId:guid}/report-book/sections/{sectionId:guid}",
                async (Guid appraisalId, Guid sectionId, ISender sender, CancellationToken ct) =>
                {
                    await sender.Send(new RemoveReportSectionCommand(appraisalId, sectionId), ct);
                    return Results.NoContent();
                }
            )
            .WithName("RemoveReportSection")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Delete a custom section of the appraisal book")
            .WithDescription("Not allowed once the appraisal is approved (409 APPRAISAL_CLOSED).")
            .AddEndpointFilter<RejectClosedAppraisalWriteFilter>()
            .WithTags("Appraisal")
            .RequireAuthorization();
    }
}
