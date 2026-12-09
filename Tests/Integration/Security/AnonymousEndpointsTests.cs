using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Integration.Fixtures;
using Integration.WebApplicationFactories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Integration.Security;

/// <summary>
/// Guards every module's endpoints against silently opting out of the fallback authorization policy
/// (login required): the set of endpoints carrying IAllowAnonymous must equal an explicit allowlist.
/// One live request proves the fallback policy itself is active.
/// </summary>
[Collection("Integration")]
public class AnonymousEndpointsTests(IntegrationTestFixture fixture)
{
    // Every endpoint allowed to skip the fallback login policy, as "METHOD template" ("ANY" when the
    // endpoint has no HTTP method metadata). Anything else carrying IAllowAnonymous fails the test.
    private static readonly string[] AnonymousAllowlist =
    [
        "GET /auth/login",                     // starts the browser sign-in (redirect to the IdP)
        "POST /auth/logout",                   // ends the caller's own cookie session; must work for an expired one
        "GET /documents/{id:guid}/download",   // new-tab downloads cannot send a Bearer header
        "POST /api/v1/appraisals/result",      // legacy AS400 contract
        "GET connect/authorize",               // OpenIddict controller, [AllowAnonymous]
        "POST connect/token",                  // OpenIddict controller, [AllowAnonymous]
        "GET connect/logout",                  // OpenIddict controller, [AllowAnonymous]
        "POST connect/logout",                 // OpenIddict controller, [AllowAnonymous]
        "ANY Account/Login",                   // interactive login page, [AllowAnonymous]
        "ANY Account/TwoFactor",               // second sign-in step (authenticator or recovery code), [AllowAnonymous]
        "ANY Account/TwoFactorSetup",          // forced authenticator enrolment during sign-in, [AllowAnonymous]
        "ANY Account/Passkey",                 // passkey sign-in page, [AllowAnonymous]
        "ANY Account/AccessDenied",            // interactive access-denied page, [AllowAnonymous]
        "GET /openapi/{documentName}.json",    // Program.cs: MapOpenApi().AllowAnonymous()
        "ANY /health",                         // Program.cs: load balancer / monitoring probes
        "ANY /health/live",                    // Program.cs
        "ANY /health/ready",                   // Program.cs
        "ANY /health/external",                // Program.cs
        "GET /",                               // Program.cs: temporary redirect to /health/ui (IIS Manager > Browse)
        "GET /health/ui",                      // Program.cs: static dashboard page, reads the endpoints above
        "ANY /hangfire/{**path}",              // anonymous only in Development (HangfireExtensions.cs); the test host always runs as Development
    ];

    // Program.cs: MapScalarApiReference().AllowAnonymous() also covers Scalar's static assets.
    private const string ScalarRoot = "GET /scalar";
    private const string ScalarAssets = "GET /scalar/";

    private static IEnumerable<string> Keys(RouteEndpoint e)
    {
        var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
        return methods is { Count: > 0 }
            ? methods.Select(m => $"{m} {e.RoutePattern.RawText}")
            : [$"ANY {e.RoutePattern.RawText}"];
    }

    [Fact]
    public async Task Endpoints_RequireLogin_AndOnlyAllowlistedOnesAreAnonymous()
    {
        await using var factory = new AnonymousWebApplicationFactory(
            fixture.ConnectionString, fixture.RabbitMq.GetConnectionString());
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>().ToList();

        var anonymous = endpoints
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .SelectMany(Keys)
            .Where(k => k != ScalarRoot && !k.StartsWith(ScalarAssets))
            .ToList();
        anonymous.Should().BeEquivalentTo(AnonymousAllowlist);

        // The fallback policy itself is active: an endpoint without IAllowAnonymous rejects an anonymous caller.
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/requests", TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // /health/details names hosts and exceptions, so it must not be reachable anonymously.
        using var details = await client.GetAsync("/health/details", TestContext.Current.CancellationToken);
        details.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // The site root sends anonymous visitors (IIS Manager > Browse) to the health page.
        using var root = await client.GetAsync("/", TestContext.Current.CancellationToken);
        root.StatusCode.Should().Be(HttpStatusCode.Redirect);
        root.Headers.Location!.OriginalString.Should().Be("/health/ui");

        using var ui = await client.GetAsync("/health/ui", TestContext.Current.CancellationToken);
        ui.StatusCode.Should().Be(HttpStatusCode.OK);
        ui.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        // The CSP must pin exactly the page's inline script and style, or the browser blocks them.
        var csp = ui.Headers.GetValues("Content-Security-Policy").Single();
        var html = await ui.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        foreach (var (tag, directive) in new[] { ("script", "script-src"), ("style", "style-src") })
        {
            var inline = Regex.Match(html, $"<{tag}>(.*?)</{tag}>", RegexOptions.Singleline).Groups[1].Value;
            var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(inline)));
            csp.Should().Contain($"{directive} 'sha256-{hash}'");
        }
    }
}
