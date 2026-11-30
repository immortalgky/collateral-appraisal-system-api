using FluentValidation;

namespace Appraisal.Application.Features.Appraisals.UpdateReportIntro;

public class UpdateReportIntroCommandValidator : AbstractValidator<UpdateReportIntroCommand>
{
    public UpdateReportIntroCommandValidator()
    {
        // Matches the nvarchar(4000) columns.
        RuleFor(x => x.Assignment).MaximumLength(4000);
        RuleFor(x => x.ValuationPurpose).MaximumLength(4000);
        RuleFor(x => x.PropertyCharacteristics).MaximumLength(4000);
    }
}
