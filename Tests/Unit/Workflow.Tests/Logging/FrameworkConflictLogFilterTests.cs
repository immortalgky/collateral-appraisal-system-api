using FluentAssertions;
using Serilog.Events;
using Serilog.Parsing;
using Shared.Exceptions;
using Shared.Logging;
using Xunit;

namespace Workflow.Tests.Logging;

public class FrameworkConflictLogFilterTests
{
    private static LogEvent Event(Exception? ex, string? source) =>
        new(DateTimeOffset.Now, LogEventLevel.Error, ex, new MessageTemplateParser().Parse("x"),
            source is null ? [] : [new LogEventProperty("SourceContext", new ScalarValue(source))]);

    [Fact]
    public void TheFrameworkErrorLineForAConflictException_IsDropped() =>
        FrameworkConflictLogFilter.ShouldDrop(Event(new ConflictException("c"), FrameworkConflictLogFilter.FrameworkSource))
            .Should().BeTrue();

    [Fact]
    public void OtherExceptionsFromTheSameLogger_AreKept() =>
        FrameworkConflictLogFilter.ShouldDrop(Event(new InvalidOperationException(), FrameworkConflictLogFilter.FrameworkSource))
            .Should().BeFalse();

    [Fact]
    public void AConflictExceptionLoggedByAnythingElse_IsKept()
    {
        FrameworkConflictLogFilter.ShouldDrop(Event(new ConflictException("c"), "Shared.Exceptions.Handler.CustomExceptionHandler")).Should().BeFalse();
        FrameworkConflictLogFilter.ShouldDrop(Event(new ConflictException("c"), null)).Should().BeFalse();
    }
}
