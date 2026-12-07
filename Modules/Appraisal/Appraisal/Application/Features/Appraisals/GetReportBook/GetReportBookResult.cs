namespace Appraisal.Application.Features.Appraisals.GetReportBook;

/// <summary>The stored book settings. No row yet means Full, nothing hidden and no sections.</summary>
public record GetReportBookResult(string ReportFormat, IReadOnlyList<string> HiddenPartKeys, IReadOnlyList<ReportSectionDto> Sections);

/// <summary>A custom section as stored; ContentJson is the TipTap document.</summary>
public record ReportSectionDto(
    Guid Id, string Title, string ContentJson, string AnchorPartKey, string? ReplacesPartKey,
    bool StartNewPage, string Orientation, int SortOrder);
