using Appraisal.Application.Features.Shared;
using Appraisal.Domain.Appraisals.Exceptions;
using Dapper;
using Shared.Data;
using Shared.Exceptions;
using Shared.Identity;

namespace Appraisal.Application.Features.Appraisals.GetAppraisalLineage;

/// <summary>
/// Answers <see cref="GetAppraisalLineageQuery"/>.
///
/// Internal (bank) callers only. An external company caller gets 403 before anything is read, so the
/// endpoint never confirms whether an appraisal id exists for them. A lineage crosses blocks, and the
/// units of one block are often assigned to different companies, so there is no company-scoped version.
///
/// The walk is deliberately NOT <c>AppraisalChainTree</c>: that one stops at the block / unit boundary
/// because inspection numbering depends on it. A lineage crosses it: a unit's lineage holds its block
/// and every other unit of that block.
/// </summary>
public class GetAppraisalLineageQueryHandler(
    ISqlConnectionFactory connectionFactory,
    ICurrentUserService currentUser
) : IQueryHandler<GetAppraisalLineageQuery, GetAppraisalLineageResult>
{
    /// <summary>Most nodes one response carries. A block family larger than this comes back truncated.</summary>
    internal const int MaxNodes = 5000;

    // One statement, three CTEs:
    //   up    — from the picked appraisal to the top, ignoring the block cut. Only the ANCHOR filters
    //           IsDeleted (a deleted pick is a 404); the recursion walks THROUGH deleted rows, as
    //           AppraisalChainTree does, so one deleted appraisal does not hide everything above it.
    //   root  — the last node the up-walk reached.
    //   down  — every descendant of the root, again through deleted rows and across the block cut.
    // Cycles are stopped by the Path/CHARINDEX guard, never by a depth limit (a depth limit truncates
    // silently), hence MAXRECURSION 0.
    //
    // Ordering before TOP: the picked appraisal and its ancestors first, so a truncated response still
    // contains the path the canvas must show, then by depth, so every kept node's parent is kept too.
    //
    // vw_AppraisalCopyTemplate is LEFT joined: it only holds appraisals with a live request, and an
    // appraisal missing there must still appear in the lineage. It is 1:1 per appraisal (ValuationAnalyses
    // has a unique index on AppraisalId), so it cannot duplicate nodes.
    private const string LineageSql = """
        WITH up AS (
            SELECT a.Id, a.PrevAppraisalId, 1 AS Depth,
                   CAST('|' + CAST(a.Id AS varchar(36)) + '|' AS varchar(max)) AS Path
            FROM appraisal.Appraisals a
            WHERE a.Id = @AppraisalId AND a.IsDeleted = 0

            UNION ALL

            SELECT p.Id, p.PrevAppraisalId, u.Depth + 1,
                   CAST(u.Path + CAST(p.Id AS varchar(36)) + '|' AS varchar(max))
            FROM up u
            JOIN appraisal.Appraisals p ON p.Id = u.PrevAppraisalId
            WHERE CHARINDEX('|' + CAST(p.Id AS varchar(36)) + '|', u.Path) = 0
        ),
        root AS (
            SELECT TOP 1 Id FROM up ORDER BY Depth DESC
        ),
        down AS (
            SELECT a.Id, 0 AS Depth,
                   CAST('|' + CAST(a.Id AS varchar(36)) + '|' AS varchar(max)) AS Path
            FROM appraisal.Appraisals a
            JOIN root r ON r.Id = a.Id

            UNION ALL

            SELECT c.Id, d.Depth + 1,
                   CAST(d.Path + CAST(c.Id AS varchar(36)) + '|' AS varchar(max))
            FROM down d
            JOIN appraisal.Appraisals c ON c.PrevAppraisalId = d.Id
            WHERE CHARINDEX('|' + CAST(c.Id AS varchar(36)) + '|', d.Path) = 0
        )
        SELECT TOP (@Take)
               a.Id, a.PrevAppraisalId, a.PrevAppraisalNumber, a.IsDeleted, d.Depth,
               a.AppraisalNumber, a.Status, a.AppraisalType, a.Purpose, a.InspectionNumber, a.CreatedAt,
               v.AppraisalDate, v.AppraisalValue, a.CancelReason, a.CompletedAt
        FROM down d
        JOIN appraisal.Appraisals a ON a.Id = d.Id
        LEFT JOIN appraisal.vw_AppraisalCopyTemplate v ON v.AppraisalId = d.Id
        ORDER BY CASE WHEN EXISTS (SELECT 1 FROM up WHERE up.Id = d.Id) THEN 0 ELSE 1 END, d.Depth, a.Id
        OPTION (MAXRECURSION 0)
        """;

    // The Legacy Book's latest valuation, from the one definition the chain endpoint also uses.
    private const string LegacyBookSql = """
        SELECT TOP 1 CAST(lv.ValuationDate AS datetime2) AS ValuationDate, lv.ValuationPriceInBaht
        FROM appraisal.vw_LegacyBookLatestValuation lv
        WHERE lv.BookNumber = @BookNumber
        """;

    public async Task<GetAppraisalLineageResult> Handle(
        GetAppraisalLineageQuery query,
        CancellationToken cancellationToken)
    {
        if (AppraisalAccessScope.GetEnforcedCompanyId(currentUser) is not null)
            throw new ForbiddenException("The appraisal lineage is not available to external companies.");

        var connection = connectionFactory.GetOpenConnection();

        var rows = (await connection.QueryAsync<LineageRow>(new CommandDefinition(
            LineageSql,
            new { query.AppraisalId, Take = MaxNodes + 1 },
            cancellationToken: cancellationToken))).ToList();

        // The up-walk's anchor is the only place that filters IsDeleted: no rows means the picked appraisal
        // does not exist or is soft-deleted.
        if (rows.Count == 0)
            throw new AppraisalNotFoundException(query.AppraisalId);

        var truncated = rows.Count > MaxNodes;
        if (truncated)
            rows = rows.Take(MaxNodes).ToList();

        var root = rows.MinBy(r => r.Depth)!;
        var parents = LineageReparenting.Resolve(
            rows.Select(r => (r.Id, r.PrevAppraisalId, r.IsDeleted)).ToList(),
            root.Id);

        var nodes = rows
            .Where(r => !r.IsDeleted)
            .Select(r => ToNode(r, parents[r.Id]))
            .ToList();

        // A Legacy Book sits above the root: the root names an AS400 book by number only.
        if (root.PrevAppraisalId is null && !string.IsNullOrWhiteSpace(root.PrevAppraisalNumber))
            nodes = await AddLegacyBookAsync(connection, root.PrevAppraisalNumber, nodes, cancellationToken);

        return new GetAppraisalLineageResult(query.AppraisalId, truncated, nodes);
    }

    private AppraisalLineageNodeDto ToNode(LineageRow row, Guid? parentId)
    {
        // The release rule, per node: each appraisal in a lineage has its own status.
        var withheld = AppraisalFieldScope.WithholdsUnreleased(currentUser, row.Status);

        return new AppraisalLineageNodeDto(
            AppraisalId: row.Id,
            ParentId: parentId,
            AppraisalNumber: row.AppraisalNumber,
            Status: row.Status,
            AppraisalType: row.AppraisalType,
            Purpose: row.Purpose,
            InspectionNumber: row.InspectionNumber,
            AppraisalDate: row.AppraisalDate,
            AppraisalValue: withheld ? null : row.AppraisalValue,
            ValueWithheld: withheld,
            IsLegacyBook: false,
            CreatedAt: row.CreatedAt,
            CancelReason: row.CancelReason,
            CompletedAt: row.CompletedAt);
    }

    private async Task<List<AppraisalLineageNodeDto>> AddLegacyBookAsync(
        System.Data.IDbConnection connection,
        string bookNumber,
        List<AppraisalLineageNodeDto> nodes,
        CancellationToken cancellationToken)
    {
        var valuation = await connection.QueryFirstOrDefaultAsync<LegacyValuationRow>(new CommandDefinition(
            LegacyBookSql, new { BookNumber = bookNumber }, cancellationToken: cancellationToken));

        var legacy = new AppraisalLineageNodeDto(
            AppraisalId: null,
            ParentId: null,
            AppraisalNumber: bookNumber,
            Status: null,
            AppraisalType: null,
            Purpose: null,
            InspectionNumber: null,
            AppraisalDate: valuation?.ValuationDate,
            // Always released: an AS400 valuation finished in the old system and has no unreleased state, and the
            // previous-chain menu shows the same value. External companies are refused above, before any read.
            AppraisalValue: valuation?.ValuationPriceInBaht,
            ValueWithheld: false,
            IsLegacyBook: true,
            CreatedAt: null,
            CancelReason: null,
            CompletedAt: null);

        // The book has no appraisal id, so no node can name it as ParentId. The contract instead: when a Legacy
        // Book node is present, it is the parent of every node whose ParentId is null. Normally that is just the
        // root; when the root itself was deleted, its surviving children are top nodes and the book is still
        // what came before them.
        return [legacy, .. nodes];
    }

    private sealed record LineageRow(
        Guid Id,
        Guid? PrevAppraisalId,
        string? PrevAppraisalNumber,
        bool IsDeleted,
        int Depth,
        string? AppraisalNumber,
        string? Status,
        string? AppraisalType,
        string? Purpose,
        int? InspectionNumber,
        DateTime? CreatedAt,
        DateTime? AppraisalDate,
        decimal? AppraisalValue,
        string? CancelReason,
        DateTime? CompletedAt);

    private sealed record LegacyValuationRow(DateTime? ValuationDate, decimal? ValuationPriceInBaht);
}
