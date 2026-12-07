using Shared.Data;

namespace Appraisal.Domain.Appraisals;

public interface IAppraisalReportBookRepository : IRepository<AppraisalReportBook, Guid>
{
    /// <summary>The appraisal's book with its sections (tracked); null when it has none yet.</summary>
    Task<AppraisalReportBook?> GetByAppraisalIdAsync(Guid appraisalId, CancellationToken ct = default);

    /// <summary>False for an unknown or deleted appraisal (the Appraisal query filter hides a deleted one).</summary>
    Task<bool> AppraisalExistsAsync(Guid appraisalId, CancellationToken ct = default);
}
