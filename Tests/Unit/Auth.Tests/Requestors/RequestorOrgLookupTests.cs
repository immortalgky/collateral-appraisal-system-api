using Auth.Application.Features.Requestors.SearchRequestors;
using Auth.Application.Services;
using Auth.Domain.Identity;
using Auth.Domain.Organization;
using Auth.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shared.Time;

namespace Auth.Tests.Requestors;

/// <summary>
/// Requestor org (AO code, cost center) resolves via AspNetUsers.EmployeeId == Officers.OfficerId.
/// InMemory compares strings exactly, so only a padded EmployeeId can be covered here; a padded OfficerId
/// matches only on SQL Server (trailing spaces ignored), which the trimmed dictionary key then handles.
/// </summary>
public class RequestorOrgLookupTests
{
    private static AuthDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AuthDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<AuthDbContext> SeedAsync(string? employeeId, string officerId = "E0001")
    {
        var db = NewDb();
        db.Officers.Add(Officer.Create("A01", officerId: officerId, costCenterCode: "CC1"));
        db.CostCenters.Add(CostCenter.Create("CC1", "Cost Center One"));
        db.Users.Add(new ApplicationUser { UserName = "jdoe", FirstName = "J", LastName = "Doe", EmployeeId = employeeId });
        await db.SaveChangesAsync();
        return db;
    }

    private static Task<List<RequestorItemDto>> Build(AuthDbContext db) =>
        new SearchRequestorsQueryHandler(null!, db).BuildRequestorItemsAsync([db.Users.Single()], CancellationToken.None);

    [Theory]
    [InlineData("E0001", "E0001")]
    [InlineData("E0001  ", "E0001")] // padded EmployeeId
    public async Task Search_matching_officer_gives_officer_code_and_cost_center(string employeeId, string officerId)
    {
        await using var db = await SeedAsync(employeeId, officerId);

        var item = Assert.Single(await Build(db));

        Assert.Equal("A01", item.AoCode);
        Assert.Equal("CC1", item.CostCenterCode);
        Assert.Equal("Cost Center One", item.CostCenterDescription);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("E9999")]
    public async Task Search_user_without_a_matching_employee_id_gets_nulls(string? employeeId)
    {
        await using var db = await SeedAsync(employeeId);

        var item = Assert.Single(await Build(db));

        Assert.Null(item.AoCode);
        Assert.Null(item.CostCenterCode);
    }

    [Theory]
    [InlineData("E0001")]
    [InlineData("E0001  ")]
    public async Task GetRequestor_matching_officer_gives_officer_code_and_cost_center(string employeeId)
    {
        await using var db = await SeedAsync(employeeId);

        var info = await new UserLookupService(db, null!, Substitute.For<IDateTimeProvider>())
            .GetRequestorAsync("jdoe");

        Assert.NotNull(info);
        Assert.Equal("A01", info.AoCode);
        Assert.Equal("CC1", info.CostCenterCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GetRequestor_blank_employee_id_gives_null_ao_code(string? employeeId)
    {
        await using var db = await SeedAsync(employeeId, officerId: "");

        var info = await new UserLookupService(db, null!, Substitute.For<IDateTimeProvider>())
            .GetRequestorAsync("jdoe");

        Assert.NotNull(info);
        Assert.Null(info.AoCode);
    }
}
