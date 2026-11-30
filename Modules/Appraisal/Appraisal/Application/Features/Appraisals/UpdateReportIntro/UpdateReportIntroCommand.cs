using Appraisal.Application.Configurations;
using Shared.CQRS;

namespace Appraisal.Application.Features.Appraisals.UpdateReportIntro;

/// <summary>Upsert of the report intro texts. A null field keeps the stored text, an empty string clears it.</summary>
public record UpdateReportIntroCommand(
    Guid AppraisalId,
    string? Assignment = null,
    string? ValuationPurpose = null,
    string? PropertyCharacteristics = null
) : ICommand<UpdateReportIntroResult>, ITransactionalCommand<IAppraisalUnitOfWork>;
