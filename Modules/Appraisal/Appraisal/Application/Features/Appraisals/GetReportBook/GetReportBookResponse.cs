namespace Appraisal.Application.Features.Appraisals.GetReportBook;

/// <summary>Book layout (Full | Short), the parts the book leaves out (hiddenPartKeys) and the custom sections (grouped by AnchorPartKey, then SortOrder; the anchor groups themselves are ordered by Reporting).</summary>
public record GetReportBookResponse(string ReportFormat, IReadOnlyList<string> HiddenPartKeys, IReadOnlyList<ReportSectionDto> Sections);
