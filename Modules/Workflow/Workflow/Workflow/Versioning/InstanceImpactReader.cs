using Microsoft.EntityFrameworkCore;
using Workflow.Data;
using Workflow.Workflow.Models;

namespace Workflow.Workflow.Versioning;

/// <summary>Read side of publish impact analysis, straight from the DbContext (no entities, never the whole population).</summary>
public interface IInstanceImpactReader
{
    /// <summary>In-flight (Running or Suspended) instances pinned to a version, counted per current activity in SQL.</summary>
    Task<List<ActivityInstanceCount>> CountActiveByActivityAsync(Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>The oldest <paramref name="take"/> in-flight instances (the operator-facing sample).</summary>
    Task<List<InstanceImpactInput>> ListFirstActiveAsync(Guid versionId, int take, CancellationToken cancellationToken = default);
}

public sealed class InstanceImpactReader(WorkflowDbContext dbContext) : IInstanceImpactReader
{
    private IQueryable<WorkflowInstance> Active(Guid versionId) =>
        dbContext.WorkflowInstances.AsNoTracking()
            .Where(x => x.WorkflowDefinitionVersionId == versionId
                        && (x.Status == WorkflowStatus.Running || x.Status == WorkflowStatus.Suspended));

    public Task<List<ActivityInstanceCount>> CountActiveByActivityAsync(Guid versionId, CancellationToken cancellationToken = default) =>
        Active(versionId)
            .GroupBy(x => x.CurrentActivityId)
            .Select(g => new ActivityInstanceCount(g.Key, g.Count()))
            .ToListAsync(cancellationToken);

    public Task<List<InstanceImpactInput>> ListFirstActiveAsync(Guid versionId, int take, CancellationToken cancellationToken = default) =>
        Active(versionId)
            .OrderBy(x => x.StartedOn).ThenBy(x => x.Id)
            .Take(take)
            .Select(x => new InstanceImpactInput(x.Id, x.CurrentActivityId, x.StartedOn))
            .ToListAsync(cancellationToken);
}
