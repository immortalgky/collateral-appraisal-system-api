using System.Text.Json;

namespace Appraisal.Application.Features.Appraisals.CorrectValuationData;

public class CorrectValuationDataCommandValidator : AbstractValidator<CorrectValuationDataCommand>
{
    public CorrectValuationDataCommandValidator()
    {
        RuleFor(x => x.AppraisalId).NotEmpty();

        // The whole point of this feature is an attributable edit trail, so a correction without a
        // stated reason is not accepted.
        RuleFor(x => x.Reason)
            .NotEmpty().WithMessage("A reason is required for every data correction.")
            .MaximumLength(4000);

        RuleFor(x => x.Data.ValueKind)
            .Equal(JsonValueKind.Object).WithMessage("'data' must be a JSON object of the valuation fields to change.");
    }
}
