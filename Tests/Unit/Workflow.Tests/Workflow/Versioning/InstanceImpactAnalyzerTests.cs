using FluentAssertions;
using Workflow.Workflow.Models;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Versioning.SchemaDiffing;
using Xunit;
using InstanceImpactAnalyzer = Workflow.Workflow.Versioning.InstanceImpactAnalyzer;
using InstanceImpactInput = Workflow.Workflow.Versioning.InstanceImpactInput;
using BreakingChange = Workflow.Workflow.Models.BreakingChange;

namespace Workflow.Tests.Workflow.Versioning;

public class InstanceImpactAnalyzerTests
{
    private readonly InstanceImpactAnalyzer _analyzer = new();
    private readonly WorkflowSchemaDiffer _differ = new();

    [Fact]
    public void ClassifyActivities_NullActivityId_IsKeyedAsEmpty_NotAnException()
    {
        var schema = SimpleChain("a", "b");

        var result = _analyzer.ClassifyActivities(new string?[] { "a", null, string.Empty }!, schema, new List<BreakingChange>());

        result.Should().HaveCount(2).And.ContainKey("a").And.ContainKey(string.Empty);
        result[string.Empty].Should().Be(global::Workflow.Workflow.Versioning.InstanceImpactClassification.Safe);
    }

    [Fact]
    public void Classify_UnaffectedInstance_IsSafe()
    {
        var oldSchema = SimpleChain("a", "b", "c");
        var newSchema = SimpleChain("a", "b", "c", "d"); // pure addition — no breaking change
        var changes = _differ.Diff(oldSchema, newSchema);

        var instance = InstanceAt("a");

        var report = Analyze(new[] { instance }, oldSchema, newSchema, changes);

        report.SafeCount.Should().Be(1);
        report.UnsafeCount.Should().Be(0);
    }

    [Fact]
    public void Classify_InstanceAtRemovedNode_IsUnsafe()
    {
        var oldSchema = SimpleChain("a", "b", "c");
        // b removed in new schema
        var newSchema = BuildSchema(
            new[] { Activity("a"), Activity("c") },
            new[] { Transition("a", "c") });

        var changes = _differ.Diff(oldSchema, newSchema);
        var instance = InstanceAt("b");

        var report = Analyze(new[] { instance }, oldSchema, newSchema, changes);

        report.UnsafeCount.Should().Be(1);
        report.SafeCount.Should().Be(0);
    }

    [Fact]
    public void Classify_InstanceWithDownstreamRemovedNode_IsUnsafe()
    {
        var oldSchema = SimpleChain("a", "b", "c");
        // c removed — instance at "a" will reach it downstream.
        var newSchema = BuildSchema(
            new[] { Activity("a"), Activity("b") },
            new[] { Transition("a", "b") });

        var changes = _differ.Diff(oldSchema, newSchema);
        var instance = InstanceAt("a");

        var report = Analyze(new[] { instance }, oldSchema, newSchema, changes);

        report.UnsafeCount.Should().Be(1);
    }

    [Fact]
    public void Classify_OnlyPathRemovedViaTransition_IsUnsafe()
    {
        var oldSchema = BuildSchema(
            new[] { Activity("a"), Activity("b") },
            new[] { Transition("a", "b") });

        // transition removed, activity still exists in new schema
        var newSchema = BuildSchema(
            new[] { Activity("a"), Activity("b") },
            Array.Empty<TransitionDefinition>());

        var changes = _differ.Diff(oldSchema, newSchema);
        var instance = InstanceAt("a");

        var report = Analyze(new[] { instance }, oldSchema, newSchema, changes);

        report.UnsafeCount.Should().Be(1);
    }

    /// <summary>
    /// Quotation v1: an instance at rm-pick-winner has already completed admin-review-submissions, but
    /// `recall_shortlist` sends it straight back there, so a breaking change to that activity is Unsafe for it.
    /// (Skipping completed activities used to report it Safe.)
    /// </summary>
    [Fact]
    public void Classify_RouteBackLoop_ReturnsToACompletedActivity_IsUnsafe()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Workflow", "Fixtures", "LiveDefinitions", "quotation-v1-published.json"));
        var oldSchema = System.Text.Json.JsonSerializer.Deserialize<WorkflowSchema>(
            json, global::Workflow.Workflow.Infrastructure.Seed.WorkflowDefinitionSeedHelper.EngineJsonOptions)!;
        var changes = new List<BreakingChange> { BreakingChange.ActivityRemoved("admin-review-submissions", "removed") };

        var report = Analyze(new[] { InstanceAt("rm-pick-winner") }, oldSchema, oldSchema, changes);

        report.UnsafeCount.Should().Be(1);
        report.SafeCount.Should().Be(0);
    }

    [Fact]
    public void ComputeReachable_FollowsOnlyNormalAndConditionalEdges()
    {
        var schema = BuildSchema(
            new[] { Activity("a"), Activity("b"), Activity("c") },
            new[]
            {
                Transition("a", "b"),
                new TransitionDefinition { Id = "x", From = "b", To = "c", Type = TransitionType.Exception }
            });

        _analyzer.ComputeReachable(schema, "a").Should().BeEquivalentTo(["a", "b"]);
    }

    [Fact]
    public void Counts_CoverEveryInstance_WhileTheSampleStaysCapped()
    {
        var oldSchema = SimpleChain("a", "b");
        var newSchema = BuildSchema(new[] { Activity("a") }, Array.Empty<TransitionDefinition>()); // b removed
        var changes = _differ.Diff(oldSchema, newSchema);
        var sample = Enumerable.Range(0, 80).Select(_ => InstanceAt("b")).ToList();

        var report = _analyzer.Analyze(
            [new global::Workflow.Workflow.Versioning.ActivityInstanceCount("a", 105_000),
             new global::Workflow.Workflow.Versioning.ActivityInstanceCount("b", 292)],
            sample, oldSchema, newSchema, changes);

        report.SafeCount.Should().Be(0, "a reaches b, which was removed");
        report.UnsafeCount.Should().Be(105_292);
        report.Sample.Should().HaveCount(50);
    }

    [Fact]
    public void ComputeBreakingChangeHash_StableForPermutedInputs()
    {
        var changes1 = new List<BreakingChange>
        {
            BreakingChange.ActivityRemoved("b", "b removed"),
            BreakingChange.ActivityRemoved("a", "a removed")
        };
        var changes2 = new List<BreakingChange>
        {
            BreakingChange.ActivityRemoved("a", "a removed"),
            BreakingChange.ActivityRemoved("b", "b removed")
        };

        var hash1 = _analyzer.ComputeBreakingChangeHash(changes1);
        var hash2 = _analyzer.ComputeBreakingChangeHash(changes2);

        hash1.Should().NotBeEmpty();
        hash1.Should().Be(hash2);
    }

    private global::Workflow.Workflow.Versioning.PublishImpactReport Analyze(
        IReadOnlyList<InstanceImpactInput> instances, WorkflowSchema oldSchema, WorkflowSchema newSchema,
        IReadOnlyList<BreakingChange> changes) =>
        _analyzer.Analyze(
            instances.GroupBy(i => i.CurrentActivityId)
                .Select(g => new global::Workflow.Workflow.Versioning.ActivityInstanceCount(g.Key, g.Count())).ToList(),
            instances.Take(InstanceImpactAnalyzer.SampleLimit).ToList(), oldSchema, newSchema, changes);

    private static InstanceImpactInput InstanceAt(string activityId) =>
        new(Guid.NewGuid(), activityId, DateTime.Now);

    private static ActivityDefinition Activity(string id) => new()
    {
        Id = id,
        Name = id,
        Type = "TaskActivity",
        Description = id
    };

    private static TransitionDefinition Transition(string from, string to) => new()
    {
        Id = $"{from}->{to}",
        From = from,
        To = to
    };

    private static WorkflowSchema SimpleChain(params string[] ids)
    {
        var activities = ids.Select(Activity).ToList();
        var transitions = new List<TransitionDefinition>();
        for (var i = 0; i < ids.Length - 1; i++)
            transitions.Add(Transition(ids[i], ids[i + 1]));
        return BuildSchema(activities, transitions);
    }

    private static WorkflowSchema BuildSchema(
        IReadOnlyList<ActivityDefinition> activities,
        IReadOnlyList<TransitionDefinition> transitions)
        => new()
        {
            Id = "test",
            Name = "test",
            Description = "test",
            Category = "test",
            Activities = activities.ToList(),
            Transitions = transitions.ToList()
        };
}
