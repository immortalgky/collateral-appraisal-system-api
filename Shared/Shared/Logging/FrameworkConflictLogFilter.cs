using Serilog.Events;
using Shared.Exceptions;

namespace Shared.Logging;

/// <summary>
/// ASP.NET Core 9's ExceptionHandlerMiddleware logs "An unhandled exception has occurred while executing the
/// request." at Error for EVERY exception it sees, even when an <c>IExceptionHandler</c> turns it into a clean
/// response (the .NET 10 <c>SuppressDiagnosticsCallback</c> is not available here). A <see cref="ConflictException"/>
/// is a 409 the caller caused, already logged once at Warning by <c>CustomExceptionHandler</c>, so that framework
/// line is dropped. Every other exception, and every other logger, is untouched.
/// </summary>
public static class FrameworkConflictLogFilter
{
    public const string FrameworkSource = "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware";

    public static bool ShouldDrop(LogEvent logEvent) =>
        logEvent.Exception is ConflictException &&
        logEvent.Properties.TryGetValue("SourceContext", out var source) &&
        source is ScalarValue { Value: string name } && name == FrameworkSource;
}
