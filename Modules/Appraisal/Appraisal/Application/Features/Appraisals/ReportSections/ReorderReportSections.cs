using Appraisal.Domain.Appraisals;

namespace Appraisal.Application.Features.Appraisals.ReportSections;

public record ReportSectionOrderItem(Guid Id, string AnchorPartKey, int SortOrder);

public record ReorderReportSectionsCommand(Guid AppraisalId, IReadOnlyList<ReportSectionOrderItem> Order)
    : ICommand, ITransactionalCommand<IAppraisalUnitOfWork>;

public class ReorderReportSectionsCommandHandler(IAppraisalReportBookRepository books) : ICommandHandler<ReorderReportSectionsCommand>
{
    public async Task<MediatR.Unit> Handle(ReorderReportSectionsCommand command, CancellationToken ct)
    {
        var book = await ReportBookLoader.LoadAsync(books, command.AppraisalId, createIfMissing: false, ct);
        if (book is null)
        {
            if (command.Order.Count == 0) return MediatR.Unit.Value;
            throw new NotFoundException("Report section", command.Order[0].Id);
        }

        book.ReorderSections(command.Order.Select(o => (o.Id, o.AnchorPartKey, o.SortOrder)).ToList());
        await books.SaveChangesAsync(ct);
        return MediatR.Unit.Value;
    }
}

public class ReorderReportSectionsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/appraisals/{appraisalId:guid}/report-book/sections/order",
                async (Guid appraisalId, List<ReportSectionOrderItem> order, ISender sender, CancellationToken ct) =>
                {
                    await sender.Send(new ReorderReportSectionsCommand(appraisalId, order), ct);
                    return Results.NoContent();
                }
            )
            .WithName("ReorderReportSections")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Move custom sections between anchors / reorder them")
            .WithDescription("Body: [{id, anchorPartKey, sortOrder}]. A replacement section cannot leave the part it replaces. Not allowed once the appraisal is approved (409 APPRAISAL_CLOSED).")
            .AddEndpointFilter<RejectClosedAppraisalWriteFilter>()
            .WithTags("Appraisal")
            .RequireAuthorization();
    }
}
