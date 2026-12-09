using Api.Health;
using Carter;

namespace Api.Endpoints.Version;

public class GetVersionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        // Any signed-in SPA user (default "Spa" policy); never anonymous. Build label + short sha only (full sha is /health/details); no host or environment details.
        app.MapGet("/version", () => Results.Ok(new { AppVersion.Version, ReleaseId = AppVersion.ShortReleaseId }))
            .WithName("GetVersion")
            .WithTags("System")
            .WithSummary("Get the running API version")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .RequireAuthorization();
    }
}
