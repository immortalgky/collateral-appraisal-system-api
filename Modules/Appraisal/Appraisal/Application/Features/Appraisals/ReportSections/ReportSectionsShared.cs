using Appraisal.Domain.Appraisals;
using Appraisal.Infrastructure;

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
        AppraisalDbContext db, Guid appraisalId, bool createIfMissing, CancellationToken ct)
    {
        // The Appraisal query filter hides a deleted appraisal, so an unknown and a deleted one are both 404.
        if (!await db.Appraisals.AnyAsync(a => a.Id == appraisalId, ct))
            throw new AppraisalNotFoundException(appraisalId);

        var book = await db.AppraisalReportBooks.Include(b => b.Sections)
            .FirstOrDefaultAsync(b => b.AppraisalId == appraisalId, ct);

        if (book is null && createIfMissing)
        {
            book = AppraisalReportBook.Create(appraisalId);
            db.AppraisalReportBooks.Add(book);
        }

        return book;
    }
}
