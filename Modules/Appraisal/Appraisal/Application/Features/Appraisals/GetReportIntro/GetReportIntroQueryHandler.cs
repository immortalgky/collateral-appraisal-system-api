using Appraisal.Infrastructure;
using Shared.CQRS;

namespace Appraisal.Application.Features.Appraisals.GetReportIntro;

public class GetReportIntroQueryHandler(AppraisalDbContext dbContext)
    : IQueryHandler<GetReportIntroQuery, GetReportIntroResult>
{
    public async Task<GetReportIntroResult> Handle(GetReportIntroQuery query, CancellationToken cancellationToken)
    {
        // The Appraisal query filter hides a deleted appraisal, so an unknown and a deleted one are both 404.
        if (!await dbContext.Appraisals.AnyAsync(a => a.Id == query.AppraisalId, cancellationToken))
            throw new AppraisalNotFoundException(query.AppraisalId);

        var intro = await dbContext.AppraisalReportIntros
            .AsNoTracking()
            .Where(i => i.AppraisalId == query.AppraisalId)
            .Select(i => new GetReportIntroResult(i.Assignment, i.ValuationPurpose, i.PropertyCharacteristics))
            .FirstOrDefaultAsync(cancellationToken);

        return intro ?? new GetReportIntroResult(null, null, null);
    }
}
