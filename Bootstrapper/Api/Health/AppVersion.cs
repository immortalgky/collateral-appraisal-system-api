using System.Reflection;

namespace Api.Health;

/// <summary>
/// Build identity stamped into the Api assembly's InformationalVersion ("label+full git sha").
/// Shared by /health/details, GET /version and the Serilog AppVersion property so they cannot disagree.
/// </summary>
public static class AppVersion
{
    public static readonly string ReleaseId =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "unknown";

    public static readonly string Version = ReleaseId.Split('+')[0];

    // What ordinary signed-in users see (GET /version): label + 7-char sha. The full sha stays behind /health/details.
    public static readonly string ShortReleaseId =
        ReleaseId.Split('+') is [var label, { Length: > 7 } sha] ? $"{label}+{sha[..7]}" : ReleaseId;
}
