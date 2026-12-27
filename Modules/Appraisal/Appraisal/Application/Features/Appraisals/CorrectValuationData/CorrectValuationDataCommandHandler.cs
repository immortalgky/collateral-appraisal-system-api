using System.Text.Json;
using Appraisal.Application.Features.Appraisals.CorrectPropertyData;
using Appraisal.Infrastructure;
using Shared.Time;

namespace Appraisal.Application.Features.Appraisals.CorrectValuationData;

/// <summary>
/// Applies an admin correction to the valuation row (ValuationAnalyses) of a Completed appraisal: snapshot,
/// lay the sent fields over the stored values, apply, snapshot again, diff, and write one audit row — all in
/// the transaction TransactionalBehavior opens, so the change and its audit row cannot diverge.
///
/// Unlike CorrectPropertyData there is no real page applier to reuse: the valuation row is otherwise only
/// written by the recompute and the decision summary, never typed. <see cref="ValuationAnalysis.ApplyCorrection"/>
/// stands in for it.
///
/// Authorization is enforced by the endpoint's "appraisal.data-correction" policy, not by a role check in
/// here — same reasoning as CorrectPropertyData: a hardcoded role cannot be granted or revoked through the
/// admin UI.
///
/// Deliberately never calls AppraisalValuationSummaryService.RecomputeAsync and never publishes
/// AppraisalValueChanged: a correction keeps every other approved figure exactly as approved, so the admin
/// owns any inconsistency between them (e.g. AppraisedValue changed, ForcedSaleValue not).
/// </summary>
public class CorrectValuationDataCommandHandler(
    IAppraisalRepository appraisalRepository,
    AppraisalDbContext dbContext,
    ICurrentUserService currentUser,
    IDateTimeProvider dateTimeProvider
) : ICommandHandler<CorrectValuationDataCommand, CorrectValuationDataResult>
{
    public async Task<CorrectValuationDataResult> Handle(
        CorrectValuationDataCommand command,
        CancellationToken cancellationToken)
    {
        // No properties are corrected here, so the plain load is enough (not GetByIdWithPropertiesAsync).
        var appraisal = await appraisalRepository.GetByIdAsync(command.AppraisalId, cancellationToken)
                        ?? throw new AppraisalNotFoundException(command.AppraisalId);

        // Completed only. Restricting this path keeps it from becoming a way around the workflow's
        // own validation on in-flight work, and a Cancelled appraisal is abandoned — correcting its
        // data serves no purpose, so it stays read-only like everything else.
        if (appraisal.Status != AppraisalStatus.Completed)
        {
            throw new ConflictException(
                $"Appraisal is {appraisal.Status.Code}. Data correction applies to Completed " +
                "appraisals only.",
                // Machine-readable so clients don't have to substring-match the message, which
                // would break the moment the wording changes.
                "APPRAISAL_NOT_COMPLETED");
        }

        var valuation = await appraisalRepository.GetValuationAnalysisAsync(command.AppraisalId, cancellationToken)
                        ?? throw new NotFoundException("ValuationAnalysis", command.AppraisalId);

        var before = ValuationSnapshot.Take(valuation);
        var data = ValuationSnapshot.Overlay(before, command.Data);

        var valuationDate = ValuationSnapshot.ResolveValuationDate(
            data.ValuationDate, valuation.ValuationDate, dateTimeProvider.ToApplicationTime);

        var stored = ValuationSnapshot.Read(before);
        Validate(data, stored);

        if (valuationDate != valuation.ValuationDate && valuationDate > dateTimeProvider.ApplicationNow.Date)
            throw new BadRequestException("valuationDate cannot be in the future.");

        valuation.ApplyCorrection(
            data.ValuationApproach == stored.ValuationApproach ? stored.ValuationApproach : data.ValuationApproach.Trim(),
            valuationDate,
            data.AppraisedValue,
            data.ForcedSaleValue,
            data.InsuranceValue,
            data.MachineryInsuranceValue,
            data.ForceSaleRate,
            data.Currency == stored.Currency ? stored.Currency : data.Currency.Trim().ToUpperInvariant(),
            data.AppraiserOpinion,
            data.ValuationNotes);

        var changes = SnapshotDiff.Compare(before, ValuationSnapshot.Take(valuation));

        // An empty correction would write an audit row that says nothing happened. Reject it so the
        // admin knows their edit did not land rather than seeing a success toast.
        if (changes.Count == 0)
            throw new BadRequestException("No field values changed.", null, "NO_CHANGES");

        dbContext.AppraisalPropertyCorrectionLogs.Add(AppraisalPropertyCorrectionLog.ForValuation(
            command.AppraisalId,
            JsonSerializer.Serialize(changes),
            command.Reason.Trim(),
            currentUser.UserCode ?? currentUser.Username ?? "unknown",
            dateTimeProvider.ApplicationNow));

        // Nothing is saved here: TransactionalBehavior flushes the valuation change and the audit row
        // together, so the two cannot diverge.
        return new CorrectValuationDataResult(changes.Count, changes.Keys.ToList());
    }

    /// <summary>
    /// What the columns cannot hold (ValuationAnalysisConfiguration), so a bad value is a 400 here rather than a
    /// SQL error or an audit row that disagrees with what SQL rounded it to. Only changed values are checked.
    /// </summary>
    internal static void Validate(ValuationCorrectionData data, ValuationCorrectionData stored)
    {
        if (data.ValuationApproach != stored.ValuationApproach
            && (string.IsNullOrWhiteSpace(data.ValuationApproach) || data.ValuationApproach.Trim().Length > 50))
            throw new BadRequestException("valuationApproach is required and must be 50 characters or fewer.");
        if (data.Currency != stored.Currency
            && (string.IsNullOrWhiteSpace(data.Currency) || data.Currency.Trim().Length != 3))
            throw new BadRequestException("currency must be a 3-letter code.");
        if ((data.AppraiserOpinion != stored.AppraiserOpinion && data.AppraiserOpinion?.Length > 4000)
            || (data.ValuationNotes != stored.ValuationNotes && data.ValuationNotes?.Length > 4000))
            throw new BadRequestException("appraiserOpinion and valuationNotes must be 4000 characters or fewer.");

        Money(data.AppraisedValue, stored.AppraisedValue, "appraisedValue");
        Money(data.ForcedSaleValue, stored.ForcedSaleValue, "forcedSaleValue");
        Money(data.InsuranceValue, stored.InsuranceValue, "insuranceValue");
        Money(data.MachineryInsuranceValue, stored.MachineryInsuranceValue, "machineryInsuranceValue");

        if (data.ForceSaleRate != stored.ForceSaleRate && data.ForceSaleRate is { } rate)
        {
            if (rate is <= 0 or > 100)
                throw new BadRequestException("forceSaleRate must be between 0 (exclusive) and 100 (inclusive).");
            if (decimal.Round(rate, 2) != rate)
                throw new BadRequestException("forceSaleRate allows at most 2 decimal places.");
        }
    }

    /// <summary>Largest magnitude a decimal(18,2) column holds is just under 10^16.</summary>
    private const decimal MoneyLimit = 10_000_000_000_000_000m;

    /// <summary>A changed money value must fit decimal(18,2): not negative, 2 decimals, under 10^16.</summary>
    private static void Money(decimal? value, decimal? stored, string name)
    {
        if (value == stored || value is not { } v) return;
        if (v < 0)
            throw new BadRequestException($"{name} cannot be negative.");
        if (decimal.Round(v, 2) != v)
            throw new BadRequestException($"{name} allows at most 2 decimal places.");
        if (v >= MoneyLimit)
            throw new BadRequestException($"{name} is too large.");
    }
}
