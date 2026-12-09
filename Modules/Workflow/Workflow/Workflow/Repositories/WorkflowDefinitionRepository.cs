using System.Data;
using Workflow.Workflow.Models;
using Shared.Data;

namespace Workflow.Workflow.Repositories;

public class WorkflowDefinitionRepository : BaseRepository<WorkflowDefinition, Guid>, IWorkflowDefinitionRepository
{
    private readonly WorkflowDbContext _db;

    public WorkflowDefinitionRepository(WorkflowDbContext context) : base(context)
    {
        _db = context;
    }

    public async Task<WorkflowDefinition?> GetByNameAndVersion(string name, int version,
        CancellationToken cancellationToken = default)
    {
        return await DbSet
            .FirstOrDefaultAsync(x => x.Name == name && x.Version == version, cancellationToken);
    }

    public async Task<WorkflowDefinition?> GetLatestVersion(string name, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .Where(x => x.Name == name)
            .OrderByDescending(x => x.Version)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> ExistsWithName(string name, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AnyAsync(x => x.Name == name, cancellationToken);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await Context.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> DeleteNeverPublishedAsync(Guid definitionId, CancellationToken cancellationToken = default)
    {
        // The connection retries on failure, so the transaction has to run inside the execution strategy.
        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

            var deleted = await _db.WorkflowDefinitions
                .Where(d => d.Id == definitionId
                            && !_db.WorkflowDefinitionVersions.Any(v =>
                                v.DefinitionId == definitionId && v.Status != VersionStatus.Draft)
                            && !_db.WorkflowInstances.Any(i => i.WorkflowDefinitionId == definitionId))
                .ExecuteDeleteAsync(cancellationToken);
            if (deleted == 0) return false; // disposing without commit rolls back

            await _db.WorkflowDefinitionVersions.Where(v => v.DefinitionId == definitionId)
                .ExecuteDeleteAsync(cancellationToken);
            await _db.SlaPolicies.Where(p => p.WorkflowDefinitionId == definitionId)
                .ExecuteDeleteAsync(cancellationToken);
            // Stored as a string, unlike SlaPolicies.
            var key = definitionId.ToString();
            await _db.TaskAssignmentConfigurations.Where(c => c.WorkflowDefinitionId == key)
                .ExecuteDeleteAsync(cancellationToken);

            await tx.CommitAsync(cancellationToken);
            return true;
        });
    }
}
