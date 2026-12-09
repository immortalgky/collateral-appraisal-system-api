using Shared.Data.Outbox;
using Shared.Messaging.Events;
using Workflow.Tasks.Models;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Engine.Core;

namespace Workflow.Workflow.Services;

/// <summary>
/// Workflow service - handles orchestration, validation, persistence, and events
/// </summary>
public class WorkflowService : IWorkflowService
{
    private readonly IWorkflowEngine _workflowEngine;
    private readonly IWorkflowDefinitionRepository _definitionRepository;
    private readonly IWorkflowPersistenceService _persistenceService;
    private readonly IWorkflowEventPublisher _eventPublisher;
    private readonly IWorkflowUnitOfWork _unitOfWork;
    private readonly IIntegrationEventOutbox _outbox;
    private readonly IAssignmentRepository _assignmentRepository;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly ILogger<WorkflowService> _logger;

    public WorkflowService(
        IWorkflowEngine workflowEngine,
        IWorkflowDefinitionRepository definitionRepository,
        IWorkflowPersistenceService persistenceService,
        IWorkflowEventPublisher eventPublisher,
        IWorkflowUnitOfWork unitOfWork,
        IIntegrationEventOutbox outbox,
        IAssignmentRepository assignmentRepository,
        IDateTimeProvider dateTimeProvider,
        ILogger<WorkflowService> logger)
    {
        _workflowEngine = workflowEngine;
        _definitionRepository = definitionRepository;
        _persistenceService = persistenceService;
        _eventPublisher = eventPublisher;
        _unitOfWork = unitOfWork;
        _outbox = outbox;
        _assignmentRepository = assignmentRepository;
        _dateTimeProvider = dateTimeProvider;
        _logger = logger;
    }

    public async Task<WorkflowInstance> StartWorkflowAsync(
        Guid workflowDefinitionId,
        string instanceName,
        string startedBy,
        Dictionary<string, object>? initialVariables = null,
        string? correlationId = null,
        Dictionary<string, RuntimeOverride>? assignmentOverrides = null,
        CancellationToken cancellationToken = default)
    {
        // If already in a transaction (e.g., from MediatR TransactionalBehavior), run directly
        // Note: integration events will be published by the caller after commit
        if (_unitOfWork.HasActiveTransaction)
        {
            var instance = await ExecuteStartWorkflowAsync(workflowDefinitionId, instanceName, startedBy,
                initialVariables, correlationId, assignmentOverrides, cancellationToken);
            // TransactionalBehavior commits — we can't publish here (still in transaction)
            // Integration events deferred to post-commit in the non-transaction path
            return instance;
        }

        // Otherwise wrap in execution strategy + transaction (required for SqlServerRetryingExecutionStrategy)
        WorkflowInstance? result = null;
        var strategy = _unitOfWork.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await _unitOfWork.BeginTransactionAsync(cancellationToken);
            try
            {
                result = await ExecuteStartWorkflowAsync(workflowDefinitionId, instanceName, startedBy,
                    initialVariables, correlationId, assignmentOverrides, cancellationToken);
                // Publish landing events into the outbox scope BEFORE SaveChanges so the
                // DispatchDomainEventInterceptor drains them into this same transaction.
                await PublishLandingEventsAsync(result, cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);
                await _unitOfWork.CommitTransactionAsync(cancellationToken);
            }
            catch
            {
                try { await _unitOfWork.RollbackTransactionAsync(cancellationToken); }
                catch (Exception rollbackEx)
                {
                    _logger.LogError(rollbackEx, "SERVICE: Failed to rollback transaction");
                }
                throw;
            }
        });

        return result!;
    }

    private async Task<WorkflowInstance> ExecuteStartWorkflowAsync(
        Guid workflowDefinitionId, string instanceName, string startedBy,
        Dictionary<string, object>? initialVariables, string? correlationId,
        Dictionary<string, RuntimeOverride>? assignmentOverrides,
        CancellationToken cancellationToken)
    {
        // The one place every start passes. Inactive blocks NEW starts only; resume paths don't check it,
        // so in-flight instances keep running. ConflictException: 409 on the endpoint, no consumer retry.
        var definition = await _definitionRepository.GetByIdAsync(workflowDefinitionId, cancellationToken);
        // Never for a system workflow: IsActive had no runtime effect before, so a system row already at 0
        // would otherwise send every request/quotation/follow-up/fee start to the error queue.
        if (definition is { IsActive: false } && !SystemWorkflows.IsSystem(definition.Name))
            throw new ConflictException(
                $"Workflow '{definition.Name}' is inactive; new instances cannot be started. Re-activate it to start new instances.");

        try
        {
            _logger.LogInformation("SERVICE: Starting workflow for definition {WorkflowDefinitionId}",
                workflowDefinitionId);

            var executionResult = await _workflowEngine.StartWorkflowAsync(
                workflowDefinitionId, instanceName, startedBy, initialVariables, correlationId, assignmentOverrides,
                cancellationToken);

            if (executionResult.Status == WorkflowExecutionStatus.Failed)
                throw new InvalidOperationException(executionResult.ErrorMessage ?? "Workflow startup failed");

            if (executionResult.WorkflowInstance == null)
                throw new InvalidOperationException("WorkflowEngine returned null instance");

            await _eventPublisher.PublishWorkflowStartedAsync(
                executionResult.WorkflowInstance.Id, workflowDefinitionId, instanceName, startedBy,
                executionResult.WorkflowInstance.StartedOn, correlationId, cancellationToken);

            _logger.LogInformation("SERVICE: Successfully started workflow instance {WorkflowInstanceId}",
                executionResult.WorkflowInstance.Id);

            return executionResult.WorkflowInstance;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SERVICE: Failed to start workflow for definition {WorkflowDefinitionId}",
                workflowDefinitionId);
            throw;
        }
    }

    public async Task<WorkflowInstance> ResumeWorkflowAsync(
        Guid workflowInstanceId,
        string activityId,
        string completedBy,
        Dictionary<string, object>? input = null,
        Dictionary<string, RuntimeOverride>? nextAssignmentOverrides = null,
        CancellationToken cancellationToken = default)
    {
        // If already in a transaction (e.g., from MediatR TransactionalBehavior), run directly
        if (_unitOfWork.HasActiveTransaction)
        {
            var instance = await ExecuteResumeWorkflowAsync(workflowInstanceId, activityId, completedBy,
                input, nextAssignmentOverrides, cancellationToken);
            // Publish landing events into the outbox scope; the outer TransactionalBehavior's
            // SaveChanges drains them into its transaction.
            await PublishLandingEventsAsync(instance, cancellationToken);
            return instance;
        }

        // Otherwise wrap in execution strategy + transaction
        WorkflowInstance? result = null;
        var strategy = _unitOfWork.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await _unitOfWork.BeginTransactionAsync(cancellationToken);
            try
            {
                result = await ExecuteResumeWorkflowAsync(workflowInstanceId, activityId, completedBy,
                    input, nextAssignmentOverrides, cancellationToken);
                // Publish landing events into the outbox scope BEFORE SaveChanges so the
                // DispatchDomainEventInterceptor drains them into this same transaction.
                await PublishLandingEventsAsync(result, cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);
                await _unitOfWork.CommitTransactionAsync(cancellationToken);
            }
            catch
            {
                try { await _unitOfWork.RollbackTransactionAsync(cancellationToken); }
                catch (Exception rollbackEx)
                {
                    _logger.LogError(rollbackEx, "SERVICE: Failed to rollback transaction");
                }
                throw;
            }
        });

        return result!;
    }

    private async Task<WorkflowInstance> ExecuteResumeWorkflowAsync(
        Guid workflowInstanceId, string activityId, string completedBy,
        Dictionary<string, object>? input, Dictionary<string, RuntimeOverride>? nextAssignmentOverrides,
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("SERVICE: Resuming workflow {WorkflowInstanceId} at activity {ActivityId}",
                workflowInstanceId, activityId);

            // Serialize concurrent committee-approval votes on the same instance. Acquired BEFORE the
            // engine loads the instance, so a second simultaneous voter WAITS here (sp_getapplock
            // blocks up to the timeout — it does not fail just because the lock is held) and then
            // loads fresh state: if the first vote already decided the round it sees it Completed and
            // resolves gracefully; otherwise it records its own vote. Scoped to approval resumes only;
            // the lock is held by the ambient transaction and released on commit/rollback.
            if (await _persistenceService.IsInProgressActivityOfTypeAsync(
                    workflowInstanceId, activityId, ActivityTypes.ApprovalActivity, cancellationToken))
            {
                var lockResult = await _persistenceService.AcquireApplicationLockAsync(
                    $"wf-approval:{workflowInstanceId}", "Exclusive", 30000, cancellationToken);
                if (lockResult < 0)
                    throw new ConflictException(
                        $"Approval for workflow {workflowInstanceId} is busy (lock code {lockResult}); please retry.");
            }

            var executionResult = await _workflowEngine.ResumeWorkflowAsync(
                workflowInstanceId, activityId, completedBy, input, nextAssignmentOverrides, cancellationToken);

            if (executionResult.Status == WorkflowExecutionStatus.Failed)
                throw new InvalidOperationException(executionResult.ErrorMessage ?? "Workflow resume failed");

            if (executionResult.WorkflowInstance == null)
                throw new InvalidOperationException("WorkflowEngine returned null instance");

            // What the activity actually received (server-staged), not the raw client input.
            var staged = executionResult.StagedInput ?? input;

            await _eventPublisher.PublishActivityCompletedAsync(
                workflowInstanceId, activityId, completedBy, DateTime.Now, staged,
                staged?.TryGetValue("comments", out var commentsValue) == true ? commentsValue?.ToString() : null,
                cancellationToken);

            if (executionResult.Status == WorkflowExecutionStatus.Completed)
                await _eventPublisher.PublishWorkflowCompletedAsync(
                    workflowInstanceId, completedBy, DateTime.Now, cancellationToken);

            _logger.LogInformation("SERVICE: Successfully resumed workflow {WorkflowInstanceId} with status {Status}",
                workflowInstanceId, executionResult.Status);

            return executionResult.WorkflowInstance;
        }
        catch (BadRequestException)
        {
            throw; // a client 400, not a service failure: not logged as an error
        }
        catch (Exception ex)
        {
            // A 409 (e.g. no transition for the decision) is the caller's problem, not a server error.
            _logger.Log(ex is ConflictException ? LogLevel.Warning : LogLevel.Error, ex,
                "SERVICE: Failed to resume workflow {WorkflowInstanceId}", workflowInstanceId);
            throw;
        }
    }

    public async Task CancelWorkflowAsync(
        Guid workflowInstanceId,
        string cancelledBy,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var workflowInstance =
            await _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, cancellationToken);
        if (workflowInstance == null)
            throw new InvalidOperationException($"Workflow instance not found: {workflowInstanceId}");

        workflowInstance.UpdateStatus(WorkflowStatus.Cancelled, reason);

        // Cancel any current activity execution
        var currentActivityExecution =
            await _persistenceService.GetCurrentActivityExecutionAsync(workflowInstanceId, cancellationToken);
        if (currentActivityExecution != null)
        {
            currentActivityExecution.Cancel(reason);
            await _persistenceService.UpdateActivityExecutionAsync(currentActivityExecution, cancellationToken);
        }

        // UpdateWorkflowInstanceAsync (not SaveWorkflowInstanceAsync) — the instance already
        // exists in the DB. SaveWorkflowInstanceAsync delegates to AddAsync and would cause a
        // PK collision on the WorkflowInstances row we just loaded.
        await _persistenceService.UpdateWorkflowInstanceAsync(workflowInstance, cancellationToken);

        // Archive any pending tasks tied to this instance. Without this the maker's task
        // inbox keeps showing cancelled followup tasks (e.g. ProvideAdditionalDocuments).
        // Also covers future manual cancel UIs and the parent-cancel cascade
        // (ParentWorkflowCancelledConsumer invokes this method on each child workflow).
        var pendingTasks = await _assignmentRepository.GetPendingTasksByWorkflowInstanceIdAsync(
            workflowInstanceId, cancellationToken);
        foreach (var pendingTask in pendingTasks)
        {
            var completedTask = CompletedTask.CreateFromPendingTask(
                pendingTask, "Cancelled", _dateTimeProvider.ApplicationNow);
            await _assignmentRepository.AddCompletedTaskAsync(completedTask, cancellationToken);
            await _assignmentRepository.RemovePendingTaskAsync(pendingTask, cancellationToken);
        }

        await _eventPublisher.PublishWorkflowCancelledAsync(
            workflowInstanceId,
            cancelledBy,
            DateTime.Now,
            reason,
            cancellationToken);

        _logger.LogInformation("Workflow instance {WorkflowInstanceId} cancelled by {CancelledBy}: {Reason}",
            workflowInstanceId, cancelledBy, reason);
    }

    public async Task<WorkflowInstance?> GetWorkflowInstanceAsync(
        Guid workflowInstanceId,
        CancellationToken cancellationToken = default)
    {
        return await _persistenceService.GetWorkflowInstanceWithExecutionsAsync(workflowInstanceId, cancellationToken);
    }

    public async Task<IEnumerable<WorkflowInstance>> GetUserTasksAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        return await _persistenceService.GetUserTasksAsync(userId, cancellationToken);
    }

    public async Task<IEnumerable<WorkflowActivityExecution>> GetCurrentActivitiesForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        return await _persistenceService.GetCurrentActivitiesForUserAsync(userId, cancellationToken);
    }

    public async Task<IEnumerable<WorkflowActivityExecution>> GetCurrentActivitiesAsync(
        CancellationToken cancellationToken = default)
    {
        return await _persistenceService.GetCurrentActivitiesAsync(cancellationToken);
    }

    public async Task<WorkflowValidationResult> ValidateWorkflowDefinitionAsync(
        WorkflowSchema workflowSchema,
        CancellationToken cancellationToken = default)
    {
        return await _workflowEngine.ValidateWorkflowDefinitionAsync(workflowSchema, cancellationToken);
    }

    /// <summary>
    /// Publishes integration events for activity landings that don't have a natural owning
    /// activity to emit from — see <see cref="InternalAssigneeActivities"/> for which. The in-system
    /// external path is not among them: it emits CompanyAssignedIntegrationEvent and
    /// InternalFollowupAssignedIntegrationEvent directly from CompanySelectionActivity and
    /// InternalFollowupSelectionActivity, which are bypassed on routeback.
    ///
    /// MUST be called WITHIN the workflow transaction, BEFORE SaveChanges: <see cref="IIntegrationEventOutbox.Publish"/>
    /// only appends to the scoped OutboxScope, and DispatchDomainEventInterceptor drains that scope
    /// into the DbContext during SaveChanges. The previous post-commit placement left the message in
    /// the scope with no subsequent save, so the InternalAssignedIntegrationEvent was silently dropped
    /// and never reached workflow.IntegrationEventOutbox.
    /// </summary>
    private async Task PublishLandingEventsAsync(WorkflowInstance instance, CancellationToken cancellationToken)
    {
        var appraisalId = WorkflowVariables.TryGetAppraisalId(instance.Variables);
        if (appraisalId is null)
        {
            _logger.LogWarning(
                "AppraisalId not yet available in Variables for workflow {WorkflowInstanceId}, skipping post-commit events",
                instance.Id);
            return;
        }

        if (InternalAssigneeActivities.TryGetValue(instance.CurrentActivityId ?? "", out var assignmentType))
        {
            PublishInternalAssignedEvent(instance, appraisalId.Value, assignmentType);
        }
    }

    /// <summary>
    /// Activities where landing means "an internal staff member now owns the work", mapped to what
    /// the CASE counts as. Both put bank staff on the job; only the second leaves the appraisal
    /// External, because the book was produced by a company engaged outside the system.
    /// Case-insensitive deliberately — the previous hardcoded <c>==</c> was the only ordinal
    /// case-sensitive activity-id comparison in the codebase.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> InternalAssigneeActivities =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["int-appraisal-execution"] = "Internal",
            ["int-offline-book-keyin"] = "External"
        };

    private void PublishInternalAssignedEvent(
        WorkflowInstance instance, Guid correlationId, string assignmentType)
    {
        var assigneeUserId = instance.CurrentAssignee ?? "";
        if (string.IsNullOrEmpty(assigneeUserId))
        {
            // Nothing else sets the assignment to Assigned on these paths, so bailing here leaves
            // the row Pending indefinitely. Name the appraisal and activity so that state is
            // diagnosable rather than mysterious.
            _logger.LogWarning(
                "No assignee resolved for activity {ActivityId} on workflow {WorkflowInstanceId}; " +
                "skipping InternalAssignedIntegrationEvent for appraisal {AppraisalId}. " +
                "The assignment row will stay Pending until someone is assigned.",
                instance.CurrentActivityId, instance.Id, correlationId);
            return;
        }

        // The off-system path is identified downstream by AssignmentMethod == "Offline"
        // (AppraisalAssignment.IsOfflineEngagement). Stamping it here rather than carrying the
        // admin's manual/roundrobin choice is what keeps SetOfflineExternalEngagement's path guard,
        // the ValuationDate preservation guard, the Rework() engagement-cycle suppression and the
        // OfflineBookDate projection all correct from the moment the case is assigned.
        // The admin's choice is not lost: the UI infers it from whether a keyer was named.
        var isOfflineExternal = string.Equals(
            instance.CurrentActivityId, "int-offline-book-keyin", StringComparison.OrdinalIgnoreCase);

        // Literal rather than a shared symbol: the constant of record is
        // AppraisalAssignment.OfflineAssignmentMethod in the Appraisal domain, which this module
        // cannot reference (it sees only Appraisal.Contracts). Keep the two in step.
        const string offlineAssignmentMethod = "Offline";

        var method = isOfflineExternal
            ? offlineAssignmentMethod
            : instance.Variables.TryGetValue("assignmentMethod", out var am)
              && !string.IsNullOrEmpty(am?.ToString()) ? am.ToString()! : "RoundRobin";
        var followupMethod = instance.Variables.TryGetValue("internalFollowupMethod", out var ifm)
            && !string.IsNullOrEmpty(ifm?.ToString()) ? ifm.ToString() : "RoundRobin";
        var internalStaffId = instance.Variables.TryGetValue("internalFollowupStaffId", out var ifs)
            && !string.IsNullOrEmpty(ifs?.ToString()) ? ifs.ToString() : assigneeUserId;

        var appraisalNumber = instance.Variables.TryGetValue("appraisalNumber", out var an) ? an?.ToString() : null;

        _outbox.Publish(new InternalAssignedIntegrationEvent
        {
            AppraisalId = correlationId,
            AssigneeUserId = assigneeUserId,
            InternalAppraiserId = internalStaffId,
            AssignmentMethod = method,
            InternalFollowupAssignmentMethod = followupMethod,
            CompletedBy = instance.LastCompletedBy,
            AppraisalNumber = appraisalNumber,
            AssignmentType = assignmentType
        }, correlationId: correlationId.ToString());

        _logger.LogInformation(
            "Published InternalAssignedIntegrationEvent after commit: AppraisalId={AppraisalId}, AssigneeUserId={UserId}, Method={Method}",
            correlationId, assigneeUserId, method);
    }

}