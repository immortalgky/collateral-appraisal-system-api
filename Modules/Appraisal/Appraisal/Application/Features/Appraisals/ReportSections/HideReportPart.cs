using Appraisal.Domain.Appraisals;

namespace Appraisal.Application.Features.Appraisals.ReportSections;

/// <summary>Leaves a part of the book out (and, as the other way round, prints it again): PUT / DELETE .../report-book/parts/{key}/hidden.</summary>
public record HideReportPartCommand(Guid AppraisalId, string PartKey, bool Hidden)
    : ICommand, ITransactionalCommand<IAppraisalUnitOfWork>;

public class HideReportPartCommandHandler(IAppraisalReportBookRepository books) : ICommandHandler<HideReportPartCommand>
{
    public async Task<MediatR.Unit> Handle(HideReportPartCommand command, CancellationToken ct)
    {
        // showing needs a book only to change it: with no row nothing is hidden, and the key is still checked
        var book = await ReportBookLoader.LoadAsync(books, command.AppraisalId, createIfMissing: command.Hidden, ct);
        if (book is null)
        {
            AppraisalReportBook.Create(command.AppraisalId).ShowPart(command.PartKey);
            return MediatR.Unit.Value;
        }

        if (command.Hidden)
            book.HidePart(command.PartKey);
        else
            book.ShowPart(command.PartKey);
        await books.SaveChangesAsync(ct);
        return MediatR.Unit.Value;
    }
}

public class HideReportPartEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/appraisals/{appraisalId:guid}/report-book/parts/{key}/hidden",
                async (Guid appraisalId, string key, ISender sender, CancellationToken ct) =>
                {
                    await sender.Send(new HideReportPartCommand(appraisalId, key, Hidden: true), ct);
                    return Results.NoContent();
                }
            )
            .WithName("HideReportPart")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Leave a part out of the appraisal book")
            .WithDescription("The numbered sections, cover, summary, appendix and attach can be hidden; a hidden part is not printed and takes no number. 400 for any other key, 409 PART_HAS_REPLACEMENT when a section replaces it, 409 APPRAISAL_CLOSED once the appraisal is approved.")
            .AddEndpointFilter<RejectClosedAppraisalWriteFilter>()
            .WithTags("Appraisal")
            .RequireAuthorization();

        app.MapDelete(
                "/appraisals/{appraisalId:guid}/report-book/parts/{key}/hidden",
                async (Guid appraisalId, string key, ISender sender, CancellationToken ct) =>
                {
                    await sender.Send(new HideReportPartCommand(appraisalId, key, Hidden: false), ct);
                    return Results.NoContent();
                }
            )
            .WithName("ShowReportPart")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Print a hidden part of the appraisal book again")
            .WithDescription("A part that is not hidden stays as it is (204). 409 APPRAISAL_CLOSED once the appraisal is approved.")
            .AddEndpointFilter<RejectClosedAppraisalWriteFilter>()
            .WithTags("Appraisal")
            .RequireAuthorization();
    }
}
