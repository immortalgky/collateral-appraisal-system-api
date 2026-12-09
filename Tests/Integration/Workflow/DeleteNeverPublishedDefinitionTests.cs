using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Data;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;

namespace Integration.Workflow;

/// <summary>
/// DeleteNeverPublishedAsync is conditional set-based SQL in a Serializable transaction, which the in-memory
/// provider can't run, so it is checked against the real schema. Names are unique per run (shared database).
/// </summary>
[Collection("Integration")]
public class DeleteNeverPublishedDefinitionTests(IntegrationTestFixture fixture)
{
    [Fact]
    public async Task Draft_only_is_fully_deleted_but_archived_or_instanced_definitions_are_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid().ToString("N")[..8];
        using var scope = fixture.IntegrationTestWebApplicationFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var repo = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionRepository>();

        WorkflowDefinition Definition(string kind)
        {
            var d = WorkflowDefinition.Create($"{kind}-{run}", "d", "{}", "c", "system");
            db.WorkflowDefinitions.Add(d);
            return d;
        }

        WorkflowDefinitionVersion Version(Guid definitionId, int number, VersionStatus status)
        {
            var v = WorkflowDefinitionVersion.Create(definitionId, number, "n", "d", "{}", "c", "system");
            if (status is VersionStatus.Archived) { v.Publish("system"); v.Deprecate("system"); v.Archive("system"); }
            db.WorkflowDefinitionVersions.Add(v);
            return v;
        }

        var draftOnly = Definition("draft");
        Version(draftOnly.Id, 1, VersionStatus.Draft);
        var archived = Definition("archived");
        Version(archived.Id, 1, VersionStatus.Archived);
        Version(archived.Id, 2, VersionStatus.Draft);
        var instanced = Definition("instanced");
        var iv = Version(instanced.Id, 1, VersionStatus.Draft);
        db.WorkflowInstances.Add(WorkflowInstance.Create(instanced.Id, iv.Id, "wf", null, "system"));
        await db.SaveChangesAsync(ct);

        Assert.True(await repo.DeleteNeverPublishedAsync(draftOnly.Id, ct));
        Assert.False(await repo.DeleteNeverPublishedAsync(archived.Id, ct));
        Assert.False(await repo.DeleteNeverPublishedAsync(instanced.Id, ct));

        db.ChangeTracker.Clear();
        Assert.False(await db.WorkflowDefinitions.AnyAsync(d => d.Id == draftOnly.Id, ct));
        Assert.False(await db.WorkflowDefinitionVersions.AnyAsync(v => v.DefinitionId == draftOnly.Id, ct));
        Assert.Equal(2, await db.WorkflowDefinitionVersions.CountAsync(v => v.DefinitionId == archived.Id, ct));
        Assert.True(await db.WorkflowDefinitions.AnyAsync(d => d.Id == archived.Id, ct));
        Assert.True(await db.WorkflowDefinitions.AnyAsync(d => d.Id == instanced.Id, ct));
        Assert.Equal(1, await db.WorkflowDefinitionVersions.CountAsync(v => v.DefinitionId == instanced.Id, ct));
    }
}
