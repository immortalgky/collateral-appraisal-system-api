using System.Data;
using Reporting.Application.Providers.Sections;

namespace Reporting.Application.CustomSections;

/// <summary>
/// Reads the custom sections of an appraisal's report book (appraisal.AppraisalReportSections, a child of AppraisalReportBooks) and renders
/// their TipTap bodies. Dapper, read-only. No book row or no section = an empty list.
/// </summary>
internal static class CustomSectionLoader
{
    private sealed class Row
    {
        public Guid Id { get; init; }
        public string Title { get; init; } = string.Empty;
        public string? ContentJson { get; init; }
        public string AnchorPartKey { get; init; } = string.Empty;
        public string? ReplacesPartKey { get; init; }
        public bool StartNewPage { get; init; }
        public string Orientation { get; init; } = "Portrait";
        public int SortOrder { get; init; }
    }

    private sealed class PhotoRow
    {
        public Guid Id { get; init; }
        public string? FilePath { get; init; }
        public string? MimeType { get; init; }
    }

    /// <param name="withBody">false = the structure only (no content column read, no photo lookup): what the outline's cheap path needs.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S2077:Formatting SQL queries is security-sensitive",
        Justification =
            "The only interpolated fragment is the select of the content column: one of two string literals chosen by the withBody flag, never user input. " +
            "The appraisal id is bound as @AppraisalId.")]
    public static async Task<IReadOnlyList<CustomSection>> LoadAsync(IDbConnection connection, Guid appraisalId, bool withBody, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT s.Id, s.Title, {(withBody ? "s.ContentJson" : "CAST(NULL AS nvarchar(max))")} AS ContentJson,
                   s.AnchorPartKey, s.ReplacesPartKey, s.StartNewPage, s.Orientation, s.SortOrder
            FROM appraisal.AppraisalReportSections s
            JOIN appraisal.AppraisalReportBooks b ON b.Id = s.AppraisalReportBookId
            WHERE b.AppraisalId = @AppraisalId
            """;
        var rows = (await connection.QueryAsync<Row>(new CommandDefinition(sql, new { AppraisalId = appraisalId }, cancellationToken: ct))).ToList();
        if (rows.Count == 0)
            return [];

        var photos = withBody
            ? await LoadPhotosAsync(connection, appraisalId, rows.SelectMany(r => TipTapHtmlRenderer.CollectPhotoIds(r.ContentJson)).ToHashSet(), ct)
            : new Dictionary<Guid, string>();
        return Build(rows.Select(r => (r.Id, r.Title, r.ContentJson, r.AnchorPartKey, r.ReplacesPartKey, r.StartNewPage, r.Orientation, r.SortOrder)), withBody, photos);
    }

    /// <summary>Print order (anchor position, then SortOrder, then id) with the bodies rendered. Pure: the tests call it.</summary>
    internal static IReadOnlyList<CustomSection> Build(
        IEnumerable<(Guid Id, string Title, string? ContentJson, string Anchor, string? Replaces, bool StartNewPage, string Orientation, int SortOrder)> rows,
        bool withBody,
        IReadOnlyDictionary<Guid, string> photos) =>
        rows.OrderBy(r => BookPartKeys.Order(r.Anchor)).ThenBy(r => r.SortOrder).ThenBy(r => r.Id)
            .Select(r => new CustomSection
            {
                Id = r.Id, Title = r.Title, AnchorKey = r.Anchor, ReplacesKey = r.Replaces, StartNewPage = r.StartNewPage, Orientation = r.Orientation, SortOrder = r.SortOrder, HideHeading = withBody && TipTapHtmlRenderer.HidesTitle(r.ContentJson),
                Html = withBody ? new RawHtml(TipTapHtmlRenderer.Render(r.ContentJson, r.Title, r.Orientation == "Landscape", photos)) : null,
            })
            .ToList();

    /// <summary>
    /// The gallery photos of THIS appraisal the sections use, as the image source the appendix prints (a file:// URI of the stored file).
    /// A photo id of another appraisal, a deleted / deactivated document or a file that is not an image is simply not returned, so the renderer drops it.
    /// </summary>
    public static async Task<Dictionary<Guid, string>> LoadPhotosAsync(IDbConnection connection, Guid appraisalId, ICollection<Guid> photoIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, string>();
        if (photoIds.Count == 0)
            return result;

        // the same file / mime resolution as the appendix (AppendixSectionLoader): document.Documents first, the denormalised gallery columns as the fallback
        const string sql = """
            SELECT g.Id, COALESCE(d.StoragePath, g.FilePath) AS FilePath, COALESCE(d.MimeType, g.MimeType) AS MimeType
            FROM appraisal.AppraisalGallery g
            LEFT JOIN document.Documents d ON d.Id = g.DocumentId
            WHERE g.AppraisalId = @AppraisalId AND g.Id IN @Ids
              AND (d.Id IS NULL OR (d.IsActive = 1 AND d.IsDeleted = 0))
            """;
        var rows = await connection.QueryAsync<PhotoRow>(new CommandDefinition(sql, new { AppraisalId = appraisalId, Ids = photoIds.ToArray() }, cancellationToken: ct));
        foreach (var row in rows)
            if (row.MimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true && AppendixSectionLoader.ToFileUri(row.FilePath) is { } src)
                result[row.Id] = src;
        return result;
    }
}
