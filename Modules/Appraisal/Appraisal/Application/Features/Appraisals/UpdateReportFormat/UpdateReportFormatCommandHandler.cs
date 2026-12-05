using Appraisal.Domain.Appraisals;
using Appraisal.Infrastructure;

namespace Appraisal.Application.Features.Appraisals.UpdateReportFormat;

public class UpdateReportFormatCommandHandler(AppraisalDbContext dbContext)
    : ICommandHandler<UpdateReportFormatCommand>
{
    public async Task<MediatR.Unit> Handle(UpdateReportFormatCommand command, CancellationToken cancellationToken)
    {
        if (!await dbContext.Appraisals.AnyAsync(a => a.Id == command.AppraisalId, cancellationToken))
            throw new AppraisalNotFoundException(command.AppraisalId);

        var book = await dbContext.AppraisalReportBooks
            .FirstOrDefaultAsync(b => b.AppraisalId == command.AppraisalId, cancellationToken);

        if (book is null)
        {
            book = AppraisalReportBook.Create(command.AppraisalId);
            dbContext.AppraisalReportBooks.Add(book);
        }

        book.SetReportFormat(command.ReportFormat);

        await dbContext.SaveChangesAsync(cancellationToken);

        return MediatR.Unit.Value;
    }
}
