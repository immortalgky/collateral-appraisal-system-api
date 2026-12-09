using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Api.Health;

/// <summary>
/// Serves the self-contained /health/ui page (embedded health-ui.html). Nothing server-side goes into it:
/// it fetches /health/ready, /health/external and /health/details itself, so what a viewer sees is decided by
/// those endpoints. The app sets no CSP elsewhere, so this route carries its own, pinning the page's single
/// inline script and style by hash instead of allowing inline code in general.
/// </summary>
public static partial class HealthUiPage
{
    private static readonly string Html = Load();
    private static readonly string Csp = BuildCsp(Html);

    public static IEndpointConventionBuilder MapHealthUi(this IEndpointRouteBuilder app) =>
        app.MapGet("/health/ui", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy = Csp;
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Content(Html, "text/html; charset=utf-8");
        }).AllowAnonymous();

    private static string Load()
    {
        var assembly = typeof(HealthUiPage).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("health-ui.html", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!, Encoding.UTF8);
        // Browsers hash inline code after normalising CRLF to LF, so serve (and hash) LF only.
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    private static string BuildCsp(string html)
    {
        static string Hash(string html, Regex block) =>
            "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(block.Match(html).Groups[1].Value))) + "'";

        return $"default-src 'none'; script-src {Hash(html, ScriptBlock())}; style-src {Hash(html, StyleBlock())}; " +
               "connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
    }

    [GeneratedRegex("<script>(.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex ScriptBlock();

    [GeneratedRegex("<style>(.*?)</style>", RegexOptions.Singleline)]
    private static partial Regex StyleBlock();
}
