using FluentValidation;

namespace Appraisal.Application.Features.PricingAnalysis.SaveMachineCostItems;

public class SaveMachineCostItemsCommandValidator : AbstractValidator<SaveMachineCostItemsCommand>
{
    public SaveMachineCostItemsCommandValidator()
    {
        RuleForEach(x => x.Items)
            .ChildRules(item => item.RuleFor(i => i.InsuranceValue)
                .GreaterThanOrEqualTo(0m)
                .When(i => i.InsuranceValue.HasValue)
                .WithMessage("InsuranceValue must be >= 0."));
    }
}
