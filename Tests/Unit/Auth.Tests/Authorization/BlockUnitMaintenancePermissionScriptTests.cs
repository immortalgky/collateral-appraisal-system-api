namespace Auth.Tests.Authorization;

/// <summary>
/// The C# seeder does not run outside Development, so the permission codes the endpoints read by name reach
/// UAT/PRD through a DbUp script. Admin and IntAdmin get permissions only when the role is created, so the script
/// has to grant the codes to both.
/// </summary>
public class BlockUnitMaintenancePermissionScriptTests
{
    private static string Script()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "Database", "Migration", "Scripts")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var file = Directory.GetFiles(
            Path.Combine(dir.FullName, "Database", "Migration", "Scripts"), "*SeedData_BlockUnitMaintenancePermissions.sql");
        return File.ReadAllText(Assert.Single(file));
    }

    [Fact]
    public void Script_CreatesBothCodes_AndGrantsThemToIntAdminAndAdmin_OnlyWhenMissing()
    {
        var sql = Script();

        Assert.Contains("N'BLOCK_UNIT_MAINT_VIEW'", sql);
        Assert.Contains("N'BLOCK_UNIT_MAINT_EDIT'", sql);
        Assert.Contains("r.Name IN (N'IntAdmin', N'Admin')", sql);
        Assert.True(System.Text.RegularExpressions.Regex.Matches(sql, "NOT EXISTS").Count >= 2);
    }
}
