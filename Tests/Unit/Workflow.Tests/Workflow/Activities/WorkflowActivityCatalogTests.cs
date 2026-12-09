using FluentAssertions;
using NSubstitute;
using Workflow.Workflow.Activities.Factories;
using Workflow.Workflow.Schema;
using Xunit;

namespace Workflow.Tests.Workflow.Activities;

/// <summary>
/// The builder reads <c>GET /api/workflows/activity-types/{type}</c> to know which property keys an
/// activity understands. Those keys must be the ones the runtime actually reads (see be-audit §2b),
/// otherwise the palette drifts from the engine again (it used to advertise <c>assignmentStrategy</c>,
/// <c>fanOutKey</c> and a numeric <c>timeoutDuration</c>, none of which the runtime reads).
/// </summary>
public class WorkflowActivityCatalogTests
{
    private readonly WorkflowActivityFactory _factory = new(Substitute.For<IServiceProvider>());

    /// <summary>
    /// Every property key read at runtime for TaskActivity: TaskActivity.cs, WorkflowActivityBase (actions),
    /// AssignmentPipeline / AssignmentContextBuilder / VariableAssigneeSelector / ActivityAssignmentRules,
    /// RequireNoActiveQuotationStep and ActivityFollowupHelpers.
    /// </summary>
    private static readonly string[] TaskActivityRuntimeKeys =
    [
        "activityName",
        "assigneeGroup",
        "taskType",
        "customAssignmentService",
        "inputMappings",
        "outputMappings",
        "decisionConditions",
        "assignee",
        "assignmentStrategies",
        "initialAssignmentStrategies",
        "revisitAssignmentStrategies",
        "timeoutDuration",
        "actions",
        "teamIdVariable",
        "assigneeVariable",
        "assignedTypeVariable",
        "assignmentRules",
        "sameAssigneeAsActivity",
        "canRaiseFollowup",
        "canRaiseQuotation"
    ];

    private HashSet<string> Keys(string type) =>
        _factory.GetActivityTypeDefinition(type).Properties.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void TaskActivity_CatalogContainsEveryKeyTheRuntimeReads()
    {
        var catalog = Keys(ActivityTypes.TaskActivity);

        TaskActivityRuntimeKeys.Except(catalog).Should().BeEmpty("the palette must offer every key the engine reads");
        catalog.Should().NotContain(["assignmentStrategy", "requiresApproval", "formFields"],
            "these are not read by the runtime (assignmentStrategy is only a legacy pipeline alias)");
    }

    [Fact]
    public void TaskActivity_TimeoutIsAnIso8601DurationString()
    {
        var timeout = _factory.GetActivityTypeDefinition(ActivityTypes.TaskActivity).Properties
            .Single(p => p.Name == "timeoutDuration");

        timeout.Type.Should().Be("string");
        timeout.Description.Should().Contain("PT72H");
    }

    [Fact]
    public void TaskActivity_StrategiesAreArrays()
    {
        var props = _factory.GetActivityTypeDefinition(ActivityTypes.TaskActivity).Properties.ToDictionary(p => p.Name);

        props["assignmentStrategies"].Type.Should().Be("array");
        props["initialAssignmentStrategies"].Type.Should().Be("array");
        props["revisitAssignmentStrategies"].Type.Should().Be("array");
        props["actions"].Type.Should().Be("array");
        props["decisionConditions"].Type.Should().Be("object");
        props["assignmentRules"].Type.Should().Be("object");
    }

    [Fact]
    public void FanOutTaskActivity_UsesRuntimeKeyNames()
    {
        var catalog = Keys(ActivityTypes.FanOutTaskActivity);

        catalog.Should().Contain(["fanOutVariable", "stages", "activityName", "dueAtVariable", "initialStage", "onTimeout", "assigneeGroup"]);
        catalog.Should().NotContain("fanOutKey");
    }

    [Fact]
    public void FanOutTaskActivity_RequiredFlagsAgreeWithValidateAsync()
    {
        // ValidateAsync requires fanOutVariable; stages are optional (legacy single-group mode) and any
        // stage given needs a name and an assigneeGroup.
        var props = _factory.GetActivityTypeDefinition(ActivityTypes.FanOutTaskActivity).Properties.ToDictionary(p => p.Name);

        props["fanOutVariable"].Required.Should().BeTrue();
        props["stages"].Required.Should().BeFalse();
        props["assigneeGroup"].Description.Should().Contain("Legacy");
    }

    [Fact]
    public void ApprovalActivity_ExposesVoteMovements()
    {
        var props = _factory.GetActivityTypeDefinition(ActivityTypes.ApprovalActivity).Properties.ToDictionary(p => p.Name);

        props.Should().ContainKey("voteMovements");
        props["majority"].Description.Should().Contain("targetVote");
    }

    [Fact]
    public void EndActivity_HasNoProperties()
    {
        // completionMessage in old JSON is never read by the runtime; the catalog must not advertise it.
        Keys(ActivityTypes.EndActivity).Should().BeEmpty();
    }

    [Fact]
    public void EveryRegisteredActivityTypeHasACatalogEntry()
    {
        foreach (var type in _factory.GetAvailableActivityTypes())
        {
            var act = () => _factory.GetActivityTypeDefinition(type);
            act.Should().NotThrow($"'{type}' is runnable but the builder could not describe it");
        }
    }
}
