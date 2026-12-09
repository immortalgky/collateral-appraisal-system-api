using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Api.Health;

/// <summary>
/// Writes health reports in the IETF draft "Health Check Response Format for HTTP APIs"
/// (draft-inadarei-api-health-check). The anonymous form carries only status and per-check timings; the
/// "detailed" form (localhost or LOGS_VIEW) adds version, build, node name and an <c>output</c> per check.
/// </summary>
public static class HealthResponseWriter
{
    private static readonly string ReleaseId =
        typeof(HealthResponseWriter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "unknown";

    private static readonly string Version = ReleaseId.Split('+')[0];

    // Anything not listed is "component".
    private static readonly Dictionary<string, string> ComponentTypes = new()
    {
        ["sqlserver"] = "datastore",
        ["redis"] = "cache/datastore",
        ["ldap"] = "system",
        ["smtp"] = "system",
        ["sftp-inbound"] = "system",
        ["sftp-outbound"] = "system",
    };

    public static Task WriteAsync(HttpContext context, HealthReport report) => Write(context, report, false);

    public static Task WriteDetailedAsync(HttpContext context, HealthReport report) => Write(context, report, true);

    public static string ToStatus(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "pass",
        HealthStatus.Degraded => "warn",
        _ => "fail",
    };

    private static async Task Write(HttpContext context, HealthReport report, bool detailed)
    {
        context.Response.ContentType = "application/health+json";
        context.Response.Headers.CacheControl = "no-store";

        // Local time with offset: the project never shows UTC (prod runs ForceUtc=false).
        var now = DateTimeOffset.Now;
        await using var json = new Utf8JsonWriter(context.Response.Body);
        json.WriteStartObject();
        json.WriteString("status", ToStatus(report.Status));
        json.WriteString("serviceId", "cas-api");
        json.WriteString("time", now);
        // Build and host identity help an attacker pick exploits, so only the detailed (gated) form carries them.
        if (detailed)
        {
            json.WriteString("version", Version);
            json.WriteString("releaseId", ReleaseId);
            json.WriteString("node", Environment.MachineName);
            json.WriteNumber("totalDurationMs", report.TotalDuration.TotalMilliseconds);
        }

        json.WriteStartObject("checks");
        foreach (var (name, entry) in report.Entries)
        {
            json.WriteStartArray(name);
            json.WriteStartObject();
            json.WriteString("componentType", ComponentTypes.GetValueOrDefault(name, "component"));
            json.WriteString("status", ToStatus(entry.Status));
            json.WriteNumber("observedValue", Math.Round(entry.Duration.TotalMilliseconds));
            json.WriteString("observedUnit", "ms");
            json.WriteString("time", now);
            // Switched off in config: still "pass" (no HTTP change), but the page shows it as Disabled, not as a 0 ms success.
            // Set by the checks via Data["state"]="disabled". Not sensitive, so it is in the anonymous form too.
            if (entry.Data.TryGetValue("state", out var state) && state is "disabled")
                json.WriteBoolean("disabled", true);
            if (detailed)
                json.WriteString("output", string.Join(" | ",
                    new[] { entry.Description, entry.Exception?.Message }.Where(s => !string.IsNullOrEmpty(s))));
            json.WriteEndObject();
            json.WriteEndArray();
        }
        json.WriteEndObject();
        json.WriteEndObject();
    }
}
