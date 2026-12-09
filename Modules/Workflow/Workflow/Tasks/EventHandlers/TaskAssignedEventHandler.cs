using MassTransit;
using Shared.Messaging.Events;
using Microsoft.EntityFrameworkCore;
using Workflow.Data;
using Workflow.Workflow.Events;

namespace Workflow.Tasks.EventHandlers;

public class TaskAssignedEventHandler(
    IAssignmentRepository assignmentRepository,
    WorkflowDbContext dbContext,
    IPublishEndpoint publishEndpoint,
    IDateTimeProvider dateTimeProvider,
    ILogger<TaskAssignedEventHandler> logger
) : INotificationHandler<TaskAssignedEvent>
{
    public async Task Handle(TaskAssignedEvent notification, CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Handling TaskAssignedEvent for CorrelationId {CorrelationId}, TaskName {TaskName}, AssignedTo {AssignedTo}",
            notification.CorrelationId, notification.TaskName, notification.AssignedTo);

        // Parallel branches (Fork): each open branch has its own pending task, so another branch's task is not
        // "the previous step" and must stay open. Only an instance with ActiveBranchActivities takes that path;
        // every other instance runs exactly the original code (a single FirstOrDefault pending task).
        var activeBranchActivityIds = await GetActiveBranchActivityIdsAsync(notification.WorkflowInstanceId, cancellationToken);

        List<PendingTask> toArchive;
        if (activeBranchActivityIds.Count == 0)
        {
            // Check for existing PendingTask from the previous step of THIS workflow instance.
            // Scope by WorkflowInstanceId (not CorrelationId) because multiple workflows can share
            // the same CorrelationId — e.g. a document-followup child workflow inherits the parent
            // appraisal's requestId — and we must not archive a sibling workflow's pending task.
            var existingTask = await assignmentRepository.GetPendingTaskByWorkflowInstanceIdAsync(
                notification.WorkflowInstanceId, cancellationToken);
            toArchive = existingTask is null ? [] : [existingTask];
        }
        else
        {
            // Archive what is not another open branch's task; the same activity's own task keeps the usual rule.
            var pending = await assignmentRepository.GetPendingTasksByWorkflowInstanceIdAsync(
                notification.WorkflowInstanceId, cancellationToken);
            toArchive = pending
                .Where(t => t.ActivityId == notification.ActivityId || !activeBranchActivityIds.Contains(t.ActivityId))
                .ToList();
        }

        // Use CompletedBy from event (reliable), fall back to DB lookup (may be stale) — of a task we archive,
        // never of another branch's task.
        string? previousAssignee = notification.CompletedBy ?? toArchive.FirstOrDefault()?.AssignedTo;

        foreach (var existingTask in toArchive)
        {
            // Move previous step's task to CompletedTask as "Reassigned"
            var completedTask = CompletedTask.CreateFromPendingTask(existingTask, "Reassigned", dateTimeProvider.ApplicationNow);
            await assignmentRepository.AddCompletedTaskAsync(completedTask, cancellationToken);
            await assignmentRepository.RemovePendingTaskAsync(existingTask, cancellationToken);
        }

        // Create new PendingTask for the current workflow step
        var pendingTask = PendingTask.Create(
            notification.CorrelationId,
            notification.TaskName,
            notification.AssignedTo,
            notification.AssignedType,
            notification.AssignedAt,
            notification.WorkflowInstanceId,
            notification.ActivityId,
            notification.DueAt,
            notification.TaskDescription,
            notification.Movement,
            slaStartAt: notification.SlaStartAt,
            slaDurationHours: notification.SlaDurationHours);

        await assignmentRepository.AddTaskAsync(pendingTask, cancellationToken);

        logger.LogInformation(
            "Created PendingTask {TaskId} for CorrelationId {CorrelationId} at step {TaskName}",
            pendingTask.Id, notification.CorrelationId, notification.TaskName);

        // Publish integration event so Notification module can send real-time notifications
        await publishEndpoint.Publish(new TaskAssignedIntegrationEvent
        {
            CorrelationId = notification.CorrelationId,
            TaskName = notification.TaskName,
            AssignedTo = notification.AssignedTo,
            AssignedType = notification.AssignedType,
            CompletedBy = previousAssignee,
            StartedBy = notification.StartedBy,
            WorkflowInstanceName = notification.WorkflowInstanceName,
            AppraisalNumber = notification.AppraisalNumber,
            AssignedAt = notification.AssignedAt,
            AppraisalId = notification.AppraisalId,
            ActivityId = notification.ActivityId,
            Movement = notification.Movement,
            ReasonCode = notification.ReasonCode,
            Reason = notification.Reason
        }, cancellationToken);
    }

    /// <summary>
    /// Activity ids of the instance's open parallel branches (empty when it is not in parallel mode). A failed read
    /// propagates: the assignment fails and rolls back, rather than archiving or leaving the wrong task.
    /// </summary>
    private async Task<HashSet<string>> GetActiveBranchActivityIdsAsync(Guid workflowInstanceId, CancellationToken cancellationToken)
    {
        // TaskActivity is the only publisher and runs inside the engine, which mutated the tracked instance before this
        // event fired: read that. Otherwise fall back to the stored value.
        var branches = dbContext.WorkflowInstances.Local.FirstOrDefault(i => i.Id == workflowInstanceId)?.ActiveBranchActivities
                       ?? await dbContext.WorkflowInstances.AsNoTracking()
                           .Where(i => i.Id == workflowInstanceId)
                           .Select(i => i.ActiveBranchActivities)
                           .FirstOrDefaultAsync(cancellationToken);

        return branches?.Select(b => b.ActivityId).ToHashSet() ?? [];
    }
}
