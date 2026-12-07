namespace Appraisal.Domain.Appraisals;

/// <summary>
/// Layout of the appraisal book: Full (narrative sections 2-4) or Short (checkbox survey pages).
/// The report falls back to Full when no short template exists for the appraisal's body type.
/// </summary>
public static class ReportFormats
{
    public const string Full = "Full";
    public const string Short = "Short";

    public static bool IsValid(string? value) => value is Full or Short;
}
