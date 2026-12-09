using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Schema;
using Xunit;

namespace Workflow.Tests.Workflow.Engine;

/// <summary>
/// The validator accepts a schema whose start is a single <c>StartActivity</c>-typed node without the
/// <c>isStartActivity</c> flag; the runtime must pick the same node instead of <c>Activities[0]</c>.
/// </summary>
public class FlowControlManagerStartActivityTests
{
    private readonly FlowControlManager _sut = new(Substitute.For<ILogger<FlowControlManager>>());

    private static WorkflowSchema Schema(params ActivityDefinition[] activities) => new()
    {
        Id = "s", Name = "s", Activities = activities.ToList(), Transitions = []
    };

    [Fact]
    public void ExplicitFlag_Wins()
    {
        var schema = Schema(
            new ActivityDefinition { Id = "typed", Type = ActivityTypes.StartActivity },
            new ActivityDefinition { Id = "flagged", Type = ActivityTypes.TaskActivity, IsStartActivity = true });

        _sut.GetStartActivity(schema).Id.Should().Be("flagged");
    }

    [Fact]
    public void NoFlag_SingleStartTypedNode_IsUsedEvenWhenNotFirst()
    {
        var schema = Schema(
            new ActivityDefinition { Id = "task", Type = ActivityTypes.TaskActivity },
            new ActivityDefinition { Id = "start", Type = ActivityTypes.StartActivity });

        _sut.GetStartActivity(schema).Id.Should().Be("start");
    }

    [Fact]
    public void NoFlag_NoStartTypedNode_FallsBackToFirst()
    {
        var schema = Schema(
            new ActivityDefinition { Id = "first", Type = ActivityTypes.TaskActivity },
            new ActivityDefinition { Id = "second", Type = ActivityTypes.TaskActivity });

        _sut.GetStartActivity(schema).Id.Should().Be("first");
    }

    [Fact]
    public void NoFlag_TwoStartTypedNodes_IsAmbiguous_FallsBackToFirst()
    {
        var schema = Schema(
            new ActivityDefinition { Id = "first", Type = ActivityTypes.TaskActivity },
            new ActivityDefinition { Id = "s1", Type = ActivityTypes.StartActivity },
            new ActivityDefinition { Id = "s2", Type = ActivityTypes.StartActivity });

        _sut.GetStartActivity(schema).Id.Should().Be("first");
    }
}
