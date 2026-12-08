using Appraisal.Application.Features.Appraisals.Shared;
using Appraisal.Application.Features.Shared;
using Dapper;
using Shared.CQRS;
using Shared.Data;
using Shared.Identity;
using Shared.Pagination;
using Workflow.Contracts.Sla;
using Shared.Time;

namespace Appraisal.Application.Features.Appraisals.GetAppraisals;

/// <summary>
/// Handler for getting all Appraisals with pagination, filtering and sorting.
/// Uses SQL view + Dapper for efficient read queries.
///
/// The view is expensive per row (it resolves the latest assignment, the first land location, the
/// customer and the latest appointment for each appraisal), so every statement here is shaped to
/// touch as few rows of it as possible:
///   • the page is resolved as a list of Ids first, then only those Ids are enriched;
///   • the total count runs off appraisal.Appraisals whenever the filter allows it;
/// </summary>
public class GetAppraisalsQueryHandler(
    ISqlConnectionFactory connectionFactory,
    ICurrentUserService currentUser,
    IBusinessTimeCalculator businessTime,
    IDateTimeProvider clock,
    IAddressNameSearch addressNameSearch
) : IQueryHandler<GetAppraisalsQuery, GetAppraisalsResult>
{
    // Only the enrichment statement names the view directly; the page and the count get their FROM
    // from AppraisalFilterSql, which puts the free-text search in front of it when there is one.
    private const string View = "appraisal.vw_AppraisalList";

    /// <summary>
    /// Upper bound on rows per page. The enrichment step binds one parameter per id and SQL Server
    /// caps a statement at 2100 parameters, so an unbounded page size is a 500 waiting to happen
    /// (reproduced: pageSize=2000 succeeds, 2099 does not). 200 matches the ceiling the audit-log
    /// and access-matrix reports already use; the SPA never asks for more than 100, and bulk
    /// extraction is what /appraisals/export is for.
    /// </summary>
    private const int MaxPageSize = 200;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S2077:Formatting SQL queries is security-sensitive",
        Justification =
            "Nothing user-supplied is interpolated. View is a const; ViewFrom, BaseTableFrom and " +
            "WhereClause are assembled by " +
            "AppraisalFilterBuilder from string literals with every value bound as a @parameter; " +
            "orderBy comes from BuildOrderBy, which only emits a column from AllowedSortFields plus " +
            "ASC/DESC plus the literal Id tiebreaker, and is additionally checked by " +
            "DapperPaginationExtensions.ValidateOrderBy on " +
            "the call above. See AppraisalFilterBuilderTests for the pinned output.")]
    public async Task<GetAppraisalsResult> Handle(
        GetAppraisalsQuery query,
        CancellationToken cancellationToken)
    {
        var filter = query.Filter;
        var enforcedCompanyId = AppraisalAccessScope.GetEnforcedCompanyId(currentUser);
        // Resolved once and reused by both the page and the count, so a search that does name an
        // address does not probe the masters twice.
        var addressMatch = await addressNameSearch.MatchAsync(filter?.Search, cancellationToken);
        var sqlFilter = AppraisalFilterBuilder.BuildFilter(filter, enforcedCompanyId, addressMatch: addressMatch);
        var orderBy = AppraisalFilterBuilder.BuildOrderBy(filter);

        // Page the KEYS, not the rows. Selecting only Id lets the optimizer drop every OUTER APPLY
        // the filter and sort do not actually read, so sorting 100k+ appraisals costs a fraction of
        // what it costs to project the full view and then throw all but one page away. It also
        // makes deep pages (OFFSET 10000) cheap, because the discarded rows are never enriched.
        // Clamped rather than rejected so an oversized request still returns data; callers read the
        // effective size back off PaginatedResult.PageSize.
        var pagination = query.PaginationRequest with
        {
            PageSize = Math.Clamp(query.PaginationRequest.PageSize, 1, MaxPageSize)
        };

        var connection = connectionFactory.GetOpenConnection();

        // "Group by match" is one statement for the page, the group sizes and the total — see
        // LoadGroupedPageAsync. Every other request keeps the page + count pair it always had.
        var groupedPage = sqlFilter.GroupedByMatch
            ? await LoadGroupedPageAsync(connection, sqlFilter, orderBy, pagination, cancellationToken)
            : null;

        var idPage = groupedPage is not null
            ? new PaginatedResult<Guid>(groupedPage.Rows.Select(r => r.Id).ToList(), groupedPage.Total,
                pagination.PageNumber, pagination.PageSize)
            : await connectionFactory.QueryPaginatedAsync<Guid>(
                $"SELECT v.Id FROM {sqlFilter.ViewFrom}{sqlFilter.WhereClause}",
                BuildCountSql(sqlFilter),
                orderBy,
                pagination,
                sqlFilter.Parameters,
                // Free text expands to a 17-way UNION of LIKE arms. Without a per-execution compile the
                // optimizer plans them for an unknown pattern — i.e. a possible leading wildcard — and
                // scans; without FORCE ORDER it re-runs the union once per view row. See
                // AppraisalFilterSql.ViewFrom for the measurements.
                freeTextSearch: sqlFilter.HasFreeTextSearch);

        // Enrich just this page. IN (@Ids) does not preserve order, so the sort is repeated here.
        // orderBy is safe to interpolate: BuildOrderBy only ever emits a whitelisted column plus
        // ASC/DESC, and it has already been validated before this line: by QueryPaginatedAsync on
        // the plain path, by WithPagination inside LoadGroupedPageAsync on the grouped one. A rejected
        // clause throws before this line is reached.
        var ids = idPage.Items.ToList();
        var rows = ids.Count == 0
            ? []
            : (await connection.QueryAsync<AppraisalDto>(new CommandDefinition(
                // Grouped: the page's own order (group, then sort) is not expressible on the view
                // alone, so it is restored below from the id list.
                $"SELECT * FROM {View} WHERE Id IN @Ids" + (groupedPage is null ? $" ORDER BY {orderBy}" : ""),
                new { Ids = ids },
                cancellationToken: cancellationToken))).ToList();

        Dictionary<Guid, GroupedRow>? groupOf = null;
        if (groupedPage is not null)
        {
            groupOf = groupedPage.Rows.ToDictionary(r => r.Id);
            var position = groupedPage.Rows.Select((r, i) => (r.Id, i)).ToDictionary(x => x.Id, x => x.i);
            rows = rows.OrderBy(r => position[r.Id]).ToList();
        }

        var matches = sqlFilter.HasFreeTextSearch && ids.Count > 0
            ? await LoadMatchesAsync(connection, filter!.Search, addressMatch, ids, cancellationToken)
            : null;

        // Business-time Elapsed/Remaining: exclude weekends, holidays and lunch via the shared
        // calculator. Only the returned page is recomputed; the calculator caches config/holidays.
        // Elapsed runs from CreatedAt; Remaining runs to SLADueDate.
        var now = clock.ApplicationNow;
        var items = new List<AppraisalDto>(rows.Count);
        foreach (var a in rows)
        {
            var (elapsed, remaining) =
                await businessTime.ComputeElapsedRemainingHoursAsync(now, a.CreatedAt, a.SLADueDate, ct: cancellationToken);
            items.Add(a with
            {
                ElapsedHours = elapsed,
                RemainingHours = remaining,
                MatchedOn = matches?[a.Id].ToList(),
                MatchGroup = groupOf is null ? null : AppraisalSearchPredicate.GroupKeyOf(groupOf[a.Id].Pri),
                MatchGroupCount = groupOf?[a.Id].GroupCount,
                MatchGroupContinued = groupOf is null
                    ? null
                    : groupedPage!.FirstGroupContinued && groupOf[a.Id].Pri == groupedPage.Rows[0].Pri
            });
        }

        // Blank the columns a credit-side caller must not receive. Applied here rather than in the
        // client because the DTO carries AppraisalValue on every row: hiding the column client-side
        // would leave the number in the JSON. See AppraisalFieldScope.
        var scoped = AppraisalFieldScope.MaskAll(items, currentUser).ToList();

        var pagedResult = new PaginatedResult<AppraisalDto>(scoped, idPage.Count, idPage.PageNumber, idPage.PageSize);

        // Facets are no longer computed. Nothing renders them once app#357 lands, and the count
        // was never free: it GROUP BYs the whole matching set, so unlike the page — which resolves
        // 25 ids and enriches only those — it cannot stop early.
        //
        // Measured end to end against origin/main on the same database, ten interleaved runs each,
        // median wall clock for GET /appraisals:
        //
        //   open the list         71ms -> 59ms     filter by province   223ms -> 136ms
        //   filter by status     195ms -> 177ms    search by customer   780ms -> 519ms
        //                                          company + province  1022ms -> 548ms
        //
        // Note this is the whole request, not one statement. On the view path the facet's own CPU
        // is roughly the same as the count's and the page's, so it is about a third of the DB work
        // rather than an outlier — the earlier version of this comment quoted a view-path facet
        // against base-path page queries, which flattered it.
        //
        // ⚠ The property stays on the contract, always null. Frontend main still reads it and
        //   renders the chip row behind a `facets && facets.status.length > 0` guard, so deploying
        //   this first degrades quietly (the chips disappear; the status dropdown still filters)
        //   rather than breaking. Land app#357 first to avoid even that.
        return new GetAppraisalsResult(pagedResult);
    }

    /// <summary>
    /// The fields each row on this page matched the search on, for <see cref="AppraisalDto.MatchedOn"/>.
    /// Runs the same arms as the page, narrowed to the page's ids, so only these rows pay for the
    /// (field, value) pairs the page query discards with its DISTINCT.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S2077:Formatting SQL queries is security-sensitive",
        Justification =
            "The only interpolated fragment is AppraisalSearchPredicate's UNION, assembled from string " +
            "literals with the term bound as @SearchPattern/@SubstringPattern/@NumberPattern; the ids are bound as @Ids.")]
    private static async Task<ILookup<Guid, SearchMatch>?> LoadMatchesAsync(
        System.Data.IDbConnection connection, string? search, AddressNameMatch addressMatch,
        List<Guid> ids, CancellationToken cancellationToken)
    {
        var built = AppraisalSearchPredicate.Build(search, address: addressMatch);
        if (built is null) return null;

        var (armsSql, parameters) = built.Value;
        parameters.Add("Ids", ids);
        // No RECOMPILE, unlike the page: the ids drive every arm's seek, so the pattern cannot turn
        // it into a scan. Measured on 105k appraisals, a 26-id page: ~4 ms with a cached plan, even
        // for '%Sukanya%'; recompiling the 17 arms every time added ~110 ms for nothing.
        var rows = await connection.QueryAsync<SearchMatchRow>(new CommandDefinition(
            $"""
            SELECT DISTINCT m.AppraisalId, m.Rnk, m.Fld, m.Val
            FROM (
            {armsSql}
            ) m
            WHERE m.AppraisalId IN @Ids
            ORDER BY m.Rnk, m.Fld, m.Val
            """,
            parameters, cancellationToken: cancellationToken));
        // Best group first, so the first reason on a row is the one its group header names. SQL has
        // no notion of the group order (Rnk is only a 3-band rank); OrderBy is stable, so inside a
        // group the (Fld, Val) order from SQL is kept.
        return rows.OrderBy(m => AppraisalSearchPredicate.GroupPriority(m.Fld))
            .ToLookup(m => m.AppraisalId, m => m.ToMatch());
    }

    /// <summary>One row of the grouped page statement.</summary>
    private sealed class GroupedRow
    {
        public Guid Id { get; set; }
        public int Pri { get; set; }
        public int GroupCount { get; set; }
        public int Total { get; set; }
        public int? PrevPri { get; set; }
    }

    private sealed record GroupedPage(List<GroupedRow> Rows, int Total, bool FirstGroupContinued);

    /// <summary>
    /// The page for "group by match": ids in group order, each group's size across the whole result,
    /// and the total — in ONE statement. Two statements (page, then counts) each pay the
    /// <c>OPTION (RECOMPILE)</c> compile of the 17-arm text, ~100 ms apiece, which is as much as the
    /// whole statement costs. FORCE ORDER stays for the reason given on <c>AppraisalFilterSql.ViewFrom</c>;
    /// without it the grouped page doubles.
    ///
    /// <c>LAG(Pri)</c> over the same ordering is the previous row's group, evaluated before OFFSET, so on
    /// the first row of a page it says whether that group began on an earlier page.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S2077:Formatting SQL queries is security-sensitive",
        Justification =
            "Same fragments as the ungrouped page: ViewFrom and WhereClause come from AppraisalFilterBuilder " +
            "with every value bound as a parameter, and the ORDER BY is BuildOrderBy's whitelisted column, " +
            "validated again by WithPagination.")]
    private static async Task<GroupedPage> LoadGroupedPageAsync(
        System.Data.IDbConnection connection, AppraisalFilterSql sqlFilter, string orderBy,
        PaginationRequest pagination, CancellationToken cancellationToken)
    {
        var groupedOrder = $"s.Pri, {orderBy}";
        var sql = $"""
            SELECT v.Id, s.Pri,
                   COUNT(*) OVER (PARTITION BY s.Pri) AS GroupCount,
                   COUNT(*) OVER () AS Total,
                   LAG(s.Pri) OVER (ORDER BY {groupedOrder}) AS PrevPri
            FROM {sqlFilter.ViewFrom}{sqlFilter.WhereClause}
            """.WithPagination(groupedOrder, pagination) + sqlFilter.SearchQueryHint;

        var rows = (await connection.QueryAsync<GroupedRow>(new CommandDefinition(
            sql, sqlFilter.Parameters, cancellationToken: cancellationToken))).ToList();

        // Total rides on the page rows, so a page past the end has nothing to read it from.
        var total = rows.Count > 0
            ? rows[0].Total
            : pagination.PageNumber == 0
                ? 0
                : await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    // Same count as the ungrouped path: the base table when no filter needs the view.
                    (BuildCountSql(sqlFilter) ?? $"SELECT COUNT(*) FROM {sqlFilter.ViewFrom}{sqlFilter.WhereClause}")
                    + sqlFilter.SearchQueryHint,
                    sqlFilter.Parameters, cancellationToken: cancellationToken));

        return new GroupedPage(rows, total, rows.Count > 0 && rows[0].PrevPri == rows[0].Pri);
    }

    /// <summary>
    /// Counts off <c>appraisal.Appraisals</c> when no predicate needs a column only the view has.
    /// Returning <c>null</c> lets <see cref="DapperPaginationExtensions"/> fall back to wrapping the
    /// Id query in <c>SELECT COUNT(*) FROM (…)</c>.
    /// Must stay <c>COUNT(*)</c>, not <c>COUNT_BIG(*)</c> — the helper reads the scalar as an int.
    /// </summary>
    private static string? BuildCountSql(AppraisalFilterSql sqlFilter) =>
        sqlFilter.RequiresView
            ? null
            : $"SELECT COUNT(*) FROM {sqlFilter.BaseTableFrom}{sqlFilter.BaseTableWhereClause}";

}
