namespace Workflow.Workflow.Schema;

public class WorkflowSchema
{
    public string Id { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string Description { get; set; } = default!;
    public string Category { get; set; } = default!;
    public List<ActivityDefinition> Activities { get; set; } = new();
    public List<TransitionDefinition> Transitions { get; set; } = new();
    public Dictionary<string, object> Variables { get; set; } = new();
    public WorkflowMetadata Metadata { get; set; } = new();
}

public class ActivityDefinition
{
    public string Id { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string Type { get; set; } = default!;
    public string Description { get; set; } = default!;
    public Dictionary<string, object> Properties { get; set; } = new();
    public ActivityPosition Position { get; set; } = new();
    public List<string> RequiredRoles { get; set; } = new();
    public TimeSpan? TimeoutDuration { get; set; }
    public bool IsStartActivity { get; set; }
    public bool IsEndActivity { get; set; }
}

public class TransitionDefinition
{
    public string Id { get; set; } = default!;
    public string From { get; set; } = default!;
    public string To { get; set; } = default!;
    public string? Condition { get; set; }
    public Dictionary<string, object> Properties { get; set; } = new();
    public TransitionType Type { get; set; } = TransitionType.Normal;
}

public class ActivityPosition
{
    public double X { get; set; }
    public double Y { get; set; }
}

public class WorkflowMetadata
{
    public string Author { get; set; } = default!;
    public DateTime CreatedDate { get; set; }
    public string Version { get; set; } = "1.0";
    public List<string> Tags { get; set; } = new();
    public Dictionary<string, object> CustomProperties { get; set; } = new();
}

public enum TransitionType
{
    Normal,
    Conditional,
    Exception,
    Timeout
}

public static class WorkflowSchemaExtensions
{
    /// <summary>
    /// FlowControlManager only ever follows Normal and Conditional edges; Exception/Timeout edges are never
    /// taken, so they must not count as "a way out" (unmatched-decision 409, dead end, reachability, impact).
    /// </summary>
    public static bool IsFollowed(this TransitionDefinition t) => t.Type is TransitionType.Normal or TransitionType.Conditional;

    /// <summary>
    /// The single rule for "where does this workflow start", shared by the engine
    /// (<c>FlowControlManager.GetStartActivity</c>), the validator and instance migration:
    /// the activity flagged <c>isStartActivity</c>; otherwise the one activity of type StartActivity;
    /// otherwise null (no start, or an ambiguous pair of typed starts).
    /// </summary>
    public static ActivityDefinition? FindStartActivity(this WorkflowSchema schema)
    {
        var flagged = schema.Activities.FirstOrDefault(a => a.IsStartActivity);
        if (flagged is not null) return flagged;

        var typed = schema.Activities.Where(a => a.Type == ActivityTypes.StartActivity).ToList();
        return typed.Count == 1 ? typed[0] : null;
    }
}

public static class ActivityTypes
{
    public const string TaskActivity = "TaskActivity";
    public const string IfElseActivity = "IfElseActivity";
    public const string SwitchActivity = "SwitchActivity";
    public const string StartActivity = "StartActivity";
    public const string EndActivity = "EndActivity";
    public const string ForkActivity = "ForkActivity";
    public const string JoinActivity = "JoinActivity";
    public const string RoutingActivity = "RoutingActivity";
    public const string CompanySelectionActivity = "CompanySelectionActivity";
    public const string InternalFollowupSelectionActivity = "InternalFollowupSelectionActivity";
    public const string ApprovalActivity = "ApprovalActivity";
    public const string MeetingActivity = "MeetingActivity";
    public const string AwaitSignalActivity = "AwaitSignalActivity";
    public const string FanOutTaskActivity = "FanOutTaskActivity";
}

public static class AppraisalActivityTypes
{
    public const string RequestSubmission = "RequestSubmission";
    public const string AdminReview = "AdminReview";
    public const string StaffAssignment = "StaffAssignment";
    public const string AppraisalWork = "AppraisalWork";
    public const string CheckerReview = "CheckerReview";
    public const string VerifierReview = "VerifierReview";
    public const string CommitteeReview = "CommitteeReview";
}

public class ActivityTypeDefinition
{
    public string Type { get; init; } = default!;
    public string Name { get; init; } = default!;
    public string Description { get; init; } = default!;
    public string Category { get; init; } = default!;
    public List<ActivityPropertyDefinition> Properties { get; init; } = new();
    public string Icon { get; init; } = default!;
    public string Color { get; init; } = "#3b82f6";
}

public class ActivityPropertyDefinition
{
    public string Name { get; init; } = default!;
    public string DisplayName { get; init; } = default!;
    public string Type { get; init; } = default!; // string, number, boolean, array, object
    public bool Required { get; init; }
    public string? DefaultValue { get; init; }
    public string? Description { get; init; }
    public List<string>? Options { get; init; } // For select/enum types
}