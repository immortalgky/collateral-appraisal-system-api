using Appraisal.Domain.Appraisals;
using Appraisal.Infrastructure;
using Shared.CQRS;

namespace Appraisal.Application.Features.Appraisals.GetReportBook;

public class GetReportBookQueryHandler(AppraisalDbContext dbContext)
    : IQueryHandler<GetReportBookQuery, GetReportBookResult>
{
    public async Task<GetReportBookResult> Handle(GetReportBookQuery query, CancellationToken cancellationToken)
    {
        // The Appraisal query filter hides a deleted appraisal, so an unknown and a deleted one are both 404.
        if (!await dbContext.Appraisals.AnyAsync(a => a.Id == query.AppraisalId, cancellationToken))
            throw new AppraisalNotFoundException(query.AppraisalId);

        var book = await dbContext.AppraisalReportBooks
            .AsNoTracking()
            .Where(b => b.AppraisalId == query.AppraisalId)
            .OrderBy(b => b.Id)
            .Select(b => new
            {
                b.ReportFormat,
                b.HiddenPartKeys,
                Sections = b.Sections
                    .OrderBy(s => s.AnchorPartKey).ThenBy(s => s.SortOrder).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id)
                    .Select(s => new ReportSectionDto(s.Id, s.Title, s.ContentJson, s.AnchorPartKey, s.ReplacesPartKey,
                        s.StartNewPage, s.Orientation, s.SortOrder))
                    .ToList()
            })
            .FirstOrDefaultAsync(cancellationToken);

        return book is null
            ? new GetReportBookResult(ReportFormats.Full, [], [])
            : new GetReportBookResult(book.ReportFormat, book.HiddenPartKeys is { Length: > 0 } hidden ? hidden.Split(',') : [], book.Sections);
    }
}
