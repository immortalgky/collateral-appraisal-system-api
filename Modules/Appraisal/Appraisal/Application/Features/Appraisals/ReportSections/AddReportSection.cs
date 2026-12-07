using Appraisal.Domain.Appraisals;

namespace Appraisal.Application.Features.Appraisals.ReportSections;

public record AddReportSectionCommand(Guid AppraisalId, ReportSectionRequest Section)
    : ICommand<Guid>, ITransactionalCommand<IAppraisalUnitOfWork>;

public class AddReportSectionCommandHandler(IAppraisalReportBookRepository books) : ICommandHandler<AddReportSectionCommand, Guid>
{
    public async Task<Guid> Handle(AddReportSectionCommand command, CancellationToken ct)
    {
        var book = (await ReportBookLoader.LoadAsync(books, command.AppraisalId, createIfMissing: true, ct))!;
        var s = command.Section;
        var section = book.AddSection(s.Title, s.ContentJson, s.AnchorPartKey, s.ReplacesPartKey, s.StartNewPage, s.Orientation);
        await books.SaveChangesAsync(ct);
        return section.Id;
    }
}

public class AddReportSectionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/appraisals/{appraisalId:guid}/report-book/sections",
                async (Guid appraisalId, ReportSectionRequest request, ISender sender, CancellationToken ct) =>
                {
                    var id = await sender.Send(new AddReportSectionCommand(appraisalId, request), ct);
                    return Results.Created($"/appraisals/{appraisalId}/report-book/sections/{id}", new { id });
                }
            )
            .WithName("AddReportSection")
            .Produces(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Add a custom section to the appraisal book")
            .WithDescription($"Inserts a section after AnchorPartKey (a numbered section: intro, location, title, property, law, analysis, valuation, conclusion or comparison; 400 for any other key), or replaces a part (ReplacesPartKey: any numbered section, cover, summary, appendix or attach; one replacement per part, 409 DUPLICATE_REPLACEMENT). An empty Title is a page with no heading and no number (not allowed when replacing a numbered section). At most {AppraisalReportBook.MaxSections} sections per book (409 TOO_MANY_SECTIONS). Not allowed once the appraisal is approved (409 APPRAISAL_CLOSED).")
            .AddEndpointFilter<RejectClosedAppraisalWriteFilter>()
            .WithTags("Appraisal")
            .RequireAuthorization();
    }
}
