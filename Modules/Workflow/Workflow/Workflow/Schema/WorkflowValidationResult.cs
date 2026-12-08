namespace Workflow.Workflow.Schema;

/// <summary>
/// One problem found while validating a <see cref="WorkflowSchema"/>. <see cref="Code"/> is stable and
/// machine-readable (see <see cref="WorkflowValidationCodes"/>); <see cref="Message"/> is for people.
/// <see cref="ActivityId"/> / <see cref="TransitionId"/> let the builder highlight the offending node or edge.
/// </summary>
public sealed record WorkflowValidationError(
    string Code,
    string Message,
    string? ActivityId = null,
    string? TransitionId = null);

/// <summary>
/// Collect-all validation outcome. Empty <see cref="Errors"/> means the schema is publishable.
/// </summary>
public sealed class WorkflowValidationResult
{
    public List<WorkflowValidationError> Errors { get; init; } = new();

    public bool IsValid => Errors.Count == 0;

    /// <summary>
    /// True when the schema cannot even be loaded back by the runtime (duplicate ids, bad id characters,
    /// size caps, no name, no activities). Drafts with only semantic errors are still worth saving;
    /// drafts with structural errors are not, because the read path would reject them.
    /// </summary>
    public bool HasStructuralErrors => Errors.Any(e => e.Code == WorkflowValidationCodes.Structure);

    public static WorkflowValidationResult Valid() => new();
}

public static class WorkflowValidationCodes
{
    public const string Structure = "Structure";
    public const string UnknownSourceActivity = "UnknownSourceActivity";
    public const string UnknownTargetActivity = "UnknownTargetActivity";
    public const string MissingCondition = "MissingCondition";
    public const string InvalidCondition = "InvalidCondition";
    public const string NoStartActivity = "NoStartActivity";
    public const string MultipleStartActivities = "MultipleStartActivities";
    public const string NoEndActivity = "NoEndActivity";
    public const string UnreachableActivity = "UnreachableActivity";
    public const string DeadEndActivity = "DeadEndActivity";
    public const string DecisionWithoutTransition = "DecisionWithoutTransition";
    public const string UnknownActivityType = "UnknownActivityType";
    public const string ActivityInvalid = "ActivityInvalid";
    public const string ValidationFailed = "ValidationFailed";
    public const string ActivityNameLocked = "ActivityNameLocked";
    public const string ActivityNameInvalid = "ActivityNameInvalid";
    public const string DuplicateActivityName = "DuplicateActivityName";
    public const string ForkBranchActivityNotSupported = "ForkBranchActivityNotSupported";
    public const string ForkBranchJoinMismatch = "ForkBranchJoinMismatch";
    public const string ForkBranchWithoutTransition = "ForkBranchWithoutTransition";
    public const string JoinWithoutFork = "JoinWithoutFork";
    public const string JoinTypeNotSupported = "JoinTypeNotSupported";
    public const string UnknownDecisionVariable = "UnknownDecisionVariable";
    public const string InvalidSwitchCaseOperator = "InvalidSwitchCaseOperator";
    public const string ForkBranchNeverJoins = "ForkBranchNeverJoins";
    public const string ForkWithoutJoin = "ForkWithoutJoin";
    public const string DuplicateJoinForFork = "DuplicateJoinForFork";
}
