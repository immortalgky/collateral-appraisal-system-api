using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Auth.Application.Features.Requestors.SearchRequestors;

internal class SearchRequestorsQueryHandler(
    UserManager<ApplicationUser> userManager,
    AuthDbContext dbContext)
    : IQueryHandler<SearchRequestorsQuery, SearchRequestorsResult>
{
    public async Task<SearchRequestorsResult> Handle(SearchRequestorsQuery query, CancellationToken cancellationToken)
    {
        var q = userManager.Users
            .Where(u => u.IsActive);

        if (!string.IsNullOrWhiteSpace(query.Search))
            q = q.Where(u =>
                u.UserName!.Contains(query.Search) ||
                u.FirstName.Contains(query.Search) ||
                u.LastName.Contains(query.Search) ||
                (u.Email != null && u.Email.Contains(query.Search)));

        var total = await q.LongCountAsync(cancellationToken);

        var pageSize = query.PageSize;
        var pageNumber = query.PageNumber;

        var users = await q
            .OrderBy(u => u.LastName).ThenBy(u => u.FirstName)
            .Skip(Math.Max(pageNumber - 1, 0) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        if (users.Count == 0)
            return new SearchRequestorsResult([], total, pageNumber, pageSize);

        var items = await BuildRequestorItemsAsync(users, cancellationToken);

        return new SearchRequestorsResult(items, total, pageNumber, pageSize);
    }

    /// <summary>
    /// Projects a page of users into <see cref="RequestorItemDto"/> by joining the Officer and
    /// CostCenter reference tables. Both joins are left-outer so the result is never filtered out
    /// when reference data is missing or the AO-code / cost-center-code mismatch applies.
    /// AoCode is <c>Officers.OfficerCode</c>, resolved via EmployeeId == OfficerId.
    /// </summary>
    internal async Task<List<RequestorItemDto>> BuildRequestorItemsAsync(
        List<ApplicationUser> users,
        CancellationToken cancellationToken)
    {
        var employeeIds = users
            .Where(u => !string.IsNullOrWhiteSpace(u.EmployeeId))
            .Select(u => u.EmployeeId!.Trim())
            .Distinct()
            .ToList();

        // Left-join Officers on AspNetUsers.EmployeeId == Officers.OfficerId (unique per officer).
        // The AO code shown is Officers.OfficerCode.
        // SQL ignores trailing spaces when comparing, C# does not: trim both sides of the dictionary lookup. Tolerate empty employeeIds list.
        var officerMap = employeeIds.Count == 0
            ? new Dictionary<string, (string OfficerCode, string? CostCenterCode)>(StringComparer.OrdinalIgnoreCase)
            : await dbContext.Officers
                .Where(o => o.OfficerId != null && employeeIds.Contains(o.OfficerId))
                .ToDictionaryAsync(
                    o => o.OfficerId!.Trim(),
                    o => (o.OfficerCode, o.CostCenterCode),
                    StringComparer.OrdinalIgnoreCase,
                    cancellationToken);

        // Left-join CostCenters on Officer.CostCenterCode. There is a known 8-digit vs 3-digit
        // mismatch between Officer.CostCenterCode (SSONTH) and CostCenter.Code (G7CNTR);
        // the join will often yield no match — that is expected and not an error.
        var costCenterCodes = officerMap.Values
            .Where(v => v.CostCenterCode != null)
            .Select(v => v.CostCenterCode!)
            .Distinct()
            .ToList();

        var costCenterMap = costCenterCodes.Count == 0
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            : await dbContext.CostCenters
                .Where(c => costCenterCodes.Contains(c.Code))
                .ToDictionaryAsync(
                    c => c.Code,
                    c => c.Description,
                    StringComparer.OrdinalIgnoreCase,
                    cancellationToken);

        return users.Select(u =>
        {
            (string OfficerCode, string? CostCenterCode)? officer =
                !string.IsNullOrWhiteSpace(u.EmployeeId) && officerMap.TryGetValue(u.EmployeeId.Trim(), out var o)
                    ? o
                    : null;
            var costCenterCode = officer?.CostCenterCode;

            var costCenterDesc = costCenterCode != null && costCenterMap.TryGetValue(costCenterCode, out var desc)
                ? desc
                : null;

            return new RequestorItemDto(
                EmployeeId: u.UserName ?? "",
                Name: $"{u.FirstName} {u.LastName}".Trim(),
                Email: u.Email,
                ContactNo: u.PhoneNumber,
                AoCode: officer?.OfficerCode,
                CostCenterCode: costCenterCode,
                CostCenterDescription: costCenterDesc,
                Department: u.Department);
        }).ToList();
    }
}
