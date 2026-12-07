using Appraisal.Domain.Appraisals;
using FluentValidation;

namespace Appraisal.Application.Features.Appraisals.UpdateReportFormat;

public class UpdateReportFormatCommandValidator : AbstractValidator<UpdateReportFormatCommand>
{
    public UpdateReportFormatCommandValidator()
    {
        RuleFor(x => x.ReportFormat)
            .Must(ReportFormats.IsValid).WithMessage("ReportFormat must be 'Full' or 'Short'.");
    }
}
