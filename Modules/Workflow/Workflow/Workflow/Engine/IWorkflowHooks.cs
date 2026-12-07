using Workflow.Workflow.Engine.Core;
using Workflow.Workflow.Models;
using Workflow.Workflow.Schema;

namespace Workflow.Workflow.Engine;

/// <summary>What a <see cref="IResumeInputHook"/> sees about the activity being resumed.</summary>
public record ResumeContext(
    WorkflowSchema Schema,
    WorkflowInstance Instance,
    ActivityDefinition CurrentActivity,
    string? CompletedBy);

/// <summary>
/// Runs on every resume, before the activity sees its input: validates, strips or adds to it, and may
/// record workflow variables. Hooks run in registration order, each on the previous one's result; a hook
/// that changes nothing returns the same instance, and none may mutate the dictionary it is given (a
/// retry re-runs them on the same original; the engine's own completedBy injection predates this rule
/// and is idempotent). A <see cref="Shared.Exceptions.BadRequestException"/> it
/// throws reaches the caller as a 400 instead of failing the workflow. What the last hook returns is the
/// input the activity and the completion event (<see cref="WorkflowExecutionResult.StagedInput"/>) see.
/// </summary>
public interface IResumeInputHook
{
    Task<Dictionary<string, object>> BeforeActivityAsync(
        ResumeContext context, Dictionary<string, object> input, CancellationToken cancellationToken);
}

/// <summary>
/// Runs after the flow rules picked the next activity: returns it unchanged or a different one the
/// schema allows. Redirectors run in registration order, each on the previous one's result.
/// </summary>
public interface INextActivityRedirector
{
    Task<ActivityDefinition> RedirectAsync(
        WorkflowExecutionContext context, string currentActivityId, ActivityDefinition next,
        CancellationToken cancellationToken);
}
