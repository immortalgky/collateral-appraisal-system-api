using System.Text.Json;
using Auth.Contracts.Users;
using Dapper;
using Microsoft.Extensions.Logging;
using Shared.CQRS;
using Shared.Data;

namespace Workflow.Workflow.Features.GetAppraisalWorkflowProgress;

public class GetAppraisalWorkflowProgressQueryHandler(
    ISqlConnectionFactory connectionFactory,
    IUserLookupService userLookupService,
    ILogger<GetAppraisalWorkflowProgressQueryHandler> logger
) : IQueryHandler<GetAppraisalWorkflowProgressQuery, GetAppraisalWorkflowProgressResponse>
{
    // ── Static group map ──────────────────────────────────────────────────────
    private static readonly Dictionary<string, string> GroupMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["appraisal-initiation"] = "Initiation",
        ["appraisal-initiation-check"] = "Initiation",
        ["appraisal-assignment"] = "Assignment",
        ["int-pma-input"] = "Execution",
        ["ext-appraisal-assignment"] = "Execution",
        ["ext-appraisal-execution"] = "Execution",
        ["ext-appraisal-check"] = "Execution",
        ["ext-appraisal-verification"] = "Execution",
        ["int-appraisal-execution"] = "Execution",
        // Off-system external: the keyin IS the execution of the book, so it maps to Execution
        // rather than Staff — the case skips appraisal-book-verification.
        ["int-offline-book-keyin"] = "Execution",
        ["appraisal-book-verification"] = "Staff",
        ["int-appraisal-check"] = "Checker",
        ["int-appraisal-verification"] = "Verification",
        ["pending-meeting"] = "Approval",
        ["pending-approval"] = "Approval"
    };

    // ── Fallback phase sequences ──────────────────────────────────────────────
    private static readonly Dictionary<string, List<string>> FallbackGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["External"] = ["Initiation", "Assignment", "Execution", "Staff", "Checker", "Verification", "Approval"],
        ["Internal"] = ["Initiation", "Assignment", "Execution", "Checker", "Verification", "Approval"],
        ["Unknown"] = ["Initiation", "Assignment", "Approval"]
    };


    // ── SQL ───────────────────────────────────────────────────────────────────
    // Pre-query: resolve RequestId from AppraisalId.
    // WorkflowInstances, PendingTasks, and CompletedTasks all use requestId as CorrelationId
    // (set when the workflow is started for a request — NOT the appraisalId).
    private const string RequestIdSql = """
                                        SELECT RequestId FROM appraisal.Appraisals WHERE Id = @AppraisalId
                                        """;

    // Wave 1: instance + activity log + assignment type in one round trip.
    // @CorrelationId = requestId as string (WorkflowInstances stores it as nvarchar)
    // @RequestId     = requestId as Guid   (PendingTasks/CompletedTasks store it as uniqueidentifier)
    // @AppraisalId   = appraisalId as Guid (AppraisalAssignments is keyed by AppraisalId)
    private const string Wave1Sql = """
                                    SELECT wi.Id, wi.WorkflowDefinitionId, wi.WorkflowDefinitionVersionId, wi.Status, wi.CurrentActivityId, wi.Variables
                                    FROM workflow.WorkflowInstances wi
                                    WHERE wi.CorrelationId = @CorrelationId;

                                    -- Wrapped in a derived table because SQL Server only allows plain
                                    -- output-column references in a UNION's ORDER BY, not expressions.
                                    SELECT log.*, c.Name AS CompanyName, c.NameLocal AS CompanyNameLocal
                                    FROM (
                                        SELECT pt.Id AS RowId,
                                               pt.TaskName, pt.TaskDescription, pt.AssignedTo, pt.AssignedType,
                                               pt.AssigneeCompanyId,
                                               pt.AssigneeAssignedAt, pt.AssignedAt, pt.OpenedAt,
                                               pt.TaskStatus                AS TaskState,
                                               pt.SlaStartAt, pt.DueAt, pt.SlaStatus, pt.SlaDurationHours,
                                               CAST(NULL AS datetime2)      AS CompletedAt,
                                               CAST(NULL AS nvarchar(10))   AS ActionTaken,
                                               CAST(NULL AS nvarchar(1000)) AS Remark,
                                               'Pending'                    AS TaskStatus,
                                               pt.ActivityId,
                                               CAST(NULL AS nvarchar(10))   AS Movement
                                        FROM workflow.PendingTasks pt
                                        WHERE pt.CorrelationId = @RequestId

                                        UNION ALL

                                        SELECT ct.Id AS RowId,
                                               ct.TaskName, ct.TaskDescription, ct.AssignedTo, ct.AssignedType,
                                               ct.AssigneeCompanyId,
                                               ct.AssigneeAssignedAt, ct.AssignedAt, ct.OpenedAt,
                                               ct.TaskStatus                AS TaskState,
                                               ct.SlaStartAt, ct.DueAt, ct.SlaStatus, ct.SlaDurationHours,
                                               ct.CompletedAt, ct.ActionTaken, ct.Remark,
                                               'Completed' AS TaskStatus,
                                               ct.ActivityId,
                                               ct.Movement
                                        FROM workflow.CompletedTasks ct
                                        WHERE ct.CorrelationId = @RequestId
                                    ) log
                                    -- The firm a task belongs to, read from the TASK itself.
                                    --
                                    -- Until now the only company here came from the assignee's own
                                    -- employer (userMap below), which a POOL row cannot have: it has
                                    -- no assignee. AssigneeCompanyId was never even selected, so the
                                    -- link that does exist never left the database, and the rail fell
                                    -- back to naming the group while the brief — which reads the task
                                    -- — named the firm, two blocks apart on one screen.
                                    --
                                    -- Two ways a task names a firm, the same pair GetAppraisalBrief
                                    -- resolves: the column (FanOutTasksAssignedEventHandler writes it)
                                    -- and the team guid PoolAssigneeSelector spells into the assignee
                                    -- name as ":Team_<teamId>", which CompanyTeamService fills with an
                                    -- external user's CompanyId. An INTERNAL team id matches no company
                                    -- row, which is the right answer for it. ':Team_' is 6 characters.
                                    LEFT JOIN auth.Companies c
                                           ON c.Id = COALESCE(
                                                  log.AssigneeCompanyId,
                                                  CASE WHEN CHARINDEX(':Team_', log.AssignedTo) > 0
                                                       THEN TRY_CONVERT(UNIQUEIDENTIFIER,
                                                                SUBSTRING(log.AssignedTo,
                                                                          CHARINDEX(':Team_', log.AssignedTo) + 6,
                                                                          36))
                                                  END)
                                          AND c.IsDeleted = 0
                                    -- Order on the per-holder stamp, not AssignedAt: a supervisor reassign
                                    -- deliberately freezes AssignedAt across the outgoing audit row and the
                                    -- incoming holder's row, so AssignedAt alone ties and SQL Server is free
                                    -- to return them in either order. CompletedAt breaks any residual tie
                                    -- (genuinely simultaneous fan-out tasks), pending rows sorting last.
                                    -- RowId last so the order is a TOTAL order: two rows can genuinely
                                    -- share both stamps (simultaneous fan-out items), and without this
                                    -- the engine stays free to swap them between runs, drifting the
                                    -- SequenceNo the client renders. Chronology is settled by the keys
                                    -- above; this one only has to be stable.
                                    ORDER BY log.AssigneeAssignedAt,
                                             CASE WHEN log.CompletedAt IS NULL THEN 1 ELSE 0 END,
                                             log.CompletedAt,
                                             log.RowId;

                                    SELECT TOP 1 AssignmentType
                                    FROM appraisal.AppraisalAssignments
                                    WHERE AppraisalId = @AppraisalId
                                    ORDER BY AssignedAt DESC, CreatedAt DESC;
                                    """;

    // Wave 2 (instance exists): completed activity IDs + the schema of the version the instance is
    // pinned to. Never the header WorkflowDefinitions.JsonDefinition: publish rewrites that row, and an
    // in-flight appraisal must render the steps of the version the engine is routing it on.
    private const string Wave2Sql = """
                                    SELECT DISTINCT ActivityId
                                    FROM workflow.WorkflowActivityExecutions
                                    WHERE WorkflowInstanceId = @WorkflowInstanceId
                                      AND Status = 'Completed';

                                    SELECT JsonSchema
                                    FROM workflow.WorkflowDefinitionVersions
                                    WHERE Id = @VersionId;
                                    """;

    // Fallback when no instance: the current Published version (Status = 1) of the latest active
    // appraisal workflow definition — what a new instance would run.
    private const string FallbackDefinitionSql = """
                                                 SELECT TOP 1 v.JsonSchema
                                                 FROM workflow.WorkflowDefinitionVersions v
                                                 JOIN workflow.WorkflowDefinitions d ON d.Id = v.DefinitionId
                                                 WHERE d.IsActive = 1
                                                   AND d.Category = 'Appraisal'
                                                   AND v.Status = 1
                                                 ORDER BY d.CreatedOn DESC, v.Version DESC
                                                 """;

    // ── Handler ───────────────────────────────────────────────────────────────
    public async Task<GetAppraisalWorkflowProgressResponse> Handle(
        GetAppraisalWorkflowProgressQuery query,
        CancellationToken cancellationToken)
    {
        var connection = connectionFactory.GetOpenConnection();
        var appraisalId = query.AppraisalId;

        // Resolve requestId — workflow tables use requestId as CorrelationId, not appraisalId
        var requestId = await connection.QuerySingleOrDefaultAsync<Guid?>(
            RequestIdSql,
            new { AppraisalId = appraisalId });

        if (requestId is null)
            return new GetAppraisalWorkflowProgressResponse
                { RouteType = "Unknown", Steps = [], ActivityLog = [] };

        // Wave 1 — instance + activity log + assignment type in one round trip
        using var wave1 = await connection.QueryMultipleAsync(
            Wave1Sql,
            new
            {
                CorrelationId = requestId.Value.ToString(), // nvarchar in WorkflowInstances
                RequestId = requestId.Value, // uniqueidentifier in PendingTasks/CompletedTasks
                AppraisalId = appraisalId // AppraisalAssignments is keyed by AppraisalId
            });

        var instance = await wave1.ReadSingleOrDefaultAsync<WorkflowInstanceRow>();
        var logRows = (await wave1.ReadAsync<ActivityLogRow>()).ToList();
        var assignmentType = await wave1.ReadSingleOrDefaultAsync<string?>();

        // Wave 2 — completed activity IDs + definition JSON (conditional on instance)
        List<string> completedActivityIds = [];
        string? definitionJson = null;

        if (instance is not null)
        {
            using var wave2 = await connection.QueryMultipleAsync(
                Wave2Sql,
                new { WorkflowInstanceId = instance.Id, VersionId = instance.WorkflowDefinitionVersionId });

            completedActivityIds = (await wave2.ReadAsync<string>()).ToList();
            definitionJson = await wave2.ReadSingleOrDefaultAsync<string?>();
        }
        else
        {
            definitionJson = await connection.QuerySingleOrDefaultAsync<string?>(FallbackDefinitionSql);
        }

        // ── Route detection ───────────────────────────────────────────────────
        var routeType = DetectRoute(completedActivityIds, instance?.CurrentActivityId, assignmentType);

        // ── Step building (BFS over workflow definition) ──────────────────────
        var orderedGroups = BuildOrderedGroups(definitionJson, routeType, logger);

        // ── Cancellation point ────────────────────────────────────────────────
        // Movement="C" on a completed task is the authoritative "cancelled here" marker.
        // Fallback: a command-path cancel (no such row) leaves the instance Cancelled with
        // CurrentActivityId pointing at where it stopped.
        var cancelActivityId =
            logRows.FirstOrDefault(r => string.Equals(r.Movement, "C", StringComparison.OrdinalIgnoreCase))?.ActivityId
            ?? (string.Equals(instance?.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)
                ? instance!.CurrentActivityId
                : null);

        var cancelledGroup =
            cancelActivityId is not null && GroupMap.TryGetValue(cancelActivityId, out var cg) ? cg : null;

        // ── Step statuses ─────────────────────────────────────────────────────
        var steps = BuildSteps(orderedGroups, completedActivityIds, instance, cancelledGroup);

        // ── Activity log with user display names ──────────────────────────────
        var activityLog = await BuildActivityLogAsync(logRows, cancellationToken);

        return new GetAppraisalWorkflowProgressResponse
        {
            WorkflowInstanceId = instance?.Id,
            WorkflowStatus = instance?.Status,
            RouteType = routeType,
            CurrentActivityId = instance?.CurrentActivityId,
            Steps = steps,
            ActivityLog = activityLog
        };
    }

    // ── Route detection ───────────────────────────────────────────────────────
    private static string DetectRoute(
        List<string> completedActivityIds,
        string? currentActivityId,
        string? assignmentType)
    {
        if (completedActivityIds.Any(id => id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)))
            return "External";
        if (completedActivityIds.Any(id => id.StartsWith("int-", StringComparison.OrdinalIgnoreCase)))
            return "Internal";

        if (currentActivityId is not null)
        {
            if (currentActivityId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)) return "External";
            if (currentActivityId.StartsWith("int-", StringComparison.OrdinalIgnoreCase)) return "Internal";
        }

        if (string.Equals(assignmentType, "External", StringComparison.OrdinalIgnoreCase)) return "External";
        if (string.Equals(assignmentType, "Internal", StringComparison.OrdinalIgnoreCase)) return "Internal";

        return "Unknown";
    }

    // ── BFS step building ─────────────────────────────────────────────────────
    private static List<string> BuildOrderedGroups(string? definitionJson, string routeType, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return GetFallbackGroups(routeType);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var def = JsonSerializer.Deserialize<WorkflowDefinitionDto>(definitionJson, options);
            var schema = def?.WorkflowSchema;

            if (schema?.Activities is null || schema.Transitions is null)
                return GetFallbackGroups(routeType);

            var adjacency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in schema.Transitions)
            {
                if (!adjacency.TryGetValue(t.From, out var list))
                    adjacency[t.From] = list = [];
                list.Add(t.To);
            }

            var startId = (schema.Activities.FirstOrDefault(a => a.IsStartActivity)
                           ?? schema.Activities.FirstOrDefault(a =>
                               string.Equals(a.Id, "start", StringComparison.OrdinalIgnoreCase)))?.Id;

            if (startId is null)
                return GetFallbackGroups(routeType);

            var activityTypeMap =
                schema.Activities.ToDictionary(a => a.Id, a => a.Type, StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            var orderedActivityIds = new List<string>();

            queue.Enqueue(startId);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!visited.Add(current)) continue;

                if (activityTypeMap.TryGetValue(current, out var type)
                    && (type.Equals("TaskActivity", StringComparison.OrdinalIgnoreCase)
                        || type.Equals("ApprovalActivity", StringComparison.OrdinalIgnoreCase)))
                    orderedActivityIds.Add(current);

                if (adjacency.TryGetValue(current, out var neighbors))
                    foreach (var n in neighbors.Where(n => !visited.Contains(n)))
                        queue.Enqueue(n);
            }

            // Filter by route
            orderedActivityIds = routeType switch
            {
                "External" => orderedActivityIds
                    .Where(id => !id.StartsWith("int-", StringComparison.OrdinalIgnoreCase))
                    .ToList(),
                "Internal" => orderedActivityIds
                    .Where(id => !id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)
                                 && !id.Equals("appraisal-book-verification", StringComparison.OrdinalIgnoreCase))
                    .ToList(),
                _ => orderedActivityIds
                    .Where(id => !id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)
                                 && !id.StartsWith("int-", StringComparison.OrdinalIgnoreCase)
                                 && !id.Equals("appraisal-book-verification", StringComparison.OrdinalIgnoreCase))
                    .ToList()
            };

            // Map to groups, deduplicate consecutive same group
            var orderedGroups = new List<string>();
            string? lastGroup = null;
            foreach (var id in orderedActivityIds)
            {
                if (!GroupMap.TryGetValue(id, out var group)) continue;
                if (group != lastGroup)
                {
                    orderedGroups.Add(group);
                    lastGroup = group;
                }
            }

            return orderedGroups.Count > 0 ? orderedGroups : GetFallbackGroups(routeType);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to parse workflow definition JSON; falling back to static phase groups");
            return GetFallbackGroups(routeType);
        }
    }

    private static List<string> GetFallbackGroups(string routeType)
    {
        return FallbackGroups.TryGetValue(routeType, out var groups)
            ? new List<string>(groups)
            : new List<string>(FallbackGroups["Unknown"]);
    }

    // ── Step statuses ─────────────────────────────────────────────────────────
    private static List<PhaseStepDto> BuildSteps(
        List<string> orderedGroups,
        List<string> completedActivityIds,
        WorkflowInstanceRow? instance,
        string? cancelledGroup)
    {
        if (orderedGroups.Count == 0) return [];

        // Cancelled → mark the cancellation step red, earlier Completed, later Pending.
        if (cancelledGroup is not null)
        {
            var cancelIdx = orderedGroups.IndexOf(cancelledGroup);
            if (cancelIdx >= 0)
                return orderedGroups.Select((g, idx) => new PhaseStepDto
                {
                    Group = g,
                    Status = idx < cancelIdx ? "Completed" : idx == cancelIdx ? "Cancelled" : "Pending"
                }).ToList();
            // group filtered out of this route → fall through to normal logic
        }

        // Workflow fully completed → all Completed
        if (string.Equals(instance?.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            return orderedGroups.Select(g => new PhaseStepDto { Group = g, Status = "Completed" }).ToList();

        var completedGroups = completedActivityIds
            .Select(id => GroupMap.TryGetValue(id, out var g) ? g : null)
            .Where(g => g is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

        string? currentGroup = null;
        if (instance?.CurrentActivityId is not null
            && GroupMap.TryGetValue(instance.CurrentActivityId, out var cg))
            currentGroup = cg;

        currentGroup ??= orderedGroups.FirstOrDefault(g => !completedGroups.Contains(g));

        var currentIndex = currentGroup is not null ? orderedGroups.IndexOf(currentGroup) : -1;

        return orderedGroups.Select((group, idx) =>
        {
            var status = currentIndex >= 0
                ? idx < currentIndex ? "Completed" : idx == currentIndex ? "Current" : "Pending"
                : completedGroups.Contains(group)
                    ? "Completed"
                    : "Pending";

            return new PhaseStepDto { Group = group, Status = status };
        }).ToList();
    }

    // ── Activity log ──────────────────────────────────────────────────────────
    private async Task<List<ActivityLogItemDto>> BuildActivityLogAsync(
        List<ActivityLogRow> rows,
        CancellationToken cancellationToken)
    {
        const string userAssignedType = "1";

        var usernames = rows
            .Where(r => r.AssignedType == userAssignedType && r.AssignedTo is not null)
            .Select(r => r.AssignedTo!)
            .Distinct()
            .ToArray();

        var userMap = usernames.Length > 0
            ? await userLookupService.GetByUsernamesAsync(usernames, cancellationToken)
            : new Dictionary<string, UserLookupDto>();

        return rows.Select((r, idx) =>
        {
            string? displayName = null;
            // The task's own firm, which a pool row has and an assignee-derived one does not.
            var companyName = r.CompanyName;
            var companyNameLocal = r.CompanyNameLocal;
            if (r.AssignedType == userAssignedType && r.AssignedTo is not null)
            {
                if (userMap.TryGetValue(r.AssignedTo, out var user))
                {
                    displayName = $"{user.FirstName} {user.LastName}".Trim();
                    if (string.IsNullOrWhiteSpace(displayName)) displayName = r.AssignedTo;
                    // Only where the task named no firm — an individual's task rarely carries one.
                    companyName ??= user.CompanyName;
                    companyNameLocal ??= user.CompanyNameLocal;
                }
                else
                {
                    displayName = r.AssignedTo;
                }
            }

            string? timeTaken = null;
            if (r.CompletedAt.HasValue)
            {
                var elapsed = r.CompletedAt.Value - r.AssigneeAssignedAt;
                if (elapsed.TotalSeconds >= 0)
                    timeTaken = $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m";
            }

            var group = r.ActivityId is not null && GroupMap.TryGetValue(r.ActivityId, out var g) ? g : null;

            return new ActivityLogItemDto
            {
                SequenceNo = idx + 1,
                ActivityName = r.TaskName,
                TaskDescription = r.TaskDescription,
                AssignedTo = r.AssignedTo,
                AssignedToDisplayName = displayName,
                AssignedType = r.AssignedType,
                StartDate = r.AssigneeAssignedAt,
                StepEnteredAt = r.AssignedAt,
                OpenedAt = r.OpenedAt,
                TaskState = r.TaskState,
                SlaStartAt = r.SlaStartAt,
                DueAt = r.DueAt,
                SlaStatus = r.SlaStatus,
                SlaDurationHours = r.SlaDurationHours,
                EndDate = r.CompletedAt,
                ActionTaken = r.ActionTaken,
                TimeTaken = timeTaken,
                Remark = r.Remark,
                Status = r.TaskStatus,
                Group = group,
                ActivityId = r.ActivityId,
                CompanyName = companyName,
                CompanyNameLocal = companyNameLocal,
                Movement = r.Movement
            };
        }).ToList();
    }

    // ── Private row types ─────────────────────────────────────────────────────
    private sealed class WorkflowInstanceRow
    {
        public Guid Id { get; set; }
        public Guid WorkflowDefinitionId { get; set; }
        public Guid WorkflowDefinitionVersionId { get; set; }
        public string Status { get; set; } = default!;
        public string? CurrentActivityId { get; set; }
        public string? Variables { get; set; }
    }

    private sealed class ActivityLogRow
    {
        public string TaskName { get; set; } = default!;
        public string? TaskDescription { get; set; }
        public string? AssignedTo { get; set; }
        public string? AssignedType { get; set; }
        public Guid? AssigneeCompanyId { get; set; }
        public string? CompanyName { get; set; }
        public string? CompanyNameLocal { get; set; }
        public DateTime AssigneeAssignedAt { get; set; }
        public DateTime AssignedAt { get; set; }
        public DateTime? OpenedAt { get; set; }
        public string? TaskState { get; set; }
        public DateTime? SlaStartAt { get; set; }
        public DateTime? DueAt { get; set; }
        public string? SlaStatus { get; set; }
        public int? SlaDurationHours { get; set; }
        public DateTime? CompletedAt { get; set; }
        public string? ActionTaken { get; set; }
        public string? Remark { get; set; }
        public string TaskStatus { get; set; } = default!;
        public string? ActivityId { get; set; }
        public string? Movement { get; set; }
    }

    // ── JSON DTOs for workflow definition ─────────────────────────────────────
    private sealed class WorkflowDefinitionDto
    {
        public WorkflowSchemaDto? WorkflowSchema { get; set; }
    }

    private sealed class WorkflowSchemaDto
    {
        public List<ActivityDto>? Activities { get; set; }
        public List<TransitionDto>? Transitions { get; set; }
    }

    private sealed class ActivityDto
    {
        public string Id { get; set; } = default!;
        public string Type { get; set; } = default!;
        public bool IsStartActivity { get; set; }
    }

    private sealed class TransitionDto
    {
        public string From { get; set; } = default!;
        public string To { get; set; } = default!;
    }
}