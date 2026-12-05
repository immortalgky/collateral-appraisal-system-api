using Appraisal.Domain.Appraisals;

namespace Appraisal.Application.Features.Appraisals.ReportSections;

/// <summary>Body of POST and PUT .../report-book/sections. Replacing a part: set ReplacesPartKey, the anchor is implied. An empty Title is a page with no heading and no number.</summary>
public record ReportSectionRequest(
    string Title,
    string ContentJson,
    string? AnchorPartKey = null,
    string? ReplacesPartKey = null,
    bool StartNewPage = true,
    string Orientation = AppraisalReportSection.Portrait);

internal static class ReportBookLoader
{
    /// <summary>Loads the appraisal's book with its sections (tracked). The row is created lazily when asked to.</summary>
    public static async Task<AppraisalReportBook?> LoadAsync(
        IAppraisalReportBookRepository books, Guid appraisalId, bool createIfMissing, CancellationToken ct)
    {
        // An unknown and a deleted appraisal are both 404.
        if (!await books.AppraisalExistsAsync(appraisalId, ct))
            throw new AppraisalNotFoundException(appraisalId);

        var book = await books.GetByAppraisalIdAsync(appraisalId, ct);

        if (book is null && createIfMissing)
        {
            book = AppraisalReportBook.Create(appraisalId);
            await books.AddAsync(book, ct);
        }

        return book;
    }
}
