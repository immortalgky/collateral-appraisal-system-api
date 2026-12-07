using System.Data;
using Reporting.Application.Models.Sections;

namespace Reporting.Application.Providers.Sections;

/// <summary>Builds the report intro page's texts (nothing is read from storage: the intro is the system's own text).</summary>
internal static class ReportIntroLoader
{
    /// <summary>
    /// The bank's appraisal department, named first in the date sentence (part 3) of an internal book, as in the assignment suggestion (one text, in Shared).
    /// </summary>
    public const string InternalDepartment = Shared.Reports.ReportIntroTemplates.InternalDepartment;

    /// <summary>The date sentence's appraiser: external = the company name as the book has it; internal = the department, then the bank name. Null when there is no name.</summary>
    internal static string? SurveyAppraiser(bool isExternal, string? appraiser) =>
        string.IsNullOrWhiteSpace(appraiser) ? null : isExternal ? appraiser : $"{InternalDepartment} {appraiser}";

    /// <summary>
    /// The intro page the book prints: the system's own text. 1.1 and 1.2 are the suggestions (<see cref="Shared.Reports.ReportIntroSuggestions"/>, the same wording and data the editor
    /// seeds a replacement from), 1.4 comes from the book's own property lines. Nothing is stored; an appraiser who wants other words replaces the part with a section.
    /// </summary>
    public static async Task<ReportIntroSection> LoadAsync(
        IDbConnection connection, Guid appraisalId, string? propertyCharacteristics, string? surveyAppraiser, CancellationToken ct = default)
    {
        var suggested = await Shared.Reports.ReportIntroSuggestions.LoadAsync(connection, appraisalId, ct);
        return new ReportIntroSection
        {
            Assignment = suggested?.Assignment,
            ValuationPurpose = suggested?.ValuationPurpose,
            PropertyCharacteristics = propertyCharacteristics,
            SurveyAppraiser = surveyAppraiser,
        };
    }
}
