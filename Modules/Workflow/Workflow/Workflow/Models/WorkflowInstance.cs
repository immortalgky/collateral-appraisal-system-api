using Shared.DDD;
using Workflow.Workflow.Activities.Core;

namespace Workflow.Workflow.Models;

public class WorkflowInstance : Entity<Guid>
{
    public Guid WorkflowDefinitionId { get; private set; }
    public Guid WorkflowDefinitionVersionId { get; private set; }
    public string Name { get; private set; } = default!;
    public string? CorrelationId { get; private set; }
    public WorkflowStatus Status { get; private set; }
    public string CurrentActivityId { get; private set; } = default!;
    public string? CurrentAssignee { get; private set; }
    public string? LastCompletedBy { get; private set; }
    public DateTime StartedOn { get; private set; }
    public DateTime? CompletedOn { get; private set; }
    public string StartedBy { get; private set; } = default!;
    public Dictionary<string, object> Variables { get; private set; } = new();
    public Dictionary<string, RuntimeOverride> RuntimeOverrides { get; private set; } = new();
    public string? ErrorMessage { get; private set; }
    public int RetryCount { get; private set; }
    public DateTime? WorkflowDueAt { get; private set; }
    public string? WorkflowSlaStatus { get; private set; }
    public List<BranchActivityState> ActiveBranchActivities { get; private set; } = new();

    public WorkflowDefinition WorkflowDefinition { get; private set; } = default!;
    public List<WorkflowActivityExecution> ActivityExecutions { get; private set; } = new();

    private WorkflowInstance()
    {
        // For EF Core
    }

    /// <summary>
    /// Test/back-compat overload that synthesizes a version id. Production code MUST use the
    /// overload taking an explicit workflowDefinitionVersionId.
    /// </summary>
    public static WorkflowInstance Create(
        Guid workflowDefinitionId,
        string name,
        string? correlationId,
        string startedBy,
        Dictionary<string, object>? initialVariables = null,
        Dictionary<string, RuntimeOverride>? runtimeOverrides = null)
        => Create(workflowDefinitionId, Guid.NewGuid(), name, correlationId, startedBy, initialVariables,
            runtimeOverrides);

    public static WorkflowInstance Create(
        Guid workflowDefinitionId,
        Guid workflowDefinitionVersionId,
        string name,
        string? correlationId,
        string startedBy,
        Dictionary<string, object>? initialVariables = null,
        Dictionary<string, RuntimeOverride>? runtimeOverrides = null)
    {
        return new WorkflowInstance
        {
            Id = Guid.CreateVersion7(),
            WorkflowDefinitionId = workflowDefinitionId,
            WorkflowDefinitionVersionId = workflowDefinitionVersionId,
            Name = name,
            CorrelationId = correlationId,
            Status = WorkflowStatus.Running,
            CurrentActivityId = string.Empty,
            StartedOn = DateTime.Now,
            StartedBy = startedBy,
            Variables = initialVariables ?? new Dictionary<string, object>(),
            RuntimeOverrides = runtimeOverrides ?? new Dictionary<string, RuntimeOverride>()
        };
    }

    /// <summary>
    /// Migrates this instance to a new workflow definition version, optionally remapping the current activity id.
    /// Only valid for in-flight (Running or Suspended) instances. Fork/join branch remap is not supported in this method.
    /// </summary>
    public void MigrateToVersion(Guid newVersionId, string? remappedCurrentActivityId)
    {
        if (Status is not (WorkflowStatus.Running or WorkflowStatus.Suspended))
            throw new InvalidOperationException(
                $"Cannot migrate workflow instance {Id} in status {Status}; only Running or Suspended instances can be migrated.");

        WorkflowDefinitionVersionId = newVersionId;

        if (!string.IsNullOrWhiteSpace(remappedCurrentActivityId))
        {
            CurrentActivityId = remappedCurrentActivityId;
        }
    }

    public void SetCurrentActivity(string activityId, string? assignee = null)
    {
        CurrentActivityId = activityId;
        CurrentAssignee = assignee;
    }

    public void SetLastCompletedBy(string? completedBy)
    {
        if (string.IsNullOrWhiteSpace(completedBy)) return;
        if (string.Equals(completedBy, "system", StringComparison.OrdinalIgnoreCase)) return;
        LastCompletedBy = completedBy;
    }

    public void UpdateStatus(WorkflowStatus status, string? errorMessage = null)
    {
        Status = status;
        
        if (status == WorkflowStatus.Completed || status == WorkflowStatus.Failed || status == WorkflowStatus.Cancelled)
        {
            CompletedOn = DateTime.Now;
        }

        if (!string.IsNullOrEmpty(errorMessage))
        {
            ErrorMessage = errorMessage;
        }
    }

    public void UpdateVariables(Dictionary<string, object> variables)
    {
        // Rebuild the dictionary so the property gets a NEW reference. Variables has a JSON value
        // converter but no value comparer, so EF detects changes by reference only — an in-place
        // mutation (Variables[key] = ...) would never be persisted by SaveChanges.
        var updated = new Dictionary<string, object>(Variables);
        foreach (var variable in variables)
        {
            updated[variable.Key] = variable.Value;
        }
        Variables = updated;
    }

    public void UpdateRuntimeOverrides(Dictionary<string, RuntimeOverride>? runtimeOverrides)
    {
        if (runtimeOverrides != null)
        {
            // New reference for the same reason as UpdateVariables (converter, no value comparer).
            var updated = new Dictionary<string, RuntimeOverride>(RuntimeOverrides);
            foreach (var kvp in runtimeOverrides)
            {
                updated[kvp.Key] = kvp.Value;
            }
            RuntimeOverrides = updated;
        }
    }

    /// <summary>
    /// Removes the runtime override for a single activity, making overrides ONE-SHOT: the pick
    /// applies to the next entry into that activity and is consumed there. Without this, a stored
    /// override keeps winning on every later re-entry — including route-backs — because
    /// <c>AssignmentPipeline</c> short-circuits to ManualPick before it ever considers
    /// <c>revisitAssignmentStrategies</c>, so <c>previous_owner</c> never runs and a supervisor
    /// reassignment is silently ignored.
    /// No-op when no override is stored for the activity.
    /// </summary>
    public void ClearRuntimeOverride(string activityId)
    {
        if (string.IsNullOrEmpty(activityId) || !RuntimeOverrides.ContainsKey(activityId))
            return;

        // New reference for the same reason as UpdateVariables (converter, no value comparer).
        var updated = new Dictionary<string, RuntimeOverride>(RuntimeOverrides);
        updated.Remove(activityId);
        RuntimeOverrides = updated;
    }

    public void IncrementRetryCount()
    {
        RetryCount++;
    }

    public void AddActivityExecution(WorkflowActivityExecution execution)
    {
        ActivityExecutions.Add(execution);
    }

    public void SetWorkflowSla(DateTime dueAt)
    {
        WorkflowDueAt = dueAt;
        WorkflowSlaStatus = "OnTime";
    }

    public void MarkWorkflowAtRisk()
    {
        if (WorkflowSlaStatus == "OnTime")
            WorkflowSlaStatus = "AtRisk";
    }

    public void MarkWorkflowBreached()
    {
        if (WorkflowSlaStatus != "Breached")
            WorkflowSlaStatus = "Breached";
    }

    // --- Branch tracking for fork/join ---

    public void AddBranchActivity(BranchActivityState state)
    {
        ActiveBranchActivities.Add(state);
    }

    public void RemoveBranchActivity(string forkId, string branchId)
    {
        ActiveBranchActivities.RemoveAll(b => b.ForkId == forkId && b.BranchId == branchId);
    }

    public BranchActivityState? GetBranchActivity(string activityId)
    {
        return ActiveBranchActivities.FirstOrDefault(b => b.ActivityId == activityId);
    }

    // Optimistic-concurrency token — EF Core maps this to a SQL Server rowversion column.
    // Any concurrent update to the same WorkflowInstance row (e.g. two fan-out resume messages
    // arriving simultaneously) will cause one to throw DbUpdateConcurrencyException, which
    // MassTransit retries automatically so the last task correctly detects remaining == 0.
    public byte[] RowVersion { get; private set; } = [];

    public bool HasActiveBranches() => ActiveBranchActivities.Any();

    public bool IsInParallelMode() => ActiveBranchActivities.Any();

    public void UpdateBranchActivityId(string forkId, string branchId, string newActivityId)
    {
        var branch = ActiveBranchActivities.FirstOrDefault(b => b.ForkId == forkId && b.BranchId == branchId);
        if (branch != null)
        {
            branch.ActivityId = newActivityId;
        }
    }

    public void ClearBranchActivities(string forkId)
    {
        ActiveBranchActivities.RemoveAll(b => b.ForkId == forkId);
    }
}

public class BranchActivityState
{
    public string ForkId { get; set; } = default!;
    public string BranchId { get; set; } = default!;
    public string ActivityId { get; set; } = default!;
    public string? Assignee { get; set; }
    public string Status { get; set; } = "Pending"; // Pending, Completed
}

public enum WorkflowStatus
{
    Running,
    Completed,
    Failed,
    Cancelled,
    Suspended
}
