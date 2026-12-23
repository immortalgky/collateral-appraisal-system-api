using System.Text.Json;
using Appraisal.Application.Configurations;

namespace Appraisal.Application.Features.Appraisals.CorrectValuationData;

/// <summary>
/// Admin correction of the valuation row of a Completed appraisal. <see cref="Data"/> holds only the columns
/// to change (see <see cref="ValuationCorrectionData"/>). <see cref="Reason"/> is mandatory and is stored on
/// the audit row, which is written in the same transaction as the change.
/// </summary>
public record CorrectValuationDataCommand(
    Guid AppraisalId,
    string Reason,
    JsonElement Data
) : ICommand<CorrectValuationDataResult>, ITransactionalCommand<IAppraisalUnitOfWork>;
