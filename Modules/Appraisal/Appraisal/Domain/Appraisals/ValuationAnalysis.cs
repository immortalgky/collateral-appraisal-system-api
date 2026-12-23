namespace Appraisal.Domain.Appraisals;

/// <summary>
/// Valuation analysis entity - 1:1 with Appraisal.
/// Contains the overall valuation results and approach used.
/// </summary>
public class ValuationAnalysis : Entity<Guid>
{
    // Core Properties
    public Guid AppraisalId { get; private set; }
    public string ValuationApproach { get; private set; } = null!; // Market, Cost, Income, Combined
    public DateTime ValuationDate { get; private set; }

    // Total Values
    public decimal AppraisedValue { get; private set; }
    public decimal? ForcedSaleValue { get; private set; }
    public decimal? InsuranceValue { get; private set; }

    /// <summary>
    /// ทุนประกันภัยเครื่องจักร, kept apart from <see cref="InsuranceValue"/> (buildings + condos only). Null when
    /// the appraisal has no priced machinery, and on rows not saved since this column existed.
    /// </summary>
    public decimal? MachineryInsuranceValue { get; private set; }

    /// <summary>
    /// Per-appraisal override of the force-sale percentage, expressed as a percent
    /// (e.g. 70.00 = 70%), NOT a fraction. Null means "use the system default"
    /// (SystemConfiguration key "ForceSaleRateDefaultPct").
    /// </summary>
    public decimal? ForceSaleRate { get; private set; }

    // Currency
    public string Currency { get; private set; } = "THB";

    // Appraiser Opinion
    public string? AppraiserOpinion { get; private set; }
    public string? ValuationNotes { get; private set; }

    private ValuationAnalysis()
    {
    }

    public static ValuationAnalysis Create(
        Guid appraisalId,
        string valuationApproach,
        DateTime valuationDate)
    {
        return new ValuationAnalysis
        {
            Id = Guid.CreateVersion7(),
            AppraisalId = appraisalId,
            ValuationApproach = valuationApproach,
            ValuationDate = valuationDate
        };
    }

    public void UpdateSummary(
        string valuationApproach,
        DateTime valuationDate,
        decimal appraisedValue,
        decimal? forcedSaleValue,
        decimal? insuranceValue)
    {
        ValuationApproach = valuationApproach;
        ValuationDate = valuationDate;
        AppraisedValue = appraisedValue;
        ForcedSaleValue = forcedSaleValue;
        InsuranceValue = insuranceValue;
    }

    /// <summary>
    /// Separate from <see cref="UpdateSummary"/> so the callers that only carry the building insurance through
    /// (UpdateForceSaleRate) cannot clobber it.
    /// </summary>
    public void SetMachineryInsuranceValue(decimal? machineryInsuranceValue)
    {
        MachineryInsuranceValue = machineryInsuranceValue;
    }

    /// <summary>
    /// Sets the valuation date on its own. Used by the off-system external flow, where the date
    /// comes off the external company's paper book rather than from an appointment — such an
    /// appraisal has no Appointment row for AppraisalValuationSummaryService to derive it from.
    /// Kept separate from <see cref="UpdateSummary"/> for the same reason as
    /// <see cref="SetForceSaleRate"/>: the summary recompute must not be able to clobber a
    /// hand-keyed value (it guards on AssignmentMethod == "Offline").
    /// </summary>
    public void SetValuationDate(DateTime valuationDate)
    {
        ValuationDate = valuationDate;
    }

    /// <summary>
    /// Sets the per-appraisal force-sale rate override. Deliberately kept separate from
    /// <see cref="UpdateSummary"/>, which is called by two competing paths that must not
    /// be able to clobber this value.
    /// </summary>
    public void SetForceSaleRate(decimal? rate)
    {
        if (rate is <= 0 or > 100)
            throw new ArgumentException("Force sale rate must be between 0 (exclusive) and 100 (inclusive)", nameof(rate));

        ForceSaleRate = rate;
    }

    /// <summary>
    /// Admin data correction of a Completed appraisal (CorrectValuationData): overwrites the stored columns with
    /// the corrected values. Deliberately derives nothing: unlike <see cref="UpdateSummary"/> it is never driven by
    /// a recompute, so the other approved figures stay as they were and the admin owns any inconsistency between
    /// them (e.g. AppraisedValue changed, ForcedSaleValue not).
    /// </summary>
    public void ApplyCorrection(
        string valuationApproach,
        DateTime valuationDate,
        decimal appraisedValue,
        decimal? forcedSaleValue,
        decimal? insuranceValue,
        decimal? machineryInsuranceValue,
        decimal? forceSaleRate,
        string currency,
        string? appraiserOpinion,
        string? valuationNotes)
    {
        // Guarded only when it changes: a stored rate that breaks today's rule (migrated data) must not block a
        // correction of another column.
        if (forceSaleRate != ForceSaleRate)
            SetForceSaleRate(forceSaleRate);

        ValuationApproach = valuationApproach;
        ValuationDate = valuationDate;
        AppraisedValue = appraisedValue;
        ForcedSaleValue = forcedSaleValue;
        InsuranceValue = insuranceValue;
        MachineryInsuranceValue = machineryInsuranceValue;
        Currency = currency;
        AppraiserOpinion = appraiserOpinion;
        ValuationNotes = valuationNotes;
    }
}
