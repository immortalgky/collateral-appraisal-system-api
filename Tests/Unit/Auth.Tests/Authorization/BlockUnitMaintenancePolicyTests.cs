using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Auth.Tests.Authorization;

/// <summary>
/// The Block Unit Maintenance endpoints name their policies as strings. A typo between the endpoint and
/// AuthModule's registration would only show up as a 500 at runtime, so check the registered policies.
/// </summary>
public class BlockUnitMaintenancePolicyTests
{
    [Theory]
    [InlineData("BlockUnitMaintenanceView", "BLOCK_UNIT_MAINT_VIEW")]
    [InlineData("BlockUnitMaintenanceEdit", "BLOCK_UNIT_MAINT_EDIT")]
    public async Task Policy_IsRegistered_AndRequiresItsPermissionClaim(string policyName, string permissionCode)
    {
        var services = new ServiceCollection();
        services.AddAuthorizationBuilder().AddPolicies(allowDevBypass: false);
        using var provider = services.BuildServiceProvider();

        var policy = await provider.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync(policyName);

        Assert.NotNull(policy);
        var claim = Assert.Single(policy.Requirements.OfType<ClaimsAuthorizationRequirement>());
        Assert.Equal("permissions", claim.ClaimType);
        Assert.Equal([permissionCode], claim.AllowedValues);
    }
}
