using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Workflow.Data;
using Workflow.Workflow.Engine.Expression;
using Workflow.Workflow.Features.GetActivityActions;
using Workflow.Workflow.Features.GetActivityFormSchema;
using Workflow.Workflow.Models;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>
/// The task-page read handlers resolve the activity from the version PINNED on the instance (never the
/// header) through untracked projections of the columns they need.
/// </summary>
public class ActivityReadHandlersTests : IDisposable
{
    private const string Schema = """
        { "id": "wf", "name": "wf", "activities": [
            { "id": "review", "name": "Review", "type": "TaskActivity",
              "properties": { "actions": [ { "value": "go", "label": "Go" } ] } } ],
          "transitions": [] }
        """;

    private readonly WorkflowDbContext _db = new(new DbContextOptionsBuilder<WorkflowDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Guid _instanceId;

    public ActivityReadHandlersTests()
    {
        var definitionId = Guid.NewGuid();
        var version = WorkflowDefinitionVersion.Create(definitionId, 1, "wf", "d", Schema, "c", "tester");
        var instance = WorkflowInstance.Create(definitionId, version.Id, "wf", null, "tester");
        _db.WorkflowDefinitionVersions.Add(version);
        _db.WorkflowInstances.Add(instance);
        _db.SaveChanges();
        _instanceId = instance.Id;
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task FormSchema_ReadsTheActivityOfThePinnedVersion()
    {
        var handler = new GetActivityFormSchemaQueryHandler(_db, new ExpressionEvaluator());

        var result = await handler.Handle(new GetActivityFormSchemaQuery(_instanceId, "review"), TestContext.Current.CancellationToken);

        result.ActivityName.Should().Be("Review");
        result.ActivityType.Should().Be("TaskActivity");
        result.Actions.Should().ContainSingle(a => a.Value == "go");
    }

    [Fact]
    public async Task Decisions_ReadTheActivityOfThePinnedVersion()
    {
        var handler = new GetActivityActionsQueryHandler(_db, new ExpressionEvaluator());

        var result = await handler.Handle(new GetActivityActionsQuery(_instanceId, "review"), TestContext.Current.CancellationToken);

        result.ActivityName.Should().Be("Review");
        result.Actions.Should().ContainSingle(a => a.Value == "go");
    }

    [Fact]
    public async Task UnknownActivity_ComesBackAsAPlaceholder_AndUnknownInstanceThrows()
    {
        var form = new GetActivityFormSchemaQueryHandler(_db, new ExpressionEvaluator());

        var placeholder = await form.Handle(new GetActivityFormSchemaQuery(_instanceId, "nope"), TestContext.Current.CancellationToken);
        var missing = () => form.Handle(new GetActivityFormSchemaQuery(Guid.NewGuid(), "review"), TestContext.Current.CancellationToken);

        placeholder.ActivityType.Should().Be("Unknown");
        await missing.Should().ThrowAsync<InvalidOperationException>();
    }
}
