namespace Appraisal.Application.Features.Appraisals.UpdateReportFormat;

/// <summary>Chooses the appraisal book layout (Full / Short). Rejected once the appraisal is approved.</summary>
public record UpdateReportFormatCommand(Guid AppraisalId, string ReportFormat)
    : ICommand, ITransactionalCommand<IAppraisalUnitOfWork>;
