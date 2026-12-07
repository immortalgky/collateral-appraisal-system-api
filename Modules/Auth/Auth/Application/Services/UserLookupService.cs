using System.Linq.Expressions;
using Auth.Contracts.Users;
using Auth.Domain;
using Auth.Domain.Companies;
using Auth.Domain.Identity;
using Auth.Domain.Organization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Shared.Time;

namespace Auth.Application.Services;

/// <summary>
/// Implements <see cref="IUserLookupService"/> using ASP.NET Identity's user store.
/// Returns first/last name (and company name when available) for a batch of usernames
/// in a single round-trip.
/// </summary>
public class UserLookupService(
    AuthDbContext db,
    UserManager<ApplicationUser> userManager,
    IDateTimeProvider dateTimeProvider) : IUserLookupService
{
    private const string CheckerGroupName = "IntAppraisalChecker";

    public async Task<IReadOnlyDictionary<string, UserLookupDto>> GetByUsernamesAsync(
        IEnumerable<string> usernames,
        CancellationToken cancellationToken)
    {
        var list = usernames
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (list.Length == 0)
            return new Dictionary<string, UserLookupDto>(StringComparer.OrdinalIgnoreCase);

        var users = await db.Set<ApplicationUser>()
            .Where(u => u.UserName != null && list.Contains(u.UserName))
            .GroupJoin(
                db.Set<Company>().Where(c => !c.IsDeleted),
                u => u.CompanyId,
                c => c.Id,
                (u, companies) => new { User = u, Companies = companies })
            .SelectMany(
                x => x.Companies.DefaultIfEmpty(),
                (x, company) => new UserLookupDto(
                    x.User.UserName!,
                    x.User.FirstName,
                    x.User.LastName,
                    company != null ? company.Name : null,
                    company != null ? company.NameLocal : null))
            .ToListAsync(cancellationToken);

        return users.ToDictionary(u => u.Username, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<string[]> GetUsernamesInRoleAsync(
        string role,
        Guid? companyId = null,
        CancellationToken ct = default)
    {
        var usersInRole = await userManager.GetUsersInRoleAsync(role);

        return usersInRole
            .Where(u => u.IsActive
                        && u.UserName != null
                        && (companyId == null || u.CompanyId == companyId))
            .Select(u => u.UserName!)
            .ToArray();
    }

    public async Task<string[]> GetUsernamesInGroupAsync(string groupName, CancellationToken ct = default) =>
        await Usable()
            .Where(InGroup(groupName)).Where(u => u.UserName != null)
            .Select(u => u.UserName!)
            .ToArrayAsync(ct);

    public async Task<IReadOnlyList<string>> GetEmailsInGroupAsync(string groupName, CancellationToken ct) =>
        await EmailsOf(UsableWithEmail().Where(InGroup(groupName)), ct);

    // Bank staff in the bank-wide group of that name. Fails closed: a Company-scoped or company-owned group of the same
    // name (Groups are unique on Name+Scope) and a company user in the Bank group never count. Goes through Groups so
    // its soft-delete filter applies.
    private Expression<Func<ApplicationUser, bool>> InGroup(string groupName) =>
        u => u.CompanyId == null && db.GroupUsers.Any(gu => gu.UserId == u.Id && db.Groups.Any(g => g.Id == gu.GroupId
            && g.Name == groupName && g.Scope == AuthScopes.Bank && g.CompanyId == null));

    public async Task<IReadOnlyList<string>> GetEmailsAsync(IEnumerable<string> usernames, CancellationToken ct)
    {
        var normalized = usernames.Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim().ToUpperInvariant()).Distinct().ToArray();
        if (normalized.Length == 0) return [];

        return await EmailsOf(UsableWithEmail().Where(u => normalized.Contains(u.NormalizedUserName)), ct);
    }

    public async Task<IReadOnlyList<string>> GetSupervisorEmailsAsync(string username, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username)) return [];
        var normalized = username.Trim().ToUpperInvariant();

        var teams = db.TeamMembers
            .Where(tm => db.Users.Any(u => u.Id == tm.UserId && u.NormalizedUserName == normalized)
                         && db.Teams.Any(t => t.Id == tm.TeamId && t.Scope == AuthScopes.Bank))
            .Select(tm => tm.TeamId);

        return await EmailsOf(UsableWithEmail().Where(InGroup(CheckerGroupName))
            .Where(u => db.TeamMembers.Any(tm => tm.UserId == u.Id && teams.Contains(tm.TeamId))), ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetNamesByEmailAsync(IEnumerable<string> emails, CancellationToken ct)
    {
        var wanted = emails.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Length == 0) return names;

        // Compared as EmailsOf returns it (trimmed; the collation ignores case). The same address held by several
        // users goes to the first by username, not by whatever order the database returns.
        var users = await UsableWithEmail().Where(u => wanted.Contains(u.Email!.Trim()))
            .OrderBy(u => u.UserName).ThenBy(u => u.Id)
            .Select(u => new { Email = u.Email!.Trim(), u.UserName, u.FirstName, u.LastName })
            .ToListAsync(ct);
        foreach (var u in users)
        {
            var name = $"{u.FirstName} {u.LastName}".Trim();
            if (name.Length == 0) name = u.UserName ?? "";
            if (name.Length > 0) names.TryAdd(u.Email, name);
        }

        return names;
    }

    /// <summary>Users who may use the system now (<see cref="ApplicationUser.IsUsable(DateTime)"/>).</summary>
    private IQueryable<ApplicationUser> Usable()
    {
        var now = dateTimeProvider.ApplicationNow;
        return db.Users.Where(u => u.IsActive && (u.AccessExpiresAt == null || u.AccessExpiresAt > now));
    }

    private IQueryable<ApplicationUser> UsableWithEmail() =>
        Usable().Where(u => u.Email != null && u.Email.Trim() != "");

    private static async Task<IReadOnlyList<string>> EmailsOf(IQueryable<ApplicationUser> users, CancellationToken ct)
    {
        var emails = await users.Select(u => u.Email!.Trim()).ToListAsync(ct);
        return emails.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<RequestorInfoDto?> GetRequestorAsync(string employeeId, CancellationToken ct = default)
    {
        var user = await db.Set<ApplicationUser>()
            .Where(u => u.UserName == employeeId && u.IsActive)
            .FirstOrDefaultAsync(ct);

        if (user is null) return null;

        // Left-join Officer on EmployeeId (AspNetUsers.EmployeeId == Officers.OfficerId)
        Officer? officer = null;
        if (!string.IsNullOrWhiteSpace(user.EmployeeId))
        {
            var officerId = user.EmployeeId.Trim(); // SQL ignores trailing spaces, but keep the parameter clean
            officer = await db.Set<Officer>()
                .Where(o => o.OfficerId == officerId)
                .FirstOrDefaultAsync(ct);
        }

        // Left-join CostCenter on Officer.CostCenterCode.
        // There is a known 8-digit vs 3-digit mismatch; a null result here is expected.
        string? costCenterDesc = null;
        if (officer?.CostCenterCode != null)
            costCenterDesc = await db.Set<CostCenter>()
                .Where(c => c.Code == officer.CostCenterCode)
                .Select(c => c.Description)
                .FirstOrDefaultAsync(ct);

        return new RequestorInfoDto(
            UserId: user.Id,
            EmployeeId: user.UserName ?? "",
            Name: $"{user.FirstName} {user.LastName}".Trim(),
            Email: user.Email,
            ContactNo: user.PhoneNumber,
            AoCode: officer?.OfficerCode,
            CostCenterCode: officer?.CostCenterCode,
            CostCenterDescription: costCenterDesc,
            Department: user.Department);
    }
}
