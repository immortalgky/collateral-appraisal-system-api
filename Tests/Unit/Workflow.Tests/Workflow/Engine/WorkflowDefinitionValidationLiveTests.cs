using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shared.Time;
using Workflow.Data;
using Workflow.Workflow.Activities.Factories;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Infrastructure.Seed;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using Xunit;

namespace Workflow.Tests.Workflow.Engine;

/// <summary>
/// The validator against REAL activity classes (not mocks). The first group loads definitions exported
/// from the live dev database (Fixtures/LiveDefinitions/*.json): a new publish-time rule must never make
/// a definition that is already running unpublishable. The second group covers the Fork/Join/Fan-out rules.
/// </summary>
public class WorkflowDefinitionValidationLiveTests
{
    private readonly WorkflowEngine _engine;

    public WorkflowDefinitionValidationLiveTests()
    {
        var factory = new WorkflowActivityFactory(new AutoSubstituteServiceProvider());
        _engine = new WorkflowEngine(
            factory,
            Substitute.For<IFlowControlManager>(),
            Substitute.For<IWorkflowLifecycleManager>(),
            Substitute.For<IWorkflowPersistenceService>(),
            Substitute.For<IWorkflowStateManager>(),
            Substitute.For<IWorkflowDefinitionVersionRepository>(),
            Substitute.For<IDateTimeProvider>(),
            [],
            [],
            Substitute.For<ILogger<WorkflowEngine>>());
    }

    public static TheoryData<string> LiveFixtures()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Workflow", "Fixtures", "LiveDefinitions"), "*.json"))
            data.Add(Path.GetFileName(file));
        return data;
    }

    [Fact]
    public void LiveFixtures_AreCopiedToTheOutput()
    {
        LiveFixtures().Should().HaveCountGreaterOrEqualTo(6); // collateral v4/v5, quotation, fee, followup...
    }

    [Theory]
    [MemberData(nameof(LiveFixtures))]
    public async Task LiveDefinition_HasNoValidationErrors(string fixture)
    {
        var json = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Workflow", "Fixtures", "LiveDefinitions", fixture),
            TestContext.Current.CancellationToken);
        var schema = JsonSerializer.Deserialize<WorkflowSchema>(json, WorkflowDefinitionSeedHelper.EngineJsonOptions)!;

        var result = await _engine.ValidateWorkflowDefinitionAsync(schema, TestContext.Current.CancellationToken);

        result.IsValid.Should().BeTrue(Describe(result));
        result.Errors.Should().NotContain(e => e.Code == WorkflowValidationCodes.UnknownDecisionVariable, Describe(result));
    }

    // ── Fork / Join ────────────────────────────────────────────────────────

    [Fact]
    public async Task ForkJoin_WellFormed_IsValid()
    {
        var result = await Validate(ForkJoinSchema());

        result.IsValid.Should().BeTrue(Describe(result));
    }

    [Fact]
    public async Task Fork_BranchWithoutBranchIdTransition_IsReported()
    {
        var result = await Validate(ForkJoinSchema(
            "{ \"id\": \"f-b\", \"from\": \"fork\", \"to\": \"task-b\", \"type\": \"Normal\", \"properties\": {} }",
            replaceTransition: "f-b"));

        result.Errors.Should().ContainSingle(e =>
            e.Code == WorkflowValidationCodes.ForkBranchWithoutTransition && e.ActivityId == "fork" &&
            e.Message.Contains("'b'"));
    }

    [Fact]
    public async Task Fork_DuplicateOrBlankBranchIds_AreReported()
    {
        var result = await Validate(ForkJoinSchema(branches: "[{\"id\":\"a\",\"name\":\"A\"},{\"id\":\"a\",\"name\":\"A2\"}]"));

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ActivityInvalid && e.Message.Contains("Duplicate branch ID"));

        result = await Validate(ForkJoinSchema(branches: "[{\"id\":\"\",\"name\":\"A\"}]"));
        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ActivityInvalid);
    }

    [Fact]
    public async Task Fork_WithNoBranches_IsReported()
    {
        var result = await Validate(ForkJoinSchema(branches: "[]"));

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ActivityInvalid && e.Message.Contains("at least one branch"));
    }

    [Fact]
    public async Task Join_ForkIdNotAForkActivity_IsReported()
    {
        var result = await Validate(ForkJoinSchema(joinForkId: "task-a"));

        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.JoinWithoutFork && e.ActivityId == "join");
    }

    [Fact]
    public async Task Join_WithoutForkId_IsReported()
    {
        var result = await Validate(ForkJoinSchema(joinForkId: ""));

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ActivityInvalid && e.ActivityId == "join");
    }

    // ── Fan-out ────────────────────────────────────────────────────────────

    [Fact]
    public async Task FanOut_WithoutFanOutVariable_IsReported()
    {
        var result = await Validate(FanOutSchema("{}"));

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ActivityInvalid && e.Message.Contains("fanOutVariable"));
    }

    [Fact]
    public async Task FanOut_InitialStageNotInStages_IsReported()
    {
        var result = await Validate(FanOutSchema(
            "{ \"fanOutVariable\": \"ids\", \"initialStage\": \"nope\", \"stages\": [{ \"name\": \"maker\", \"assigneeGroup\": \"ExtAdmin\" }] }"));

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ActivityInvalid && e.Message.Contains("initialStage"));
    }

    [Fact]
    public async Task FanOut_StageWithoutAssigneeGroup_IsReported()
    {
        var result = await Validate(FanOutSchema(
            "{ \"fanOutVariable\": \"ids\", \"stages\": [{ \"name\": \"maker\", \"assigneeGroup\": \"ExtAdmin\" }, { \"name\": \"checker\" }] }"));

        result.Errors.Should().Contain(e => e.Code == WorkflowValidationCodes.ActivityInvalid && e.Message.Contains("assigneeGroup"));
    }

    [Fact]
    public async Task FanOut_LegacySingleGroup_IsValid()
    {
        var result = await Validate(FanOutSchema("{ \"fanOutVariable\": \"ids\", \"assigneeGroup\": \"ExtAdmin\" }"));

        result.IsValid.Should().BeTrue(Describe(result));
    }

    // ── helpers ────────────────────────────────────────────────────────────

    private Task<WorkflowValidationResult> Validate(string schemaJson) =>
        _engine.ValidateWorkflowDefinitionAsync(
            JsonSerializer.Deserialize<WorkflowSchema>(schemaJson, WorkflowDefinitionSeedHelper.EngineJsonOptions)!,
            TestContext.Current.CancellationToken);

    private static string Describe(WorkflowValidationResult result) =>
        string.Join(Environment.NewLine, result.Errors.Select(e => $"{e.Code} [{e.ActivityId}/{e.TransitionId}] {e.Message}"));

    private static string TaskJson(string id) => $$"""
        { "id": "{{id}}", "name": "{{id}}", "type": "TaskActivity",
          "properties": { "activityName": "{{id}}", "assigneeGroup": "G", "actions": [{ "value": "done", "label": "Done" }] } }
        """;

    /// <summary>Start -> Fork(a, b) -> task-a / task-b -> Join -> End.</summary>
    private static string ForkJoinSchema(string? transitionOverride = null, string? replaceTransition = null,
        string branches = "[{\"id\":\"a\",\"name\":\"A\"},{\"id\":\"b\",\"name\":\"B\"}]", string joinForkId = "fork")
    {
        var transitions = new List<string>
        {
            """{ "id": "s-f", "from": "start", "to": "fork", "type": "Normal", "properties": {} }""",
            """{ "id": "f-a", "from": "fork", "to": "task-a", "type": "Normal", "properties": { "branchId": "a" } }""",
            """{ "id": "f-b", "from": "fork", "to": "task-b", "type": "Normal", "properties": { "branchId": "b" } }""",
            """{ "id": "a-j", "from": "task-a", "to": "join", "type": "Normal", "properties": {} }""",
            """{ "id": "b-j", "from": "task-b", "to": "join", "type": "Normal", "properties": {} }""",
            """{ "id": "j-e", "from": "join", "to": "end", "type": "Normal", "properties": {} }""",
        };
        if (replaceTransition is not null)
            transitions[transitions.FindIndex(t => t.Contains($"\"{replaceTransition}\""))] = transitionOverride!;

        return $$"""
            { "id": "wf", "name": "wf", "category": "c",
              "activities": [
                { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
                { "id": "fork", "name": "fork", "type": "ForkActivity", "properties": { "forkType": "all", "branches": {{branches}} } },
                {{TaskJson("task-a")}},
                {{TaskJson("task-b")}},
                { "id": "join", "name": "join", "type": "JoinActivity", "properties": { "forkId": "{{joinForkId}}", "joinType": "all" } },
                { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
              ],
              "transitions": [ {{string.Join(",", transitions)}} ] }
            """;
    }

    private static string FanOutSchema(string fanOutProperties) => $$"""
        { "id": "wf", "name": "wf", "category": "c",
          "activities": [
            { "id": "start", "name": "start", "type": "StartActivity", "isStartActivity": true, "properties": {} },
            { "id": "fan", "name": "fan", "type": "FanOutTaskActivity", "properties": {{fanOutProperties}} },
            { "id": "end", "name": "end", "type": "EndActivity", "isEndActivity": true, "properties": {} }
          ],
          "transitions": [
            { "id": "s-f", "from": "start", "to": "fan", "type": "Normal", "properties": {} },
            { "id": "f-e", "from": "fan", "to": "end", "type": "Normal", "properties": {} }
          ] }
        """;

    /// <summary>
    /// Resolves every interface an activity constructor asks for with an NSubstitute double and every
    /// ILogger&lt;T&gt; with a null logger, so real activity classes can be built just to run ValidateAsync.
    /// </summary>
    private sealed class AutoSubstituteServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>))
                return Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(serviceType.GetGenericArguments()));
            if (serviceType == typeof(WorkflowDbContext))
                return new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            // Concrete types (including the activities themselves) fall through to ActivatorUtilities.
            return serviceType.IsInterface && !serviceType.IsGenericTypeDefinition && serviceType != typeof(IServiceProviderIsService)
                ? Substitute.For([serviceType], [])
                : null;
        }
    }
}
