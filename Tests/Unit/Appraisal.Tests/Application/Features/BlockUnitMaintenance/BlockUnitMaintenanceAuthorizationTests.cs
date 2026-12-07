using Appraisal.Application.Features.BlockUnitMaintenance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Appraisal.Tests.Application.Features.BlockUnitMaintenance;

/// <summary>
/// Reads need BLOCK_UNIT_MAINT_VIEW and every write (the Excel preview included) needs BLOCK_UNIT_MAINT_EDIT.
/// Checked on the route metadata, so a VIEW-only user is denied PUT without a database or a running host:
/// the policy a route names is what the authorisation middleware enforces.
/// </summary>
public class BlockUnitMaintenanceAuthorizationTests
{
    [Theory]
    [InlineData("GetBlockUnitBookByNumber", "BlockUnitMaintenanceView")]
    [InlineData("DownloadBlockUnitsExcel", "BlockUnitMaintenanceView")]
    [InlineData("GetBlockUnitHistory", "BlockUnitMaintenanceView")]
    [InlineData("SaveBlockUnits", "BlockUnitMaintenanceEdit")]
    [InlineData("ClearBlockUnitOverride", "BlockUnitMaintenanceEdit")]
    [InlineData("PreviewBlockUnitsExcel", "BlockUnitMaintenanceEdit")]
    [InlineData("ApplyBlockUnitsExcel", "BlockUnitMaintenanceEdit")]
    public void EachRouteNamesItsPolicy(string routeName, string expectedPolicy)
    {
        // ISender must be a known service or minimal APIs try to bind it from the body.
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Substitute.For<MediatR.ISender>());
        var app = builder.Build();
        new BlockUnitMaintenanceEndpoints().AddRoutes(app);

        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(d => d.Endpoints)
            .Single(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == routeName);

        var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();
        Assert.Equal([expectedPolicy], policies);
    }
}
