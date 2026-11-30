using FluentValidation;

namespace Appraisal.Application.Features.Appraisals.CreateOrUpdateMachinerySummary;

public class CreateOrUpdateMachinerySummaryCommandValidator : AbstractValidator<CreateOrUpdateMachinerySummaryCommand>
{
    public CreateOrUpdateMachinerySummaryCommandValidator()
    {
        RuleFor(x => x.MarketDemandLevel).MaximumLength(10);
        RuleFor(x => x.MarketDemandLevelOther).MaximumLength(100);
    }
}
