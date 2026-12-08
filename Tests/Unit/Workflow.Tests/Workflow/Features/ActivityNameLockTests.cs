using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Workflow.Data;
using Workflow.Workflow.Infrastructure.Seed;
using Workflow.Workflow.Models;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Versioning;
using Xunit;

namespace Workflow.Tests.Workflow.Features;

/// <summary>activityName of an activity that exists in a non-draft version is identity: a draft may not change it.</summary>
public class ActivityNameLockTests : IDisposable
{
    private readonly WorkflowDbContext _db = new(new DbContextOptionsBuilder<WorkflowDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Guid _definitionId = Guid.NewGuid();
    private readonly ActivityNameLock _lock;
    private int _next = 1;

    public ActivityNameLockTests() => _lock = new ActivityNameLock(_db);

    public void Dispose() => _db.Dispose();

    private static string Schema(params (string Id, string? ActivityName)[] activities) =>
        JsonSerializer.Serialize(new
        {
            id = "wf", name = "wf",
            activities = activities.Select(a => new
            {
                id = a.Id, name = $"Display {a.Id}", type = "TaskActivity",
                properties = a.ActivityName is null ? new Dictionary<string, object>() : new Dictionary<string, object> { ["activityName"] = a.ActivityName }
            }),
            transitions = Array.Empty<object>()
        });

    private void AddVersion(string json, VersionStatus status)
    {
        var v = WorkflowDefinitionVersion.Create(_definitionId, _next++, "wf", "d", json, "c", "tester");
        if (status is VersionStatus.Published or VersionStatus.Deprecated) v.Publish("tester");
        if (status == VersionStatus.Deprecated) v.Deprecate("tester", "superseded");
        _db.WorkflowDefinitionVersions.Add(v);
        _db.SaveChanges();
    }

    private static WorkflowSchema Draft(params (string Id, string? ActivityName)[] activities) =>
        JsonSerializer.Deserialize<WorkflowSchema>(Schema(activities), WorkflowDefinitionSeedHelper.EngineJsonOptions)!;

    private async Task<List<WorkflowValidationError>> Check(WorkflowSchema draft) =>
        ActivityNameLock.Violations(draft, await _lock.GetLockedNamesAsync(_definitionId, TestContext.Current.CancellationToken));

    [Fact]
    public async Task RenamedActivityName_IsAnError_WithTheOldNameInTheMessage()
    {
        AddVersion(Schema(("a", "Assign")), VersionStatus.Published);

        var errors = await Check(Draft(("a", "AssignRenamed")));

        errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.ActivityNameLocked && e.ActivityId == "a")
            .Which.Message.Should().Be("activityName of 'a' is used by running configuration and cannot change (was 'Assign')");
    }

    [Fact]
    public async Task UnchangedActivityName_AndFreeDisplayName_AreFine()
    {
        AddVersion(Schema(("a", "Assign")), VersionStatus.Published);
        var draft = Draft(("a", "Assign"));
        draft.Activities[0].Name = "A completely new display name";

        (await Check(draft)).Should().BeEmpty();
    }

    [Fact]
    public async Task BrandNewActivity_IsFree()
    {
        AddVersion(Schema(("a", "Assign")), VersionStatus.Published);

        (await Check(Draft(("a", "Assign"), ("b", "Anything")))).Should().BeEmpty();
    }

    [Fact]
    public async Task AnActivityPresentOnlyInADeprecatedVersion_IsStillLocked()
    {
        AddVersion(Schema(("old", "Legacy")), VersionStatus.Deprecated);
        AddVersion(Schema(("a", "Assign")), VersionStatus.Published); // "old" no longer in the latest published

        var errors = await Check(Draft(("a", "Assign"), ("old", "Reused")));

        errors.Should().ContainSingle(e => e.ActivityId == "old");
    }

    [Fact]
    public async Task TheLatestNonDraftVersionThatContainsTheActivityDecidesTheName()
    {
        AddVersion(Schema(("a", "First")), VersionStatus.Deprecated);
        AddVersion(Schema(("a", "Second")), VersionStatus.Published);

        (await Check(Draft(("a", "Second")))).Should().BeEmpty();
        (await Check(Draft(("a", "First")))).Should().ContainSingle();
    }

    [Fact]
    public async Task DraftVersionsDoNotLockAnything()
    {
        AddVersion(Schema(("a", "Work in progress")), VersionStatus.Draft);

        (await Check(Draft(("a", "Different")))).Should().BeEmpty();
    }

    [Fact]
    public async Task AnIdWithoutAnActivityName_IsLockedToItsId_SoSettingOneLater_IsAChange()
    {
        AddVersion(Schema(("plain", null)), VersionStatus.Published);

        (await Check(Draft(("plain", "Foo")))).Should().ContainSingle(e => e.ActivityId == "plain")
            .Which.Message.Should().Contain("(was 'plain')");
        (await Check(Draft(("plain", null)))).Should().BeEmpty();
    }

    [Fact]
    public async Task DroppingAnActivityNameThatEqualedTheId_IsFine_ButDroppingADifferentOneIsNot()
    {
        AddVersion(Schema(("same", "same"), ("named", "Assign")), VersionStatus.Published);

        var errors = await Check(Draft(("same", null), ("named", null)));

        errors.Should().ContainSingle(e => e.ActivityId == "named"); // falls back to its id, which is not 'Assign'
    }

    [Fact]
    public async Task LockedNames_ListEveryIdWithItsEffectiveName()
    {
        AddVersion(Schema(("plain", null), ("named", "Assign")), VersionStatus.Published);

        var locked = await _lock.GetLockedNamesAsync(_definitionId, TestContext.Current.CancellationToken);

        locked.Should().BeEquivalentTo(new Dictionary<string, string> { ["plain"] = "plain", ["named"] = "Assign" });
    }

    [Fact]
    public async Task StoredJsonIsReadCaseInsensitively_LikeTheRuntimeLoader()
    {
        AddVersion("""{ "Activities": [ { "Id": "a", "Type": "TaskActivity", "Properties": { "activityName": "Assign" } } ], "Transitions": [] }""",
            VersionStatus.Published);

        var locked = await _lock.GetLockedNamesAsync(_definitionId, TestContext.Current.CancellationToken);

        locked.Should().BeEquivalentTo(new Dictionary<string, string> { ["a"] = "Assign" });
    }

    [Fact]
    public void EffectiveName_IsTheIdWhenMissingOrNull_AndTheValueOtherwise()
    {
        static ActivityDefinition With(object? value, bool present = true) => new()
        {
            Id = "a",
            Properties = present ? new Dictionary<string, object> { ["activityName"] = value! } : new()
        };

        ActivityNameLock.EffectiveName(With(null, present: false)).Should().Be("a");
        ActivityNameLock.EffectiveName(With(null)).Should().Be("", "a present null is not 'missing'");
        ActivityNameLock.EffectiveName(With("Assign")).Should().Be("Assign");
        ActivityNameLock.EffectiveName(With(JsonDocument.Parse("\"Assign\"").RootElement)).Should().Be("Assign");
    }

    /// <summary>A pre-validator publish may hold a name the validator would now reject; locking it would deadlock the definition.</summary>
    [Theory]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("123")]
    public async Task AnInvalidLockedValue_IsNotLocked(string rawJson)
    {
        AddVersion("{ \"activities\": [ { \"id\": \"a\", \"type\": \"TaskActivity\", \"properties\": { \"activityName\": " + rawJson + " } }, " +
                   "{ \"id\": \"b\", \"type\": \"TaskActivity\", \"properties\": { \"activityName\": \"Keep\" } } ], \"transitions\": [] }",
            VersionStatus.Published);

        var locked = await _lock.GetLockedNamesAsync(_definitionId, TestContext.Current.CancellationToken);

        locked.Should().NotContainKey("a");
        locked.Should().ContainKey("b");
        (await Check(Draft(("a", "Anything"), ("b", "Keep")))).Should().BeEmpty();
    }

    /// <summary>A draft that equals a live definition must pass: every exported fixture checked against itself.</summary>
    [Fact]
    public async Task EveryLiveFixture_PassesAgainstItself()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Workflow", "Fixtures", "LiveDefinitions"), "*.json"))
        {
            var json = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
            var definitionId = Guid.NewGuid();
            var version = WorkflowDefinitionVersion.Create(definitionId, 1, "wf", "d", json, "c", "tester");
            version.Publish("tester");
            _db.WorkflowDefinitionVersions.Add(version);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var schema = JsonSerializer.Deserialize<WorkflowSchema>(json, WorkflowDefinitionSeedHelper.EngineJsonOptions)!;
            var locked = await _lock.GetLockedNamesAsync(definitionId, TestContext.Current.CancellationToken);

            locked.Should().NotBeEmpty(Path.GetFileName(file));
            ActivityNameLock.Violations(schema, locked).Should().BeEmpty(Path.GetFileName(file));
        }
    }
}
