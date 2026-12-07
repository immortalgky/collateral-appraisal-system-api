using Appraisal.Domain.Appraisals;
using Microsoft.EntityFrameworkCore;
using Shared.Data;

namespace Appraisal.Infrastructure.Repositories;

public class AppraisalReportBookRepository(AppraisalDbContext dbContext)
    : BaseRepository<AppraisalReportBook, Guid>(dbContext), IAppraisalReportBookRepository
{
    public Task<AppraisalReportBook?> GetByAppraisalIdAsync(Guid appraisalId, CancellationToken ct = default) =>
        dbContext.AppraisalReportBooks
            .Include(b => b.Sections)
            .Where(b => b.AppraisalId == appraisalId)
            .OrderBy(b => b.Id)
            .FirstOrDefaultAsync(ct);

    public Task<bool> AppraisalExistsAsync(Guid appraisalId, CancellationToken ct = default) =>
        dbContext.Appraisals.AnyAsync(a => a.Id == appraisalId, ct);
}
