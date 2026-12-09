using Workflow.Meetings.Activities;
using Workflow.Workflow.Activities.AppraisalActivities;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Schema;

namespace Workflow.Workflow.Activities.Factories;

public class WorkflowActivityFactory : IWorkflowActivityFactory
{
    private readonly IServiceProvider _serviceProvider;
    private readonly Dictionary<string, Type> _activityTypes;
    private readonly Dictionary<string, ActivityTypeDefinition> _activityDefinitions;

    public WorkflowActivityFactory(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _activityTypes = new Dictionary<string, Type>();
        _activityDefinitions = new Dictionary<string, ActivityTypeDefinition>();

        RegisterActivities();
        RegisterActivityDefinitions();
    }

    public IWorkflowActivity CreateActivity(string activityType)
    {
        if (!_activityTypes.TryGetValue(activityType, out var type))
            throw new ArgumentException($"Unknown activity type: {activityType}");

        // Prefer explicit DI registration when present (scoped lifetime, etc.)
        var serviceInstance = _serviceProvider.GetService(type) as IWorkflowActivity;
        if (serviceInstance != null) return serviceInstance;

        // Otherwise construct via ActivatorUtilities so constructor dependencies
        // (e.g. ILogger<T>) are resolved from DI without requiring the activity
        // type itself to be registered.
        try
        {
            return (IWorkflowActivity)ActivatorUtilities.CreateInstance(_serviceProvider, type);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to create instance of activity type '{activityType}'. Ensure the type's constructor dependencies are resolvable from DI, or register the type explicitly.",
                ex);
        }
    }

    public IEnumerable<string> GetAvailableActivityTypes()
    {
        return _activityTypes.Keys;
    }

    public ActivityTypeDefinition GetActivityTypeDefinition(string activityType)
    {
        if (!_activityDefinitions.TryGetValue(activityType, out var definition))
            throw new ArgumentException($"Unknown activity type: {activityType}");

        return definition;
    }

    private void RegisterActivities()
    {
        // Core activities
        _activityTypes[ActivityTypes.TaskActivity] = typeof(TaskActivity);
        _activityTypes[ActivityTypes.IfElseActivity] = typeof(IfElseActivity);
        _activityTypes[ActivityTypes.SwitchActivity] = typeof(SwitchActivity);
        _activityTypes[ActivityTypes.StartActivity] = typeof(StartActivity);
        _activityTypes[ActivityTypes.EndActivity] = typeof(EndActivity);
        _activityTypes[ActivityTypes.ForkActivity] = typeof(ForkActivity);
        _activityTypes[ActivityTypes.JoinActivity] = typeof(JoinActivity);

        // Routing activities
        _activityTypes[ActivityTypes.RoutingActivity] = typeof(RoutingActivity);
        _activityTypes[ActivityTypes.CompanySelectionActivity] = typeof(CompanySelectionActivity);
        _activityTypes[ActivityTypes.InternalFollowupSelectionActivity] = typeof(InternalFollowupSelectionActivity);

        // Approval activity
        _activityTypes[ActivityTypes.ApprovalActivity] = typeof(ApprovalActivity);

        // Meeting activity
        _activityTypes[ActivityTypes.MeetingActivity] = typeof(MeetingActivity);

        // Signal activities
        _activityTypes[ActivityTypes.AwaitSignalActivity] = typeof(AwaitSignalActivity);

        // Fan-out task activity (quotation submissions)
        _activityTypes[ActivityTypes.FanOutTaskActivity] = typeof(FanOutTaskActivity);

        // Appraisal-specific activities
        _activityTypes[AppraisalActivityTypes.RequestSubmission] = typeof(RequestSubmissionActivity);
        _activityTypes[AppraisalActivityTypes.AdminReview] = typeof(AdminReviewActivity);
    }

    private void RegisterActivityDefinitions()
    {
        // Start Activity Definition
        _activityDefinitions[ActivityTypes.StartActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.StartActivity,
            Name = "Start Activity",
            Description = "Initial activity to start the workflow",
            Category = "Control Flow",
            Icon = "play-circle",
            Color = "#34d399",
            Properties = new List<ActivityPropertyDefinition>()
        };

        // End Activity Definition
        _activityDefinitions[ActivityTypes.EndActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.EndActivity,
            Name = "End Activity",
            Description = "Final activity to end the workflow",
            Category = "Control Flow",
            Icon = "stop-circle",
            Color = "#ef4444",
            Properties = new List<ActivityPropertyDefinition>()
        };

        // Task Activity Definition — every key here is read by the runtime (TaskActivity, the assignment
        // pipeline, the followup/quotation steps). Keep it in sync with WorkflowActivityCatalogTests.
        _activityDefinitions[ActivityTypes.TaskActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.TaskActivity,
            Name = "Task Activity",
            Description = "Assigns a task to a user or role for completion using various strategies",
            Category = "Tasks",
            Icon = "user-circle",
            Color = "#10b981",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "activityName", DisplayName = "Activity Name", Type = "string", Required = false,
                    Description = "Task name shown in the task list; defaults to the activity id"
                },
                new()
                {
                    Name = "assigneeGroup", DisplayName = "Assignee Group", Type = "string", Required = true,
                    Description = "Group/role the task is assigned to (legacy alias: assigneeRole)"
                },
                new()
                {
                    Name = "taskType", DisplayName = "Task Type", Type = "string", Required = false,
                    DefaultValue = "human", Description = "human = waits for a person; system = completes immediately",
                    Options = new List<string> { "human", "system" }
                },
                new()
                {
                    Name = "assignmentStrategies", DisplayName = "Assignment Strategies", Type = "array", Required = false,
                    Description = "Ordered strategy names tried for every visit (e.g. [\"RoundRobin\", \"Manual\"])"
                },
                new()
                {
                    Name = "initialAssignmentStrategies", DisplayName = "Initial Assignment Strategies", Type = "array",
                    Required = false, Description = "Strategies for the first (forward) visit; overrides assignmentStrategies"
                },
                new()
                {
                    Name = "revisitAssignmentStrategies", DisplayName = "Revisit Assignment Strategies", Type = "array",
                    Required = false, Description = "Strategies for a route-back visit; overrides assignmentStrategies"
                },
                new()
                {
                    Name = "assignmentRules", DisplayName = "Assignment Rules", Type = "object", Required = false,
                    Description = "{ teamConstrained, excludeAssigneesFrom, ... } consumed by the assignment pipeline"
                },
                new()
                {
                    Name = "assignee", DisplayName = "Fixed Assignee", Type = "string", Required = false,
                    Description = "Literal user code to assign to (bypasses the strategies)"
                },
                new()
                {
                    Name = "assigneeVariable", DisplayName = "Assignee Variable", Type = "string", Required = false,
                    Description = "Workflow variable holding the user to assign to (VariableAssignee strategy)"
                },
                new()
                {
                    Name = "assignedTypeVariable", DisplayName = "Assigned Type Variable", Type = "string", Required = false,
                    Description = "Workflow variable holding the assigned type (1 = user, 2 = group) for the variable assignee"
                },
                new()
                {
                    Name = "teamIdVariable", DisplayName = "Team Id Variable", Type = "string", Required = false,
                    Description = "Workflow variable holding the team id used for team-constrained assignment"
                },
                new()
                {
                    Name = "sameAssigneeAsActivity", DisplayName = "Same Assignee As Activity", Type = "string",
                    Required = false, Description = "Id of an earlier activity whose completer gets this task"
                },
                new()
                {
                    Name = "customAssignmentService", DisplayName = "Custom Assignment Service", Type = "string",
                    Required = false, Description = "Service key for a custom assignment implementation"
                },
                new()
                {
                    Name = "actions", DisplayName = "Actions", Type = "array", Required = false,
                    Description = "Buttons offered to the user: [{ value, label, movement: F|B }]"
                },
                new()
                {
                    Name = "decisionConditions", DisplayName = "Decision Conditions", Type = "object", Required = false,
                    Description = "Map of decision name to expression evaluated after completion for output routing"
                },
                new()
                {
                    Name = "inputMappings", DisplayName = "Input Variable Mappings", Type = "object", Required = false,
                    Description =
                        "Map input field names to workflow variable names (e.g. {\"propertyValue\": \"estimatedValue\", \"decision\": \"{activityId}_actionTaken\"})"
                },
                new()
                {
                    Name = "outputMappings", DisplayName = "Output Variable Mappings", Type = "object",
                    Required = false,
                    Description =
                        "Map activity outputs to workflow variables (e.g. {\"calculatedValue\": \"finalPropertyValue\"})"
                },
                new()
                {
                    Name = "timeoutDuration", DisplayName = "Timeout Duration", Type = "string", Required = false,
                    Description = "ISO 8601 duration for the task timeout (e.g. PT72H)"
                },
                new()
                {
                    Name = "canRaiseFollowup", DisplayName = "Can Raise Document Followup", Type = "boolean",
                    DefaultValue = "false", Description = "Whether the holder may raise a document followup from this task"
                },
                new()
                {
                    Name = "canRaiseQuotation", DisplayName = "Can Raise Quotation", Type = "boolean",
                    DefaultValue = "false", Description = "Whether the holder may raise a quotation request from this task"
                }
            }
        };


        // IfElse Activity Definition
        _activityDefinitions[ActivityTypes.IfElseActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.IfElseActivity,
            Name = "If-Else Decision",
            Description =
                "Binary conditional routing based on boolean expression evaluation. Outputs result: true/false for transition-based routing.",
            Category = "Flow Control",
            Icon = "git-branch",
            Color = "#fb923c",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "condition", DisplayName = "Condition", Type = "string", Required = true,
                    Description =
                        "Boolean expression to evaluate (e.g., 'amount > 50000 && status == \"approved\"'). Use transitions with conditions like 'result == true' to route."
                }
            }
        };

        // Switch Activity Definition
        _activityDefinitions[ActivityTypes.SwitchActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.SwitchActivity,
            Name = "Switch Decision",
            Description =
                "Multi-branch conditional routing with support for comparisons and value matching. Outputs case: matched_condition for transition-based routing.",
            Category = "Flow Control",
            Icon = "share-2",
            Color = "#a855f7",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "expression", DisplayName = "Expression", Type = "string", Required = true,
                    Description = "Expression to evaluate for switch routing (e.g., 'amount', 'status', 'category')"
                },
                new()
                {
                    Name = "cases", DisplayName = "Cases", Type = "array", Required = true,
                    Description =
                        "Array of case conditions to match (e.g., ['< 10000', '>= 50000', 'approved']). Use transitions with conditions like 'case == \"< 10000\"' to route."
                }
            }
        };

        // Routing Activity Definition
        _activityDefinitions[ActivityTypes.RoutingActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.RoutingActivity,
            Name = "Routing Activity",
            Description =
                "Automatic routing based on configurable conditions. Can auto-assign to external companies via round-robin.",
            Category = "Flow Control",
            Icon = "arrow-path",
            Color = "#f59e0b",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "routingConditions", DisplayName = "Routing Conditions", Type = "object", Required = false,
                    Description =
                        "Map of decision names to condition expressions (e.g., {\"admin_review\": \"amount > 50000\"})"
                },
                new()
                {
                    Name = "defaultDecision", DisplayName = "Default Decision", Type = "string", Required = false,
                    DefaultValue = "admin_review",
                    Description =
                        "Decision to use when no routing conditions match (e.g., 'admin_review', 'auto_assign_external')"
                }
            }
        };

        // Company Selection Activity Definition
        _activityDefinitions[ActivityTypes.CompanySelectionActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.CompanySelectionActivity,
            Name = "Company Selection Activity",
            Description =
                "Selects external company via round-robin or manual assignment, filtered by loan type.",
            Category = "Flow Control",
            Icon = "building-office",
            Color = "#0ea5e9",
            Properties = new List<ActivityPropertyDefinition>()
        };

        // Internal Followup Selection Activity Definition
        _activityDefinitions[ActivityTypes.InternalFollowupSelectionActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.InternalFollowupSelectionActivity,
            Name = "Internal Followup Selection Activity",
            Description =
                "Selects internal followup staff: the person who completed the source activity if one is configured, " +
                "else the admin-selected staff, else round-robin.",
            Category = "Flow Control",
            Icon = "user-group",
            Color = "#14b8a6",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "sameAssigneeAsActivity", DisplayName = "Same Assignee As Activity", Type = "string",
                    Required = false,
                    Description = "Id of an earlier task activity whose completer becomes the followup staff"
                }
            }
        };

        // Approval Activity Definition
        _activityDefinitions[ActivityTypes.ApprovalActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.ApprovalActivity,
            Name = "Approval Activity",
            Description = "Multi-member committee approval with quorum and majority voting",
            Category = "Approval",
            Icon = "check-badge",
            Color = "#7c3aed",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "activityName", DisplayName = "Activity Name", Type = "string", Required = false,
                    Description = "Name of the approval activity"
                },
                new()
                {
                    Name = "memberSource", DisplayName = "Member Source", Type = "object", Required = true,
                    Description = "Configuration for member resolution (inline, committee, threshold)"
                },
                new()
                {
                    Name = "voteOptions", DisplayName = "Vote Options", Type = "array", Required = false,
                    Description = "Available vote options (default: approve, reject, route_back)"
                },
                new()
                {
                    Name = "quorum", DisplayName = "Quorum Config", Type = "object", Required = false,
                    Description = "Quorum configuration (for inline mode)"
                },
                new()
                {
                    Name = "majority", DisplayName = "Majority Config", Type = "object", Required = false,
                    Description = "Majority configuration (for inline mode); majority.targetVote is the vote whose majority completes the activity and becomes the decision"
                },
                new()
                {
                    Name = "voteMovements", DisplayName = "Vote Movements", Type = "object", Required = false,
                    Description = "Map of vote option to movement F|B (e.g. {\"route_back\": \"B\"})"
                },
                new()
                {
                    Name = "timeoutDuration", DisplayName = "Timeout Duration", Type = "string", Required = false,
                    Description = "ISO 8601 duration for task timeout (e.g., PT72H)"
                },
                new()
                {
                    Name = "decisionConditions", DisplayName = "Decision Conditions", Type = "object",
                    Required = false,
                    Description = "Map of decision names to condition expressions for output routing"
                }
            }
        };

        // Meeting Activity Definition
        _activityDefinitions[ActivityTypes.MeetingActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.MeetingActivity,
            Name = "Meeting Activity",
            Description = "Pauses workflow execution until a Meeting Secretary schedules and ends an approval meeting for this appraisal",
            Category = "Approval",
            Icon = "calendar-days",
            Color = "#0ea5e9",
            Properties = new List<ActivityPropertyDefinition>()
        };

        // Await Signal Activity Definition
        _activityDefinitions[ActivityTypes.AwaitSignalActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.AwaitSignalActivity,
            Name = "Await Signal Activity",
            Description = "Suspends workflow until a named signal arrives from an external event",
            Category = "Control Flow",
            Icon = "clock",
            Color = "#6366f1",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "signalName", DisplayName = "Signal Name", Type = "string", Required = true,
                    Description = "Logical name of the signal to wait for (e.g., 'AppraisalCreated')"
                },
                new()
                {
                    Name = "correlationKey", DisplayName = "Correlation Key", Type = "string", Required = true,
                    Description = "Name of the workflow variable whose value is used for signal correlation"
                },
                new()
                {
                    Name = "completionVariable", DisplayName = "Completion Variable", Type = "string",
                    Required = false,
                    Description = "If this workflow variable is already set, skip the suspend (early-exit guard)"
                }
            }
        };

        // Request Submission Activity Definition
        _activityDefinitions[AppraisalActivityTypes.RequestSubmission] = new ActivityTypeDefinition
        {
            Type = AppraisalActivityTypes.RequestSubmission,
            Name = "Request Submission",
            Description = "Initial appraisal request submission",
            Category = "Appraisal",
            Icon = "document-plus",
            Color = "#3b82f6",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "propertyType", DisplayName = "Property Type", Type = "string", Required = true,
                    Options = new List<string> { "Residential", "Commercial", "Industrial", "Land" }
                },
                new() { Name = "propertyAddress", DisplayName = "Property Address", Type = "string", Required = true },
                new() { Name = "estimatedValue", DisplayName = "Estimated Value", Type = "number", Required = true },
                new()
                {
                    Name = "purpose", DisplayName = "Appraisal Purpose", Type = "string", Required = true,
                    Options = new List<string> { "Mortgage", "Insurance", "Tax Assessment", "Sale" }
                },
                new() { Name = "requestorId", DisplayName = "Requestor ID", Type = "string", Required = false }
            }
        };

        // Admin Review Activity Definition
        _activityDefinitions[AppraisalActivityTypes.AdminReview] = new ActivityTypeDefinition
        {
            Type = AppraisalActivityTypes.AdminReview,
            Name = "Admin Review",
            Description = "Administrative review and approval",
            Category = "Appraisal",
            Icon = "shield-check",
            Color = "#8b5cf6",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "reviewDeadline", DisplayName = "Review Deadline", Type = "string", Required = false,
                    Description = "ISO date string for review deadline"
                },
                new()
                {
                    Name = "autoApprovalThreshold", DisplayName = "Auto Approval Threshold", Type = "number",
                    Required = false, Description = "Value below which requests are auto-approved"
                }
            }
        };

        // Fork Activity Definition
        _activityDefinitions[ActivityTypes.ForkActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.ForkActivity,
            Name = "Fork Activity",
            Description = "Splits workflow execution into multiple parallel branches",
            Category = "Control Flow",
            Icon = "git-branch",
            Color = "#8b5cf6",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "branches", DisplayName = "Branches", Type = "array", Required = true,
                    Description = "List of parallel branches to execute"
                },
                new()
                {
                    Name = "forkType", DisplayName = "Fork Type", Type = "string", Required = false,
                    DefaultValue = "all", Description = "Type of fork execution (all, any, conditional)",
                    Options = new List<string> { "all", "any", "conditional" }
                },
                new()
                {
                    Name = "maxConcurrency", DisplayName = "Max Concurrency", Type = "number", Required = false,
                    DefaultValue = "0", Description = "Maximum number of concurrent branches (0 = unlimited)"
                }
            }
        };

        // Join Activity Definition
        _activityDefinitions[ActivityTypes.JoinActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.JoinActivity,
            Name = "Join Activity",
            Description = "Synchronizes and merges multiple parallel workflow branches",
            Category = "Control Flow",
            Icon = "git-merge",
            Color = "#10b981",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "forkId", DisplayName = "Fork ID", Type = "string", Required = true,
                    Description = "ID of the fork activity to join"
                },
                new()
                {
                    Name = "joinType", DisplayName = "Join Type", Type = "string", Required = false,
                    DefaultValue = "all", Description = "Join synchronization strategy",
                    Options = new List<string> { "all", "any", "first", "majority" }
                },
                new()
                {
                    Name = "timeoutMinutes", DisplayName = "Timeout (minutes)", Type = "number", Required = false,
                    DefaultValue = "0", Description = "Timeout in minutes (0 = no timeout)"
                },
                new()
                {
                    Name = "mergeStrategy", DisplayName = "Merge Strategy", Type = "string", Required = false,
                    DefaultValue = "combine", Description = "How to merge branch outputs",
                    Options = new List<string> { "combine", "override", "first", "last" }
                },
                new()
                {
                    Name = "timeoutAction", DisplayName = "Timeout Action", Type = "string", Required = false,
                    DefaultValue = "fail", Description = "Action to take on timeout",
                    Options = new List<string> { "fail", "proceed" }
                }
            }
        };

        // FanOut Task Activity Definition
        _activityDefinitions[ActivityTypes.FanOutTaskActivity] = new ActivityTypeDefinition
        {
            Type = ActivityTypes.FanOutTaskActivity,
            Name = "Fan-Out Task Activity",
            Description = "Creates parallel tasks for multiple companies (e.g. quotation submissions). Resumes when all items reach a terminal stage.",
            Category = "Tasks",
            Icon = "arrows-pointing-out",
            Color = "#f97316",
            Properties = new List<ActivityPropertyDefinition>
            {
                new()
                {
                    Name = "fanOutVariable", DisplayName = "Fan-Out Variable", Type = "string", Required = true,
                    DefaultValue = "invitedCompanyIds",
                    Description = "Workflow variable holding the list of item keys (company ids) to fan out over"
                },
                new()
                {
                    Name = "activityName", DisplayName = "Activity Name", Type = "string", Required = false,
                    Description = "Task name shown in the task list; defaults to the activity id"
                },
                new()
                {
                    Name = "assigneeGroup", DisplayName = "Assignee Group", Type = "string", Required = false,
                    Description = "Legacy single-group mode only (no stages declared): the group every task goes to, default ExtAdmin. With stages, each stage must declare its own assigneeGroup"
                },
                new()
                {
                    Name = "stages", DisplayName = "Stages", Type = "array", Required = false,
                    Description = "Optional (omit for legacy single-group mode). Ordered stage definitions; each needs a name and an assigneeGroup: [{ name, assigneeGroup, assignmentRules, initialAssignmentStrategies, revisitAssignmentStrategies, actions: [{ value, label, to, complete }] }]"
                },
                new()
                {
                    Name = "initialStage", DisplayName = "Initial Stage", Type = "string", Required = false,
                    Description = "Name of the stage each item starts in; defaults to the first stage"
                },
                new()
                {
                    Name = "dueAtVariable", DisplayName = "Due-At Variable", Type = "string", Required = false,
                    Description = "Workflow variable holding the deadline applied to every fan-out task"
                },
                new()
                {
                    Name = "onTimeout", DisplayName = "On Timeout", Type = "object", Required = false,
                    Description = "{ complete: <outcome> } applied to items still open when the deadline passes"
                }
            }
        };
    }
}