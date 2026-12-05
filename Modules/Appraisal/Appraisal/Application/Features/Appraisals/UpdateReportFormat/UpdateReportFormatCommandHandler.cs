using Appraisal.Application.Features.Appraisals.ReportSections;
using Appraisal.Domain.Appraisals;

namespace Appraisal.Application.Features.Appraisals.UpdateReportFormat;

public class UpdateReportFormatCommandHandler(IAppraisalReportBookRepository books)
    : ICommandHandler<UpdateReportFormatCommand>
{
    public async Task<MediatR.Unit> Handle(UpdateReportFormatCommand command, CancellationToken cancellationToken)
    {
        var book = (await ReportBookLoader.LoadAsync(books, command.AppraisalId, createIfMissing: true, cancellationToken))!;

        book.SetReportFormat(command.ReportFormat);

        await books.SaveChangesAsync(cancellationToken);

        return MediatR.Unit.Value;
    }
}
