using Microsoft.EntityFrameworkCore;
using Workflow.Workflow.Activities;
using Workflow.Workflow.Activities.Approval;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Activities.Factories;
using Workflow.Workflow.Engine.Core;
using Workflow.Workflow.Engine.Expression;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;

namespace Workflow.Workflow.Engine;

/// <summary>
/// Core workflow engine - Orchestration responsibilities
/// Coordinates workflow execution, manages activity lifecycle, and handles execution flow
/// </summary>
public class WorkflowEngine : IWorkflowEngine
{
    private readonly IWorkflowActivityFactory _activityFactory;
    private readonly IFlowControlManager _flowControlManager;
    private readonly IWorkflowLifecycleManager _lifecycleManager;
    private readonly IWorkflowPersistenceService _persistenceService;
    private readonly IWorkflowStateManager _stateManager;
    private readonly IWorkflowDefinitionVersionRepository _versionRepository;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly IEnumerable<IResumeInputHook> _resumeInputHooks;
    private readonly IEnumerable<INextActivityRedirector> _nextActivityRedirectors;
    private readonly ILogger<WorkflowEngine> _logger;

    public WorkflowEngine(
        IWorkflowActivityFactory activityFactory,
        IFlowControlManager flowControlManager,
        IWorkflowLifecycleManager lifecycleManager,
        IWorkflowPersistenceService persistenceService,
        IWorkflowStateManager stateManager,
        IWorkflowDefinitionVersionRepository versionRepository,
        IDateTimeProvider dateTimeProvider,
        IEnumerable<IResumeInputHook> resumeInputHooks,
        IEnumerable<INextActivityRedirector> nextActivityRedirectors,
        ILogger<WorkflowEngine> logger)
    {
        _activityFactory = activityFactory;
        _flowControlManager = flowControlManager;
        _lifecycleManager = lifecycleManager;
        _persistenceService = persistenceService;
        _stateManager = stateManager;
        _versionRepository = versionRepository;
        _dateTimeProvider = dateTimeProvider;
        _resumeInputHooks = resumeInputHooks;
        _nextActivityRedirectors = nextActivityRedirectors;
        _logger = logger;
    }

    public async Task<WorkflowExecutionResult> StartWorkflowAsync(
        Guid workflowDefinitionId,
        string instanceName,
        string startedBy,
        Dictionary<string, object>? initialVariables = null,
        string? correlationId = null,
        Dictionary<string, RuntimeOverride>? assignmentOverrides = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation(
                "ORCHESTRATION: Starting workflow for definition {WorkflowDefinitionId}, correlationId {CorrelationId}",
                workflowDefinitionId, correlationId ?? "N/A");

            // 1. Resolve the currently Published version for this definition (pin the instance to it)
            var publishedVersion =
                await _versionRepository.GetCurrentPublishedAsync(workflowDefinitionId, cancellationToken);
            if (publishedVersion == null)
                return WorkflowExecutionResult.Failed(null,
                    $"No Published workflow version exists for definition {workflowDefinitionId}");
            if (publishedVersion.Status == VersionStatus.Deprecated)
                return WorkflowExecutionResult.Failed(null,
                    $"Workflow definition {workflowDefinitionId} has only a Deprecated version; cannot start new instances");

            // 2. Load workflow schema from the resolved version (never by definition id)
            var workflowSchema =
                await _persistenceService.GetSchemaByVersionIdAsync(publishedVersion.Id, cancellationToken);
            if (workflowSchema == null)
                return WorkflowExecutionResult.Failed(null, $"Workflow definition not found: {workflowDefinitionId}");

            // 3. Initialize a workflow instance via lifecycle manager, pinning it to this version
            var workflowInstance = await _lifecycleManager.InitializeWorkflowAsync(
                workflowDefinitionId, publishedVersion.Id, workflowSchema, instanceName, startedBy, initialVariables,
                correlationId,
                assignmentOverrides, cancellationToken);

            // 3. Get start activity or 1st activity if none is specified
            var startActivity = _flowControlManager.GetStartActivity(workflowSchema);

            // 3.5 Publish the initial transition into the start activity. This is the only
            // transition that doesn't flow through AdvanceWorkflowAsync (which fires from
            // mid-flow advances), so it has its own dedicated publish call.
            await _lifecycleManager.PublishInitialTransitionAsync(
                workflowInstance, startActivity.Id, startedBy, cancellationToken);

            // 4. Execute the workflow from the start activity
            var executionResult =
                await ExecuteWorkflowAsync(workflowSchema, workflowInstance, startActivity, null, false,
                    cancellationToken);

            _logger.LogInformation("ORCHESTRATION: Workflow startup finished with status {Status}",
                executionResult.Status);

            return executionResult;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "ORCHESTRATION: Start request canceled for workflow definition {WorkflowDefinitionId}",
                workflowDefinitionId);
            throw;
        }
        catch (ConflictException)
        {
            // Unmatched decision on the start path (see ExecuteWorkflowAsync): a schema problem, not an
            // instance failure. Don't mark Failed or wrap as "Unexpected error"; MassTransit already
            // skips retries for ConflictException.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "ORCHESTRATION: Unexpected error while starting workflow {WorkflowDefinitionId}, correlationId {CorrelationId}",
                workflowDefinitionId, correlationId);

            if (string.IsNullOrEmpty(correlationId))
                return WorkflowExecutionResult.Failed(null, "Unexpected error occurred during workflow start");

            var workflowInstance =
                await _persistenceService.GetWorkflowInstanceByCorrelationId(correlationId, cancellationToken);

            if (workflowInstance is null)
                return WorkflowExecutionResult.Failed(null, "Unexpected error occurred during workflow start");

            await _lifecycleManager.TransitionWorkflowStateAsync(
                workflowInstance,
                WorkflowStatus.Failed,
                "Workflow failed during startup with unexpected error",
                cancellationToken);

            await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow failed during startup",
                cancellationToken);

            return WorkflowExecutionResult.Failed(workflowInstance,
                "Unexpected error occurred during workflow start");
        }
    }

    public async Task<WorkflowExecutionResult> ResumeWorkflowAsync(
        Guid workflowInstanceId,
        string activityId,
        string completedBy,
        Dictionary<string, object>? input = null,
        Dictionary<string, RuntimeOverride>? nextAssignmentOverrides = null,
        CancellationToken cancellationToken = default)
    {
        BadRequestException? hookRejection = null;
        try
        {
            _logger.LogInformation(
                "ORCHESTRATION: Resuming complete workflow for instance {WorkflowInstanceId} at activity {ActivityId}",
                workflowInstanceId, activityId);

            // 1. Load workflow instance and schema via persistence service
            var workflowInstance =
                await _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, cancellationToken);
            if (workflowInstance == null)
                return WorkflowExecutionResult.Failed(null, $"Workflow instance not found: {workflowInstanceId}");

            var workflowSchema = await _persistenceService.GetSchemaByVersionIdAsync(
                workflowInstance.WorkflowDefinitionVersionId, cancellationToken);
            if (workflowSchema == null)
                return WorkflowExecutionResult.Failed(workflowInstance,
                    $"Workflow version not found: {workflowInstance.WorkflowDefinitionVersionId}");

            // 2. Validate current activity and workflow state
            var validationResult = _stateManager.ValidateWorkflowState(
                workflowInstance,
                activityId,
                WorkflowStatus.Suspended);
            if (!validationResult.IsValid)
            {
                var errorMessage = string.Join(", ", validationResult.ValidationErrors);
                return WorkflowExecutionResult.Failed(workflowInstance, errorMessage);
            }

            var currentActivity = workflowSchema.Activities.FirstOrDefault(a => a.Id == activityId);
            if (currentActivity == null)
                return WorkflowExecutionResult.Failed(workflowInstance,
                    $"Activity definition not found: {activityId}");

            // 3. Update runtime overrides if provided
            if (nextAssignmentOverrides != null && nextAssignmentOverrides.Any())
            {
                var updateResult = await _stateManager.UpdateRuntimeOverridesAsync(
                    workflowInstance, nextAssignmentOverrides, cancellationToken);

                if (!updateResult.IsSuccess)
                    return WorkflowExecutionResult.Failed(workflowInstance,
                        updateResult.ErrorMessage ?? "Runtime override update failed");

                _logger.LogDebug(
                    "ORCHESTRATION: Updated workflow instance {WorkflowInstanceId} with {Count} runtime overrides",
                    workflowInstanceId, nextAssignmentOverrides.Count);
            }

            // 4. Ensure completedBy is available in resume input for activities
            var resumeInput = input ?? new Dictionary<string, object>();
            if (!resumeInput.ContainsKey("completedBy") && !string.IsNullOrEmpty(completedBy))
                resumeInput["completedBy"] = completedBy;

            // 4b. Hooks may validate, strip or add to the input before the activity sees it. Each returns
            // the input to use: the same instance when it changed nothing. Hooks must not mutate the input
            // they are given (the completedBy injection above predates that rule and is idempotent).
            var inputBeforeHooks = resumeInput;
            var resumeContext = new ResumeContext(workflowSchema, workflowInstance, currentActivity, completedBy);
            try
            {
                foreach (var hook in _resumeInputHooks)
                    resumeInput = await hook.BeforeActivityAsync(resumeContext, resumeInput, cancellationToken);
            }
            catch (BadRequestException ex)
            {
                hookRejection = ex; // lets the outer filter pass THIS rejection through as a 400
                throw;
            }

            // Resume the workflow execution using enhanced ExecuteWorkflowAsync
            var executionResult = await ExecuteWorkflowAsync(workflowSchema, workflowInstance,
                currentActivity,
                resumeInput, true, cancellationToken);
            if (!ReferenceEquals(resumeInput, inputBeforeHooks))
                executionResult.StagedInput = resumeInput;

            _logger.LogInformation("ORCHESTRATION: Complete workflow resume finished with status {Status}",
                executionResult.Status);

            return executionResult;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "ORCHESTRATION: Resume request canceled for workflow instance {WorkflowInstanceId} at activity {ActivityId}",
                workflowInstanceId, activityId);
            throw;
        }
        catch (DbUpdateConcurrencyException)
        {
            // A lost optimistic-concurrency race is retryable and must NOT drive the workflow to
            // Failed — that would permanently kill a healthy instance over a transient collision.
            // (The failure-checkpoint below would throw on the same stale token anyway.)
            _logger.LogWarning(
                "ORCHESTRATION: Concurrency conflict resuming workflow instance {WorkflowInstanceId} at activity {ActivityId}; propagating for caller retry",
                workflowInstanceId, activityId);
            throw;
        }
        catch (ApprovalRoundUnresolvableException ex)
        {
            // The submit must be refused and rolled back, not turned into a terminal Failed instance.
            _logger.LogWarning(
                "ORCHESTRATION: Approval round cannot resolve on workflow instance {WorkflowInstanceId} after {ActivityId}; refusing the submit: {Reason}",
                workflowInstanceId, activityId, ex.Message);
            throw;
        }
        catch (ConflictException)
        {
            // Unmatched decision (see ExecuteWorkflowAsync): a schema problem, not an instance failure.
            // Leave the instance untouched and let the caller's transaction roll back.
            throw;
        }
        catch (BadRequestException ex) when (ReferenceEquals(ex, hookRejection))
        {
            // Input rejected by a resume-input hook: a 400 for the caller, not a terminal Failed instance.
            // The caller's transaction rolls back the DB writes; tracked in-memory changes are NOT undone,
            // so the scope this ran in must be discarded (a request scope ends right after the 400).
            // (A BadRequestException from anywhere else keeps the old Failed path below.)
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "ORCHESTRATION: Critical failure in workflow resume for instance {WorkflowInstanceId}",
                workflowInstanceId);

            try
            {
                var workflowInstance =
                    await _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, cancellationToken);
                if (workflowInstance != null)
                {
                    await _lifecycleManager.TransitionWorkflowStateAsync(
                        workflowInstance,
                        WorkflowStatus.Failed,
                        "Workflow failed during resume operation",
                        cancellationToken);

                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow failed during resume",
                        cancellationToken);

                    return WorkflowExecutionResult.Failed(workflowInstance,
                        "Workflow failed during resume operation");
                }
            }
            catch (Exception transitionEx)
            {
                _logger.LogCritical(transitionEx,
                    "ORCHESTRATION: Critical error - failed to transition workflow {WorkflowInstanceId} to failed state during resume error handling",
                    workflowInstanceId);
            }

            return WorkflowExecutionResult.Failed(null, $"Workflow resume failed: {ex.Message}");
        }
    }

    public async Task<WorkflowExecutionResult> ExecuteWorkflowAsync(
        WorkflowSchema workflowSchema,
        WorkflowInstance workflowInstance,
        ActivityDefinition activityToExecute,
        Dictionary<string, object>? resumeInput = null,
        bool isResume = false,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("ORCHESTRATION: {Mode} workflow execution for instance {WorkflowInstanceId}",
            isResume ? "Resuming" : "Starting", workflowInstance.Id);

        // Extract completedBy from resume input so it can be stamped on the first advance.
        var completedBy = resumeInput?.TryGetValue("completedBy", out var cb) == true
            ? cb?.ToString()
            : null;

        var context = new WorkflowExecutionContext(workflowSchema, workflowInstance) { CompletedBy = completedBy };

        var activitiesToExecute = new Queue<ActivityDefinition>();
        activitiesToExecute.Enqueue(activityToExecute);

        // Track if this is the first activity to handle resume vs. start logic
        var isFirstActivity = true;

        while (activitiesToExecute.Count > 0)
        {
            var currentActivity = activitiesToExecute.Dequeue();

            // Handle the first activity differently for start vs. resume
            var consumedResume = isFirstActivity && isResume;
            ActivityResult activityResult;
            if (isFirstActivity && isResume)
            {
                // Resume workflow and execute the current activity with resume input
                await _lifecycleManager.ResumeWorkflowAsync(workflowInstance, "Resuming workflow", cancellationToken);
                activityResult = await ExecuteSingleActivityAsync(context, currentActivity,
                    resumeInput ?? new Dictionary<string, object>(), true, cancellationToken);
            }
            else
            {
                // Execute activity normally for new workflow or subsequent activities
                activityResult =
                    await ExecuteSingleActivityAsync(context, currentActivity, null, false, cancellationToken);
            }

            isFirstActivity = false; // Only the first activity gets special resume treatment

            // Handle activity results based on status
            switch (activityResult.Status)
            {
                case ActivityResultStatus.Completed:
                case ActivityResultStatus.Skipped:
                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Activity completed",
                        cancellationToken);

                    // --- Fork handling: if a ForkActivity just completed, start parallel branches ---
                    if (currentActivity.Type == ActivityTypes.ForkActivity)
                    {
                        var forkResult = await HandleForkCompletionAsync(
                            context, currentActivity, activityResult, completedBy, cancellationToken);
                        if (forkResult != null)
                            return forkResult;
                        // If forkResult is null, no branches were created (e.g., 0 active branches) - fall through to normal next
                    }

                    // --- Branch completion: if in parallel mode and a branch activity completed ---
                    if (workflowInstance.IsInParallelMode() && isResume)
                    {
                        var branchResult = await HandleBranchActivityCompletionAsync(
                            context, currentActivity, activityResult, cancellationToken);
                        if (branchResult != null)
                            return branchResult;
                    }

                    // A fork/join helper finished a join and wants normal flow to continue AFTER it, not
                    // re-route from the branch activity that just completed.
                    if (context.ContinueWith is { } continueWith)
                    {
                        context.ContinueWith = null;
                        activitiesToExecute.Enqueue(continueWith);
                        break;
                    }

                    // Determine the next activity (normal single-path flow)
                    var nextActivity = await DetermineNextWorkflowActivityAsync(
                        context, currentActivity, activityResult, completedBy, cancellationToken);

                    if (nextActivity == null)
                    {
                        // Zero outgoing transitions = a legitimate end of the graph. Outgoing transitions
                        // that none matched = a decision the schema has no edge for. Completing the
                        // workflow here would silently drop the appraisal, so refuse instead: the
                        // ConflictException (409) propagates through the ambient transaction, which
                        // rolls back the activity completion, so the task and CurrentActivityId are
                        // left exactly as they were.
                        if (context.Schema.Transitions.Any(t => t.From == currentActivity.Id && t.IsFollowed()))
                            throw new ConflictException(
                                $"No transition matches decision '{DescribeDecision(activityResult, workflowInstance, consumedResume ? resumeInput : null)}' from activity '{currentActivity.Id}'");

                        await _lifecycleManager.CompleteWorkflowAsync(workflowInstance, completedBy, cancellationToken);
                        await _stateManager.CreateCheckpointAsync(workflowInstance,
                            "Workflow completed successfully", cancellationToken);
                        return WorkflowExecutionResult.Completed(workflowInstance);
                    }

                    // Continue to next activity
                    activitiesToExecute.Enqueue(nextActivity);
                    break;

                case ActivityResultStatus.Failed:
                    var errorMessage = activityResult.ErrorMessage ?? "Activity failed";
                    _logger.LogWarning("ENGINE: Activity {ActivityId} failed: {Error}",
                        currentActivity.Id, errorMessage);

                    await _lifecycleManager.TransitionWorkflowStateAsync(
                        workflowInstance,
                        WorkflowStatus.Failed,
                        errorMessage,
                        cancellationToken);

                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow failed", cancellationToken);
                    return WorkflowExecutionResult.Failed(workflowInstance, errorMessage);

                case ActivityResultStatus.Pending:
                    var pauseReason = $"Activity {currentActivity.Id} requires external completion";
                    _logger.LogInformation("ENGINE: Pausing workflow {WorkflowInstanceId}: {Reason}",
                        workflowInstance.Id, pauseReason);

                    await _lifecycleManager.PauseWorkflowAsync(workflowInstance, pauseReason, cancellationToken);
                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow paused", cancellationToken);
                    return WorkflowExecutionResult.Pending(workflowInstance, currentActivity.Id);

                default:
                    var unknownStatusError = $"Unknown activity result status: {activityResult.Status}";
                    _logger.LogError("ENGINE: {Error} for activity {ActivityId}",
                        unknownStatusError, currentActivity.Id);

                    await _lifecycleManager.TransitionWorkflowStateAsync(
                        workflowInstance,
                        WorkflowStatus.Failed,
                        unknownStatusError,
                        cancellationToken);

                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow failed", cancellationToken);
                    return WorkflowExecutionResult.Failed(workflowInstance, unknownStatusError);
            }
        }

        // This should not be reached due to the logic above, but keeping as a safety net
        _logger.LogInformation("ENGINE: Completing workflow {WorkflowInstanceId} (fallback)",
            workflowInstance.Id);

        await _lifecycleManager.CompleteWorkflowAsync(workflowInstance, completedBy, cancellationToken);

        // Checkpoint fallback workflow completion
        await _stateManager.CreateCheckpointAsync(workflowInstance,
            "Workflow completed via fallback path", cancellationToken);

        return WorkflowExecutionResult.Completed(workflowInstance);
    }

    [Obsolete("Remain for testing purpose, later will change to new ExecuteSingleActivityAsync")]
    public async Task<ActivityResult> ExecuteActivityAsync(
        ActivityDefinition activityDefinition,
        ActivityContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var activity = _activityFactory.CreateActivity(activityDefinition.Type);
            var result = await activity.ExecuteAsync(context, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ENGINE: Failed to execute activity {ActivityId}", activityDefinition.Id);
            return ActivityResult.Failed($"Activity execution failed: {ex.Message}");
        }
    }

    [Obsolete("Remain for testing purpose, later will change to new ExecuteSingleActivityAsync")]
    public async Task<ActivityResult> ResumeActivityAsync(
        ActivityDefinition activityDefinition,
        ActivityContext context,
        Dictionary<string, object> resumeInput,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var activity = _activityFactory.CreateActivity(activityDefinition.Type);
            var result = await activity.ResumeAsync(context, resumeInput, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ENGINE: Failed to resume activity {ActivityId}", activityDefinition.Id);
            return ActivityResult.Failed($"Activity resume failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Executes or resumes a single activity with state management and error handling
    /// </summary>
    private async Task<ActivityResult> ExecuteSingleActivityAsync(
        WorkflowExecutionContext context,
        ActivityDefinition activityDefinition,
        Dictionary<string, object>? resumeInput = null,
        bool isResume = false,
        CancellationToken cancellationToken = default)
    {
        var startTime = _dateTimeProvider.ApplicationNow;

        _logger.LogDebug("ENGINE: Starting {Mode} of activity {ActivityId} of type {ActivityType}",
            isResume ? "resume" : "execution", activityDefinition.Id, activityDefinition.Type);

        try
        {
            // 1. Create activity context
            var activityContext = context.CreateActivityContext(activityDefinition);

            // 2. Execute or resume the activity (no engine-wide transaction)
            var activity = _activityFactory.CreateActivity(activityDefinition.Type);

            ActivityResult activityResult;
            if (isResume && resumeInput != null)
                activityResult = await activity.ResumeAsync(activityContext, resumeInput, cancellationToken);
            else
                activityResult = await activity.ExecuteAsync(activityContext, cancellationToken);

            if (activityResult.Status == ActivityResultStatus.Failed)
                return ActivityResult.Failed(activityResult.ErrorMessage ??
                                             (isResume ? "Activity resume failed" : "Activity execution failed"));

            // 3. Update workflow variables after activity completes
            if (activityResult.OutputData.Any())
            {
                // Update variables in memory (no database operation)
                var stateUpdateResult = await _stateManager.UpdateWorkflowVariablesAsync(
                    context.WorkflowInstance, activityResult.OutputData, cancellationToken);

                if (!stateUpdateResult.IsSuccess)
                    return ActivityResult.Failed(stateUpdateResult.ErrorMessage ?? "Variable update failed");

                await _stateManager.CreateCheckpointAsync(
                    context.WorkflowInstance,
                    $"Variables updated after {activityDefinition.Id} completion",
                    cancellationToken);
            }

            // 4. Track execution in context metadata
            var duration = _dateTimeProvider.ApplicationNow - startTime;
            context.TrackExecutionStep(activityDefinition.Id, activityResult.Status, duration);

            _logger.LogDebug(
                "ENGINE: Successfully completed execution of activity {ActivityId} in {Duration}ms",
                activityDefinition.Id, duration.TotalMilliseconds);

            return activityResult;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Infrastructure-level, not a business failure: the caller lost an optimistic-concurrency
            // race and must reload and retry the whole unit. Converting it to ActivityResult.Failed
            // would hide it from the caller's retry filter AND mark a perfectly healthy activity as
            // failed. Let it propagate untouched — do NOT track a failed execution step.
            throw;
        }
        catch (ApprovalRoundUnresolvableException)
        {
            // Same reasoning: the caller's submit must roll back (see the exception).
            throw;
        }
        catch (Exception ex)
        {
            var duration = _dateTimeProvider.ApplicationNow - startTime;
            context.TrackExecutionStep(activityDefinition.Id, ActivityResultStatus.Failed, duration);

            _logger.LogError(ex, "ENGINE: Critical error during execution of activity {ActivityId}",
                activityDefinition.Id);

            return ActivityResult.Failed($"Activity execution failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Determines the next activity to execute after a completed activity
    /// </summary>
    private async Task<ActivityDefinition?> DetermineNextWorkflowActivityAsync(
        WorkflowExecutionContext context,
        ActivityDefinition currentActivity,
        ActivityResult activityResult,
        string? completedBy = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogDebug("ENGINE: Determining next activity after {ActivityId}", currentActivity.Id);

            // Determine next activity using flow control manager
            var nextActivityId = await _flowControlManager.DetermineNextActivityAsync(
                context.Schema, currentActivity.Id, activityResult,
                context.WorkflowInstance.Variables, cancellationToken);

            if (string.IsNullOrEmpty(nextActivityId))
            {
                _logger.LogDebug("ENGINE: No next activity found - workflow will complete");
                return null; // Indicates workflow completion
            }

            var nextActivity = context.Schema.Activities.FirstOrDefault(a => a.Id == nextActivityId);
            if (nextActivity == null)
            {
                var errorMessage = $"Unknown workflow activity: {nextActivityId}";
                _logger.LogError("ENGINE: {Error}", errorMessage);

                throw new InvalidOperationException(errorMessage);
            }

            foreach (var redirector in _nextActivityRedirectors)
                nextActivity = await redirector.RedirectAsync(
                    context, currentActivity.Id, nextActivity, cancellationToken);
            nextActivityId = nextActivity.Id;

            // Advance workflow to the next activity
            await _lifecycleManager.AdvanceWorkflowAsync(context.WorkflowInstance, nextActivityId,
                completedBy: completedBy, cancellationToken: cancellationToken);

            _logger.LogDebug("ENGINE: Successfully determined next activity {NextActivityId}", nextActivityId);
            return nextActivity;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            var errorMessage = $"Error determining next activity after {currentActivity.Id}: {ex.Message}";
            _logger.LogError(ex, "ENGINE: {Error}", errorMessage);

            throw;
        }
    }

    /// <summary>
    /// Handles fork activity completion: creates branch activity states and starts first branch.
    /// Returns a WorkflowExecutionResult if the engine should stop (e.g., pending), or null to continue normal flow.
    /// </summary>
    private async Task<WorkflowExecutionResult?> HandleForkCompletionAsync(
        WorkflowExecutionContext context,
        ActivityDefinition forkActivity,
        ActivityResult activityResult,
        string? completedBy,
        CancellationToken cancellationToken)
    {
        var workflowInstance = context.WorkflowInstance;
        var forkId = activityResult.OutputData.TryGetValue("forkId", out var fid) ? fid?.ToString() : null;

        if (string.IsNullOrEmpty(forkId))
            return null; // No fork context, fall through to normal routing

        var branchTargets = _flowControlManager.DetermineNextActivitiesForFork(
            context.Schema, forkActivity.Id, activityResult);

        if (!branchTargets.Any())
        {
            // Every branch condition was false: there is nothing to run and nothing to join, so skip the
            // whole fork. Normal routing would follow a branch edge into a Join that has no fork context.
            if (activityResult.OutputData.TryGetValue("activeBranches", out var active) && active is 0)
                return await SkipForkToAfterJoinAsync(context, forkActivity, forkId, completedBy, cancellationToken);

            _logger.LogDebug("ENGINE: Fork {ForkId} produced no branch targets, continuing normally", forkId);
            return null;
        }

        _logger.LogInformation("ENGINE: Fork {ForkId} creating {Count} branch activities",
            forkId, branchTargets.Count);

        // Create BranchActivityState entries for all branches
        foreach (var (branchId, activityId) in branchTargets)
        {
            workflowInstance.AddBranchActivity(new BranchActivityState
            {
                ForkId = forkId,
                BranchId = branchId,
                ActivityId = activityId,
                Status = "Pending"
            });
        }

        // Start the first activity of the first branch; PickNextBranchOrComplete then starts the others as
        // each one parks (human task) so every branch has its work open at the same time.
        return await PickNextBranchOrComplete(context, forkId, cancellationToken, completedBy);
    }

    /// <summary>
    /// A Fork that activated no branch: continue with whatever follows its Join, routed exactly like any other
    /// hop (redirectors, completedBy). Returns a result only when the workflow ends or fails here; otherwise sets
    /// <see cref="WorkflowExecutionContext.ContinueWith"/> and returns null. With no Join pointing at this Fork,
    /// falls back to normal routing (null, nothing set).
    /// </summary>
    private async Task<WorkflowExecutionResult?> SkipForkToAfterJoinAsync(
        WorkflowExecutionContext context,
        ActivityDefinition forkActivity,
        string forkId,
        string? completedBy,
        CancellationToken cancellationToken)
    {
        var workflowInstance = context.WorkflowInstance;
        var join = context.Schema.Activities.FirstOrDefault(a =>
            a.Type == ActivityTypes.JoinActivity && PropertyString(a.Properties, "forkId") == forkActivity.Id);
        if (join is null) return null;

        // Skipping the same fork twice in one run means nothing in between waited for a human, so its conditions
        // cannot change: it would loop here forever.
        if (!context.SkippedForks.Add(forkActivity.Id))
            return await FailWorkflowAsync(workflowInstance,
                $"Fork '{forkActivity.Id}' activated no branch twice in a row without any human step in between; the workflow would loop forever",
                cancellationToken);

        _logger.LogInformation("ENGINE: Fork {ForkId} activated no branch, skipping to after join {JoinId}",
            forkId, join.Id);

        // What a Join run would leave behind for zero branches, so conditions after the Join never read last round's.
        var joinOutput = new Dictionary<string, object>
        {
            ["forkId"] = forkId,
            ["joinType"] = PropertyString(join.Properties, "joinType") ?? "all",
            ["completedBranches"] = 0,
            ["totalBranches"] = 0,
            ["mergedData"] = new Dictionary<string, object>(),
            ["joinCompletedAt"] = _dateTimeProvider.ApplicationNow,
            [$"fork_{forkId}"] = null!,
            [$"fork_{forkId}_results"] = null!
        };
        joinOutput["lastJoinResult"] = new Dictionary<string, object>(joinOutput);
        workflowInstance.UpdateVariables(joinOutput);
        // The Fork's own leftovers from the previous round (not part of a Join's output).
        workflowInstance.UpdateVariables(new Dictionary<string, object>
        {
            ["branchIds"] = new List<string>(),
            [$"fork_{forkId}_branches"] = null!
        });

        var afterJoin = await DetermineNextWorkflowActivityAsync(
            context, join, ActivityResult.Success(joinOutput), completedBy, cancellationToken);

        if (afterJoin is null)
        {
            if (context.Schema.Transitions.Any(t => t.From == join.Id && t.IsFollowed()))
                throw new ConflictException($"No transition matches from activity '{join.Id}'");

            await _lifecycleManager.CompleteWorkflowAsync(workflowInstance, completedBy, cancellationToken);
            await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow completed after skipped fork", cancellationToken);
            return WorkflowExecutionResult.Completed(workflowInstance);
        }

        context.ContinueWith = afterJoin;
        return null;
    }

    /// <summary>
    /// Same as the main loop's Failed branch: the instance is moved to Failed and checkpointed before the
    /// result is returned, so a failure inside a branch/join helper never leaves it Running.
    /// </summary>
    private async Task<WorkflowExecutionResult> FailWorkflowAsync(
        WorkflowInstance workflowInstance, string errorMessage, CancellationToken cancellationToken)
    {
        _logger.LogWarning("ENGINE: Failing workflow {WorkflowInstanceId}: {Error}", workflowInstance.Id, errorMessage);
        await _lifecycleManager.TransitionWorkflowStateAsync(workflowInstance, WorkflowStatus.Failed, errorMessage,
            cancellationToken);
        await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow failed", cancellationToken);
        return WorkflowExecutionResult.Failed(workflowInstance, errorMessage);
    }

    /// <summary>
    /// After a branch activity completes, advance the branch or evaluate join.
    /// Returns a WorkflowExecutionResult, or null if the engine should continue normal flow.
    /// </summary>
    private async Task<WorkflowExecutionResult?> HandleBranchActivityCompletionAsync(
        WorkflowExecutionContext context,
        ActivityDefinition completedActivity,
        ActivityResult activityResult,
        CancellationToken cancellationToken)
    {
        var workflowInstance = context.WorkflowInstance;
        var branchState = workflowInstance.GetBranchActivity(completedActivity.Id);

        if (branchState == null)
            return null; // Not a branch activity, fall through to normal flow

        var forkId = branchState.ForkId;
        var branchId = branchState.BranchId;

        _logger.LogDebug("ENGINE: Branch activity {ActivityId} completed for fork {ForkId} branch {BranchId}",
            completedActivity.Id, forkId, branchId);

        // Determine next activity in this branch
        var nextActivityId = await _flowControlManager.DetermineNextActivityAsync(
            context.Schema, completedActivity.Id, activityResult,
            workflowInstance.Variables, cancellationToken);

        if (string.IsNullOrEmpty(nextActivityId))
        {
            // Same rule as the main path: outgoing edges that none matched is a schema gap, not the end of the
            // branch (dropping it would leave the Join waiting forever). The ConflictException rolls the completion back.
            if (context.Schema.Transitions.Any(t => t.From == completedActivity.Id && t.IsFollowed()))
                throw new ConflictException(
                    $"No transition matches decision '{DescribeDecision(activityResult, workflowInstance)}' from activity '{completedActivity.Id}'");

            // Branch has no next activity - mark completed and remove
            workflowInstance.RemoveBranchActivity(forkId, branchId);
            return await PickNextBranchOrComplete(context, forkId, cancellationToken);
        }

        var nextActivityDef = context.Schema.Activities.FirstOrDefault(a => a.Id == nextActivityId);
        if (nextActivityDef == null)
            return await FailWorkflowAsync(workflowInstance, $"Unknown activity: {nextActivityId}", cancellationToken);

        // Is the next activity a JoinActivity?
        if (nextActivityDef.Type == ActivityTypes.JoinActivity)
        {
            // Record branch result in fork results variable
            RecordBranchResult(workflowInstance, forkId, branchId, activityResult);
            workflowInstance.RemoveBranchActivity(forkId, branchId);

            // Try executing the join to see if condition is met
            await _lifecycleManager.AdvanceWorkflowAsync(workflowInstance, nextActivityId,
                completedBy: context.CompletedBy, cancellationToken: cancellationToken);
            var joinResult = await ExecuteSingleActivityAsync(context, nextActivityDef, null, false, cancellationToken);

            if (joinResult.Status == ActivityResultStatus.Completed)
            {
                // Join condition met - clear all branch state for this fork and continue past join
                workflowInstance.ClearBranchActivities(forkId);
                _logger.LogInformation("ENGINE: Join completed for fork {ForkId}, continuing workflow", forkId);

                // Same hop as everywhere else: redirectors run and the actor is stamped.
                var afterJoinDef = await DetermineNextWorkflowActivityAsync(
                    context, nextActivityDef, joinResult, context.CompletedBy, cancellationToken);

                if (afterJoinDef is null)
                {
                    // Same rule as the main path: outgoing edges that none matched is a schema gap, not an end.
                    if (context.Schema.Transitions.Any(t => t.From == nextActivityDef.Id && t.IsFollowed()))
                        throw new ConflictException(
                            $"No transition matches decision '{DescribeDecision(joinResult, workflowInstance)}' from activity '{nextActivityDef.Id}'");

                    await _lifecycleManager.CompleteWorkflowAsync(workflowInstance, context.CompletedBy, cancellationToken);
                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Workflow completed after join", cancellationToken);
                    return WorkflowExecutionResult.Completed(workflowInstance);
                }

                // Let the main loop execute the post-join activity (and whatever follows it).
                context.ContinueWith = afterJoinDef;
                return null;
            }

            if (joinResult.Status == ActivityResultStatus.Pending)
            {
                // Join not ready yet - pick next pending branch
                return await PickNextBranchOrComplete(context, forkId, cancellationToken);
            }

            return await FailWorkflowAsync(workflowInstance, joinResult.ErrorMessage ?? "Join activity failed", cancellationToken);
        }

        // Next activity is another activity within the branch - update branch state and execute it
        workflowInstance.UpdateBranchActivityId(forkId, branchId, nextActivityId);
        await _lifecycleManager.AdvanceWorkflowAsync(workflowInstance, nextActivityId,
            completedBy: context.CompletedBy, cancellationToken: cancellationToken);

        var nextResult = await ExecuteSingleActivityAsync(context, nextActivityDef, null, false, cancellationToken);

        switch (nextResult.Status)
        {
            case ActivityResultStatus.Pending:
                // This branch now waits for its human; start any branch that has not begun yet before pausing.
                await _stateManager.CreateCheckpointAsync(workflowInstance, "Branch activity started", cancellationToken);
                return await PickNextBranchOrComplete(context, forkId, cancellationToken);

            case ActivityResultStatus.Failed:
                return await FailWorkflowAsync(workflowInstance, nextResult.ErrorMessage ?? "Branch activity failed", cancellationToken);

            case ActivityResultStatus.Completed:
            case ActivityResultStatus.Skipped:
                await _stateManager.CreateCheckpointAsync(workflowInstance, "Branch activity completed", cancellationToken);
                return await HandleBranchActivityCompletionAsync(context, nextActivityDef, nextResult, cancellationToken);

            default:
                return await FailWorkflowAsync(workflowInstance, $"Unknown status: {nextResult.Status}", cancellationToken);
        }
    }

    /// <summary>
    /// Picks the next pending branch activity to work on, or completes if no branches remain.
    /// </summary>
    private async Task<WorkflowExecutionResult?> PickNextBranchOrComplete(
        WorkflowExecutionContext context,
        string forkId,
        CancellationToken cancellationToken,
        string? completedBy = null)
    {
        var workflowInstance = context.WorkflowInstance;
        var remainingBranches = workflowInstance.ActiveBranchActivities
            .Where(b => b.ForkId == forkId && b.Status == "Pending")
            .ToList();

        if (remainingBranches.Any())
        {
            // Pick next pending branch and execute it
            var nextBranch = remainingBranches.First();
            var nextBranchDef = context.Schema.Activities.FirstOrDefault(a => a.Id == nextBranch.ActivityId);

            if (nextBranchDef == null)
                return await FailWorkflowAsync(workflowInstance, $"Branch activity not found: {nextBranch.ActivityId}", cancellationToken);

            nextBranch.Status = "Running";
            // completedBy only on the Fork's own first hop; starting a sibling branch is not something the actor completed.
            await _lifecycleManager.AdvanceWorkflowAsync(workflowInstance, nextBranch.ActivityId,
                completedBy: completedBy, cancellationToken: cancellationToken);

            var branchResult = await ExecuteSingleActivityAsync(context, nextBranchDef, null, false, cancellationToken);

            switch (branchResult.Status)
            {
                case ActivityResultStatus.Pending:
                    // This branch now waits for its human; start the remaining branches before pausing.
                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Branch started", cancellationToken);
                    return await PickNextBranchOrComplete(context, forkId, cancellationToken);

                case ActivityResultStatus.Failed:
                    return await FailWorkflowAsync(workflowInstance, branchResult.ErrorMessage ?? "Branch activity failed", cancellationToken);

                case ActivityResultStatus.Completed:
                case ActivityResultStatus.Skipped:
                    await _stateManager.CreateCheckpointAsync(workflowInstance, "Branch activity completed", cancellationToken);
                    return await HandleBranchActivityCompletionAsync(context, nextBranchDef, branchResult, cancellationToken);

                default:
                    return await FailWorkflowAsync(workflowInstance, $"Unknown status: {branchResult.Status}", cancellationToken);
            }
        }

        // No more branches - all branches completed but join not ready yet
        // This means we are waiting for external completions on other branches
        _logger.LogDebug("ENGINE: No more pending branches for fork {ForkId}, waiting", forkId);

        // Check if there are any branches left at all for this fork
        var anyBranches = workflowInstance.ActiveBranchActivities.Any(b => b.ForkId == forkId);
        if (!anyBranches)
        {
            // All branches completed but join returned Pending - this is unexpected
            _logger.LogWarning("ENGINE: All branches for fork {ForkId} completed but join still pending", forkId);
        }

        await _lifecycleManager.PauseWorkflowAsync(workflowInstance,
            "Waiting for remaining branches to complete", cancellationToken);
        await _stateManager.CreateCheckpointAsync(workflowInstance, "Waiting for branches", cancellationToken);

        // Return pending with current activity
        return WorkflowExecutionResult.Pending(workflowInstance, workflowInstance.CurrentActivityId);
    }

    /// <summary>
    /// Records a branch execution result into workflow variables for the join activity to read.
    /// </summary>
    private void RecordBranchResult(
        WorkflowInstance workflowInstance,
        string forkId,
        string branchId,
        ActivityResult activityResult)
    {
        var resultsKey = $"fork_{forkId}_results";
        Dictionary<string, BranchExecutionResult> results;

        if (workflowInstance.Variables.TryGetValue(resultsKey, out var existingObj) &&
            existingObj is Dictionary<string, BranchExecutionResult> existingResults)
        {
            results = existingResults;
        }
        else if (workflowInstance.Variables.TryGetValue(resultsKey, out var jsonObj) &&
                 jsonObj is JsonElement { ValueKind: JsonValueKind.Object } je)
        {
            results = JsonSerializer.Deserialize<Dictionary<string, BranchExecutionResult>>(je.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        else
        {
            results = new Dictionary<string, BranchExecutionResult>();
        }

        results[branchId] = new BranchExecutionResult
        {
            BranchId = branchId,
            Status = BranchStatus.Completed,
            OutputData = activityResult.OutputData,
            CompletedAt = _dateTimeProvider.ApplicationNow
        };

        workflowInstance.UpdateVariables(new Dictionary<string, object> { [resultsKey] = results });
    }

    public async Task<WorkflowValidationResult> ValidateWorkflowDefinitionAsync(
        WorkflowSchema workflowSchema,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("ORCHESTRATION: Starting workflow definition validation");

        var errors = new List<WorkflowValidationError>();

        // Malformed input (JSON nulls) must come back as a validation error, never as an exception.
        var malformed = FindMalformedShape(workflowSchema);
        if (malformed is not null)
        {
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.Structure, malformed));
            return new WorkflowValidationResult { Errors = errors };
        }

        try
        {
            // Same checks the read path applies, so a draft that saves also loads.
            errors.AddRange(WorkflowPersistenceService.GetStructuralErrors(workflowSchema)
                .Select(m => new WorkflowValidationError(WorkflowValidationCodes.Structure, m)));

            var activityIds = workflowSchema.Activities.Select(a => a.Id).ToHashSet();
            ValidateTransitions(workflowSchema, activityIds, errors);
            ValidateStartAndEnd(workflowSchema, errors);
            ValidateReachability(workflowSchema, errors);
            ValidateDecisionCoverage(workflowSchema, errors);
            ValidateForkJoin(workflowSchema, errors);
            ValidateActivityNames(workflowSchema, errors);
            ValidateForkBranchActivities(workflowSchema, errors);
            ValidateConditionExpressions(workflowSchema, errors);
            ValidateDecisionVariables(workflowSchema, errors);
            ValidateSwitchCaseOperators(workflowSchema, errors);
            await ValidateActivitiesAsync(workflowSchema, errors, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "ORCHESTRATION: Workflow definition validation failed unexpectedly");
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ValidationFailed,
                $"Validation could not complete: {ex.Message}"));
        }

        if (errors.Count > 0)
            _logger.LogWarning("Workflow schema validation found {Count} problem(s): {Errors}",
                errors.Count, string.Join("; ", errors.Select(e => e.Message)));

        return new WorkflowValidationResult { Errors = errors };
    }

    private static string? FindMalformedShape(WorkflowSchema? schema)
    {
        if (schema is null) return "Workflow schema is missing";
        if (schema.Activities is null) return "Workflow schema has no 'activities' list";
        if (schema.Transitions is null) return "Workflow schema has no 'transitions' list";
        if (schema.Activities.Any(a => a is null)) return "Workflow schema has an empty activity entry";
        if (schema.Transitions.Any(t => t is null)) return "Workflow schema has an empty transition entry";
        if (schema.Activities.FirstOrDefault(a => a.Properties is null) is { } noProps)
            return $"Activity '{noProps.Id}' has null properties (use an empty object)";
        if (schema.Transitions.FirstOrDefault(t => t.Properties is null) is { } noTProps)
            return $"Transition '{noTProps.Id}' has null properties (use an empty object)";
        return null;
    }

    private static void ValidateTransitions(WorkflowSchema schema, HashSet<string> activityIds,
        List<WorkflowValidationError> errors)
    {
        foreach (var t in schema.Transitions)
        {
            if (!activityIds.Contains(t.From))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.UnknownSourceActivity,
                    $"Transition '{t.Id}' starts at unknown activity '{t.From}'", t.From, t.Id));

            if (!activityIds.Contains(t.To))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.UnknownTargetActivity,
                    $"Transition '{t.Id}' points to unknown activity '{t.To}'", t.From, t.Id));

            if (t.Type == TransitionType.Conditional && string.IsNullOrWhiteSpace(t.Condition))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.MissingCondition,
                    $"Conditional transition '{t.Id}' from '{t.From}' to '{t.To}' has no condition", t.From, t.Id));
        }
    }

    private static void ValidateStartAndEnd(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        if (schema.Activities.Count == 0) return;

        var starts = schema.Activities
            .Where(a => a.IsStartActivity || a.Type == ActivityTypes.StartActivity)
            .ToList();
        if (starts.Count == 0)
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.NoStartActivity,
                "Workflow has no start activity (isStartActivity or type StartActivity)"));
        else if (starts.Count > 1)
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.MultipleStartActivities,
                $"Workflow has {starts.Count} start activities: {string.Join(", ", starts.Select(a => a.Id))}"));

        if (!schema.Activities.Any(a => a.IsEndActivity || a.Type == ActivityTypes.EndActivity))
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.NoEndActivity,
                "Workflow has no end activity (isEndActivity or type EndActivity)"));
    }

    private static void ValidateReachability(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        var start = schema.FindStartActivity();
        if (start is null) return; // reported by ValidateStartAndEnd

        var reachable = new HashSet<string> { start.Id };
        var queue = new Queue<string>();
        queue.Enqueue(start.Id);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var t in schema.Transitions.Where(t => t.From == current && t.IsFollowed()))
                if (reachable.Add(t.To))
                    queue.Enqueue(t.To);
        }

        foreach (var a in schema.Activities.Where(a => !reachable.Contains(a.Id)))
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.UnreachableActivity,
                $"Activity '{a.Id}' cannot be reached from start activity '{start.Id}'", a.Id));
    }

    /// <summary>
    /// Every value an activity can emit as its decision must have an edge: a Conditional transition whose
    /// condition tests <c>== 'value'</c>, or a Normal fallback transition. Otherwise the runtime refuses
    /// the completion (see ExecuteWorkflowAsync) and the task is stuck.
    /// </summary>
    private static void ValidateDecisionCoverage(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        // Inside a fork branch the runtime treats the LAST activity (no outgoing edge) as the branch
        // terminal, so every activity reachable from a branch start without crossing a Join is exempt.
        var forkBranchTargets = schema.Transitions
            .Where(t => t.Properties.ContainsKey("branchId"))
            .Select(t => t.To)
            .ToHashSet();
        var branchActivities = new HashSet<string>(forkBranchTargets);
        var queue = new Queue<string>(forkBranchTargets);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var t in schema.Transitions.Where(t => t.From == current && t.IsFollowed()))
            {
                var target = schema.Activities.FirstOrDefault(a => a.Id == t.To);
                if (target is null || target.Type == ActivityTypes.JoinActivity) continue;
                if (branchActivities.Add(t.To)) queue.Enqueue(t.To);
            }
        }

        foreach (var activity in schema.Activities)
        {
            var outgoing = schema.Transitions.Where(t => t.From == activity.Id && t.IsFollowed()).ToList();

            // A non-end activity with no way out silently completes the workflow at runtime
            // (ExecuteWorkflowAsync treats zero outgoing transitions as the end of the graph).
            if (outgoing.Count == 0 && !activity.IsEndActivity && activity.Type != ActivityTypes.EndActivity
                && !branchActivities.Contains(activity.Id))
            {
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.DeadEndActivity,
                    $"Activity '{activity.Id}' is not an end activity but has no outgoing transition; completing it would end the workflow",
                    activity.Id));
                continue;
            }

            var outcomes = GetOutcomeVocabulary(activity);
            if (outcomes.Count == 0) continue;
            if (outgoing.Any(t => t.Type == TransitionType.Normal)) continue;

            // Edges that never look at the decision (e.g. routing purely on entrySource) are not a
            // decision-coverage problem; the vocabulary only matters when some edge tests it.
            var decisionVariable = activity.Type == ActivityTypes.SwitchActivity ? CaseVariable : DecisionVariable;
            if (!outgoing.Any(t => t.Condition is not null && decisionVariable.IsMatch(t.Condition))) continue;

            foreach (var outcome in outcomes)
            {
                var covered = outgoing.Any(t => t.Type == TransitionType.Conditional &&
                                                ConditionTestsValue(t.Condition, outcome));
                if (!covered)
                    errors.Add(new WorkflowValidationError(WorkflowValidationCodes.DecisionWithoutTransition,
                        $"Activity '{activity.Id}' can produce decision '{outcome}' but has no transition for it",
                        activity.Id));
            }
        }
    }

    // Whole-identifier match: "int_pma_input_decisionTaken == 'P'" does not test the decision variable.
    private static readonly System.Text.RegularExpressions.Regex DecisionVariable = new(@"\bdecision\b",
        System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly System.Text.RegularExpressions.Regex CaseVariable = new(@"\bcase\b",
        System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    // `x == 'v'` and `'v' == x`, any whitespace, single or double quotes.
    private static bool ConditionTestsValue(string? condition, string value)
    {
        if (condition is null) return false;
        var v = System.Text.RegularExpressions.Regex.Escape(value);
        return System.Text.RegularExpressions.Regex.IsMatch(condition,
            $@"==\s*(['""]){v}\1|(['""]){v}\2\s*==", System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// The set of decision values an activity's runtime implementation can emit, derived from its
    /// properties the same way the activity classes read them.
    /// </summary>
    private static HashSet<string> GetOutcomeVocabulary(ActivityDefinition activity)
    {
        var props = activity.Properties;
        var outcomes = new HashSet<string>(StringComparer.Ordinal);

        switch (activity.Type)
        {
            case ActivityTypes.TaskActivity:
            {
                // TaskActivity.EvaluateDecisionConditions: when decisionConditions exist the decision is the
                // first matching key (else "default"/"unknown", never the raw action); only without any
                // conditions is the raw action value emitted.
                var conditionKeys = PropertyEntries(props, "decisionConditions").Select(c => c.Key).ToList();
                if (conditionKeys.Count > 0)
                    outcomes.UnionWith(conditionKeys);
                else
                    foreach (var action in PropertyArray(props, "actions"))
                        if (ObjectString(action, "value") is { } value)
                            outcomes.Add(value);
                break;
            }
            case ActivityTypes.ApprovalActivity:
                // ApprovalActivity never emits a raw vote. The round resolves to majority.targetVote
                // (default "approve"), to "route_back" on a route-back vote (only possible when voteOptions
                // contains it; the default options do), or to a decisionConditions key; a "reject" vote on
                // its own never ends the round. "recall_to_meeting" is NOT required: it can only fire when
                // a pending MeetingItem exists, so a missing edge is a lint warning in the builder, not an error.
                outcomes.Add(props.TryGetValue("majority", out var majority)
                    ? ObjectString(majority, "targetVote") ?? "approve"
                    : "approve");
                // Same resolution as the runtime (GetProperty<List<string>>(... default approve/reject/route_back)
                // and a case-insensitive vote check). Missing, null or empty = the default list, which has it.
                var voteOptions = PropertyStrings(props, "voteOptions").ToList();
                if (voteOptions.Count == 0 || voteOptions.Contains("route_back", StringComparer.OrdinalIgnoreCase))
                    outcomes.Add("route_back");
                // voteMovements keys are votes (movement F/B per vote), not emitted decisions.
                outcomes.UnionWith(PropertyEntries(props, "decisionConditions").Select(c => c.Key));
                break;
            case ActivityTypes.RoutingActivity:
                outcomes.UnionWith(PropertyEntries(props, "routingConditions").Select(c => c.Key));
                if (PropertyString(props, "defaultDecision") is { } defaultDecision)
                    outcomes.Add(defaultDecision);
                break;
            case ActivityTypes.SwitchActivity:
                // "default" is only emitted when the expression result is non-numeric, so it is not
                // required here (production has no default edge); the FE lint reports it as a warning.
                outcomes.UnionWith(PropertyStrings(props, "cases"));
                break;
            case ActivityTypes.CompanySelectionActivity:
                outcomes.UnionWith(["company_selected", "no_match"]);
                break;
            case ActivityTypes.InternalFollowupSelectionActivity:
                outcomes.UnionWith(["staff_selected", "no_match"]);
                break;
        }

        outcomes.RemoveWhere(string.IsNullOrWhiteSpace);
        return outcomes;
    }

    /// <summary>
    /// Graph rules the per-activity checks cannot see: the engine starts a fork branch by following the
    /// outgoing transition whose <c>properties.branchId</c> equals the branch id, and a join finds its fork
    /// by <c>forkId</c> = the Fork activity's id.
    /// </summary>
    private static void ValidateForkJoin(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        var forkIds = schema.Activities.Where(a => a.Type == ActivityTypes.ForkActivity).Select(a => a.Id).ToHashSet();

        foreach (var fork in schema.Activities.Where(a => a.Type == ActivityTypes.ForkActivity))
        {
            var routed = schema.Transitions
                .Where(t => t.From == fork.Id)
                .Select(t => t.Properties.TryGetValue("branchId", out var b) ? ObjectToString(b) : null)
                .ToHashSet();

            // Missing/duplicate branch ids are ForkActivity.ValidateAsync's job; skip blanks here.
            foreach (var branchId in PropertyArray(fork.Properties, "branches")
                         .Select(b => ObjectString(b, "id")).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct())
                if (!routed.Contains(branchId))
                    errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ForkBranchWithoutTransition,
                        $"Fork '{fork.Id}' branch '{branchId}' has no outgoing transition with properties.branchId = '{branchId}'",
                        fork.Id));
        }

        // A Fork nobody joins starts parallel branches that never come back together.
        var joinedForkIds = schema.Activities.Where(a => a.Type == ActivityTypes.JoinActivity)
            .Select(j => PropertyString(j.Properties, "forkId")).ToHashSet();
        foreach (var fork in schema.Activities.Where(a => a.Type == ActivityTypes.ForkActivity && !joinedForkIds.Contains(a.Id)))
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ForkWithoutJoin,
                $"Fork '{fork.Id}' has no Join: add a Join activity whose forkId is '{fork.Id}'", fork.Id));

        // The engine finds a Fork's Join by forkId; with two it would pick one and strand the other.
        foreach (var group in schema.Activities.Where(a => a.Type == ActivityTypes.JoinActivity)
                     .GroupBy(j => PropertyString(j.Properties, "forkId"))
                     .Where(g => !string.IsNullOrWhiteSpace(g.Key) && g.Count() > 1))
            foreach (var extra in group.Skip(1))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.DuplicateJoinForFork,
                    $"Join '{extra.Id}' has the same forkId '{group.Key}' as join '{group.First().Id}'; a Fork has exactly one Join",
                    extra.Id));

        foreach (var join in schema.Activities.Where(a => a.Type == ActivityTypes.JoinActivity))
        {
            // Releasing a join early ("any"/"first"/"majority") would orphan the human tasks still open in the
            // other branches, and nothing cancels them yet.
            var joinType = PropertyString(join.Properties, "joinType");
            if (!string.IsNullOrWhiteSpace(joinType) && joinType != "all")
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.JoinTypeNotSupported,
                    $"Join '{join.Id}' joinType '{joinType}' is not supported: only 'all' is supported", join.Id));

            var forkId = PropertyString(join.Properties, "forkId");
            // Empty forkId is JoinActivity.ValidateAsync's job.
            if (!string.IsNullOrWhiteSpace(forkId) && !forkIds.Contains(forkId))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.JoinWithoutFork,
                    $"Join '{join.Id}' forkId '{forkId}' is not the id of a Fork activity", join.Id));
        }
    }

    /// <summary>
    /// <c>properties.activityName</c> is identity (see ActivityNameLock) and the runtime takes it literally: present
    /// but null (the runtime throws on it), empty or not a string would name tasks "" or "123". Only a MISSING key is
    /// fine (the activity id is used).
    /// </summary>
    private static void ValidateActivityNames(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        foreach (var activity in schema.Activities.Where(global::Workflow.Workflow.Versioning.ActivityNameLock.HasInvalidActivityName))
            errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ActivityNameInvalid,
                $"Activity '{activity.Id}': activityName must be a non-empty string (or left out to use the activity id)",
                activity.Id));

        // Two activities with the same effective name make task lookups by (correlation, task name) ambiguous.
        foreach (var group in schema.Activities
                     .Where(a => !global::Workflow.Workflow.Versioning.ActivityNameLock.HasInvalidActivityName(a))
                     // SQL Server compares names case-insensitively and pads with ASCII spaces only; so do we.
                     .GroupBy(a => global::Workflow.Workflow.Versioning.ActivityNameLock.EffectiveName(a).TrimEnd(' '), StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1))
            foreach (var activity in group.Skip(1))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.DuplicateActivityName,
                    $"Activity '{activity.Id}' has the same activityName '{group.Key}' as '{group.First().Id}'; names must be unique within a workflow",
                    activity.Id));
    }

    // Activity types that must not run inside a Fork branch. Approval and FanOut create their tasks through handlers that
    // archive EVERY pending task of the instance (they would wipe the sibling branch's task); Meeting and the selection
    // activities keep instance-wide state (meeting item, assigned company/staff variables) that parallel branches would share.
    private static readonly HashSet<string> NotAllowedInForkBranch =
    [
        ActivityTypes.ApprovalActivity, ActivityTypes.FanOutTaskActivity, ActivityTypes.MeetingActivity,
        ActivityTypes.CompanySelectionActivity, ActivityTypes.InternalFollowupSelectionActivity,
        ActivityTypes.ForkActivity // nested forks are not supported at runtime; so the first Join reached is always this fork's own
    ];

    private static void ValidateForkBranchActivities(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        var byId = schema.Activities.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        var start = schema.FindStartActivity();
        var reported = new HashSet<string>();

        foreach (var fork in schema.Activities.Where(a => a.Type == ActivityTypes.ForkActivity))
        {
            // preFork: everything reachable from Start without passing through this Fork (any transition type). A
            // route-back from inside a branch to one of these is legitimate; the walk must not follow it.
            var preFork = new HashSet<string>();
            if (start is not null && start.Id != fork.Id)
            {
                var pre = new Queue<string>([start.Id]);
                while (pre.Count > 0)
                {
                    var id = pre.Dequeue();
                    if (id == fork.Id || !preFork.Add(id)) continue;
                    foreach (var t in schema.Transitions.Where(t => t.From == id)) pre.Enqueue(t.To);
                }
            }

            // Seeds: every transition out of the fork carrying a branchId, of any type (exactly how the engine routes
            // branches). Walk: every outgoing transition of any type (a conservative superset), never entering preFork
            // or the fork itself, stopping at a Join.
            var queue = new Queue<string>(schema.Transitions
                .Where(t => t.From == fork.Id && t.Properties.ContainsKey("branchId"))
                .Select(t => t.To));
            var seen = new HashSet<string>();

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (id == fork.Id || preFork.Contains(id) || !seen.Add(id) || !byId.TryGetValue(id, out var activity))
                    continue;

                if (activity.Type == ActivityTypes.JoinActivity)
                {
                    var joinForkId = PropertyString(activity.Properties, "forkId");
                    // A blank forkId is JoinActivity.ValidateAsync's to report.
                    if (!string.IsNullOrWhiteSpace(joinForkId) && joinForkId != fork.Id && reported.Add("join:" + activity.Id))
                        errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ForkBranchJoinMismatch,
                            $"A branch of fork '{fork.Id}' reaches join '{activity.Id}', which belongs to fork '{joinForkId}'; a branch must end at its own fork's join",
                            activity.Id));
                    continue;
                }

                if (NotAllowedInForkBranch.Contains(activity.Type) && reported.Add(activity.Id))
                    errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ForkBranchActivityNotSupported,
                        $"Activity '{activity.Id}' ({activity.Type}) cannot run inside a branch of Fork '{fork.Id}' (before its Join); only task and non-human activities are supported there",
                        activity.Id));

                // The runtime drops a branch that ends on an activity with no way out without recording a result,
                // so the Join would wait for it forever: every path in a branch must reach the Join.
                if (!schema.Transitions.Any(t => t.From == id && t.IsFollowed()) && reported.Add("dead:" + activity.Id))
                    errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ForkBranchNeverJoins,
                        $"Activity '{activity.Id}' ends a branch of Fork '{fork.Id}' without reaching its Join; every path in a branch must lead to the Join, or the Join waits forever",
                        activity.Id));

                foreach (var t in schema.Transitions.Where(t => t.From == id))
                    queue.Enqueue(t.To);
            }
        }
    }

    private static void ValidateConditionExpressions(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        foreach (var t in schema.Transitions.Where(t =>
                     t.Type == TransitionType.Conditional && !string.IsNullOrWhiteSpace(t.Condition)))
        {
            if (!ValidationExpressionEvaluator.ValidateExpression(t.Condition!, out var error))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.InvalidCondition,
                    $"Transition '{t.Id}' has an invalid condition: {error}", t.From, t.Id));
        }
    }

    // `<normalizedActivityId>_decisionTaken` (Task, Fan-out) / `_decision` (Approval): the only decision variables the
    // engine ever writes. A prefix that is no activity's normalized id never exists, so the condition fails at runtime.
    private static readonly System.Text.RegularExpressions.Regex QuotedLiteral = new(@"'[^']*'|""[^""]*""",
        System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly System.Text.RegularExpressions.Regex ActivityDecisionVariable = new(
        @"\b([A-Za-z0-9_]+?)_(decisionTaken|decision)\b",
        System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static void ValidateDecisionVariables(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        // Same normalization as WorkflowActivityBase.NormalizeActivityId.
        var known = schema.Activities.Select(a => a.Id.Replace("-", "_")).ToHashSet(StringComparer.Ordinal);

        void Check(string? expression, string location, string? activityId, string? transitionId,
            ActivityDefinition? owner = null)
        {
            if (string.IsNullOrWhiteSpace(expression)) return;
            var code = QuotedLiteral.Replace(expression, " ");
            foreach (var variable in ActivityDecisionVariable.Matches(code)
                         .Select(m => (Name: m.Value, Prefix: m.Groups[1].Value)).Distinct())
            {
                if (known.Contains(variable.Prefix)) continue;
                var hint = owner is null ? "" : owner.Type switch
                {
                    ActivityTypes.TaskActivity or ActivityTypes.FanOutTaskActivity =>
                        $"; did you mean `{owner.Id.Replace("-", "_")}_decisionTaken`?",
                    ActivityTypes.ApprovalActivity => $"; did you mean `{owner.Id.Replace("-", "_")}_decision`?",
                    _ => ""
                };
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.UnknownDecisionVariable,
                    $"{location} uses unknown decision variable '{variable.Name}': no activity has the normalized id '{variable.Prefix}'{hint}",
                    activityId, transitionId));
            }
        }

        foreach (var t in schema.Transitions)
            Check(t.Condition, $"Transition '{t.Id}' condition", t.From, t.Id);

        foreach (var activity in schema.Activities)
        {
            foreach (var (key, expression) in PropertyEntries(activity.Properties, "decisionConditions"))
                Check(expression, $"Activity '{activity.Id}' decisionConditions['{key}']", activity.Id, null, activity);
            foreach (var (key, expression) in PropertyEntries(activity.Properties, "routingConditions"))
                Check(expression, $"Activity '{activity.Id}' routingConditions['{key}']", activity.Id, null, activity);
        }
    }

    // SwitchActivity treats a case as a comparison only when it starts with >=, <=, !=, ==, > or <; anything else is
    // compared as plain text, so "= 100" / "=> 5" / "=< 5" can never match.
    private static void ValidateSwitchCaseOperators(WorkflowSchema schema, List<WorkflowValidationError> errors)
    {
        foreach (var activity in schema.Activities.Where(a => a.Type == ActivityTypes.SwitchActivity))
            foreach (var raw in PropertyStrings(activity.Properties, "cases"))
            {
                var c = raw.TrimStart();
                var fix = c.StartsWith("=>", StringComparison.Ordinal) ? ">="
                    : c.StartsWith("=<", StringComparison.Ordinal) ? "<="
                    : c.StartsWith('=') && !c.StartsWith("==", StringComparison.Ordinal) ? "=="
                    : null;
                if (fix is null) continue;
                var wrong = fix == "==" ? "=" : fix == ">=" ? "=>" : "=<";
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.InvalidSwitchCaseOperator,
                    $"Switch '{activity.Id}' case '{raw}' starts with '{wrong}', which is not a comparison operator, so it is compared as text and never matches; did you mean '{fix}'?",
                    activity.Id));
            }
    }

    private async Task ValidateActivitiesAsync(WorkflowSchema schema, List<WorkflowValidationError> errors,
        CancellationToken cancellationToken)
    {
        if (schema.Activities.Count == 0) return;

        var dummyWorkflowInstance = WorkflowInstance.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "ValidationInstance",
            null,
            "System",
            schema.Variables);
        var context = new WorkflowExecutionContext(schema, dummyWorkflowInstance);

        foreach (var activity in schema.Activities)
        {
            IWorkflowActivity workflowActivity;
            try
            {
                workflowActivity = _activityFactory.CreateActivity(activity.Type);
            }
            catch (Exception)
            {
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.UnknownActivityType,
                    $"Activity '{activity.Id}' has unknown type '{activity.Type}'", activity.Id));
                continue;
            }

            try
            {
                var result = await workflowActivity.ValidateAsync(context.CreateActivityContext(activity),
                    cancellationToken);
                if (!result.IsValid)
                    errors.AddRange(result.Errors.Select(m =>
                        new WorkflowValidationError(WorkflowValidationCodes.ActivityInvalid,
                            $"Activity '{activity.Id}': {m}", activity.Id)));
            }
            catch (Exception ex)
            {
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ActivityInvalid,
                    $"Activity '{activity.Id}': {ex.Message}", activity.Id));
            }
        }
    }

    // Stateless parser used only to prove a condition compiles; the runtime FlowControlManager has its own.
    private static readonly ExpressionEvaluator ValidationExpressionEvaluator = new();

    // --- tolerant property readers: values are JsonElement when the schema came over the wire or from
    // the database, and plain CLR collections when built in code (tests, seeders). ---

    private static IEnumerable<KeyValuePair<string, string?>> PropertyEntries(
        Dictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var raw) || raw is null) yield break;
        switch (raw)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } je:
                foreach (var p in je.EnumerateObject())
                    yield return new(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString());
                break;
            case IDictionary<string, string> d:
                foreach (var kv in d) yield return new(kv.Key, kv.Value);
                break;
            case IDictionary<string, object> d:
                foreach (var kv in d) yield return new(kv.Key, kv.Value?.ToString());
                break;
        }
    }

    private static IEnumerable<string> PropertyStrings(Dictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var raw) || raw is null) yield break;
        switch (raw)
        {
            case JsonElement { ValueKind: JsonValueKind.Array } je:
                foreach (var e in je.EnumerateArray())
                    if ((e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString()) is { } s)
                        yield return s;
                break;
            case string s:
                yield return s;
                break;
            case IEnumerable<object> list:
                foreach (var o in list)
                    if (o?.ToString() is { } s) yield return s;
                break;
        }
    }

    private static IEnumerable<object> PropertyArray(Dictionary<string, object> props, string key)
    {
        if (!props.TryGetValue(key, out var raw) || raw is null) yield break;
        switch (raw)
        {
            case JsonElement { ValueKind: JsonValueKind.Array } je:
                foreach (var e in je.EnumerateArray()) yield return e;
                break;
            case string:
                break;
            case IEnumerable<object> list:
                foreach (var o in list) if (o is not null) yield return o;
                break;
        }
    }

    private static string? PropertyString(Dictionary<string, object> props, string key) =>
        props.TryGetValue(key, out var raw) ? ObjectToString(raw) : null;

    private static string? ObjectString(object item, string key) => item switch
    {
        JsonElement { ValueKind: JsonValueKind.Object } je when je.TryGetProperty(key, out var v) => ObjectToString(v),
        IDictionary<string, object> d when d.TryGetValue(key, out var v) => ObjectToString(v),
        IDictionary<string, string> d when d.TryGetValue(key, out var v) => v,
        _ => null
    };

    private static string? ObjectToString(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement je => je.ToString(),
        _ => value.ToString()
    };

    private static string DescribeDecision(ActivityResult activityResult, WorkflowInstance instance,
        IReadOnlyDictionary<string, object>? resumeInput = null)
    {
        // What the user submitted beats what the activity derived from it (TaskActivity emits 'unknown'
        // when its decisionConditions match nothing).
        if (resumeInput is not null && resumeInput.TryGetValue("decisionTaken", out var taken) &&
            ObjectToString(taken) is { Length: > 0 } submitted)
            return submitted;
        foreach (var key in new[] { "decision", "case", "result" })
            if (activityResult.OutputData.TryGetValue(key, out var v) && ObjectToString(v) is { } s)
                return s;
        return instance.Variables.TryGetValue("decision", out var d) && ObjectToString(d) is { } ds ? ds : "(none)";
    }
}