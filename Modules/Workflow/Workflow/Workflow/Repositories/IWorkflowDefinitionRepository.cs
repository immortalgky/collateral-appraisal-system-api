using Workflow.Workflow.Models;
using Shared.Data;

namespace Workflow.Workflow.Repositories;

public interface IWorkflowDefinitionRepository : IRepository<WorkflowDefinition, Guid>
{
    Task<WorkflowDefinition?> GetByNameAndVersion(string name, int version,
        CancellationToken cancellationToken = default);

    Task<WorkflowDefinition?> GetLatestVersion(string name, CancellationToken cancellationToken = default);
    Task<bool> ExistsWithName(string name, CancellationToken cancellationToken = default);
    /// <summary>
    /// Deletes the definition, its (Draft) versions, and the SLA policies and task-assignment configurations
    /// that reference it, in one Serializable transaction. Returns false, deleting nothing, if any version has
    /// left Draft or any instance exists. The check runs under range locks, so a concurrent publish or instance
    /// start can't slip in between. A create-draft racing the delete can still commit just after it and leave an
    /// orphan Draft version row (versions have no FK to the definition); that row is harmless and invisible.
    /// </summary>
    Task<bool> DeleteNeverPublishedAsync(Guid definitionId, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}