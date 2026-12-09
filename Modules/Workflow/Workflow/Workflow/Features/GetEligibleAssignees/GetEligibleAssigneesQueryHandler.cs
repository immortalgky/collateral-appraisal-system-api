using Dapper;
using Shared.Data;
using Workflow.AssigneeSelection.Pipeline;
using Workflow.AssigneeSelection.Teams;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Models;
using Microsoft.EntityFrameworkCore;
using Workflow.Data;

namespace Workflow.Workflow.Features.GetEligibleAssignees;

public class GetEligibleAssigneesQueryHandler
    : IRequestHandler<GetEligibleAssigneesQuery, GetEligibleAssigneesResponse>
{
    private readonly WorkflowDbContext _dbContext;
    private readonly IAssignmentPipeline _pipeline;
    private readonly ITeamService _teamService;
    private readonly ISqlConnectionFactory _connectionFactory;

    public GetEligibleAssigneesQueryHandler(
        WorkflowDbContext dbContext,
        IAssignmentPipeline pipeline,
        ITeamService teamService,
        ISqlConnectionFactory connectionFactory)
    {
        _dbContext = dbContext;
        _pipeline = pipeline;
        _teamService = teamService;
        _connectionFactory = connectionFactory;
    }

    public async Task<GetEligibleAssigneesResponse> Handle(
        GetEligibleAssigneesQuery request, CancellationToken cancellationToken)
    {
        // The assignment pipeline reads the instance's variables, started-by and activity executions, so it
        // still needs the entity; load it untracked and without the definition header it never reads.
        var instance = await _dbContext.WorkflowInstances.AsNoTracking()
                           .Include(x => x.ActivityExecutions)
                           .FirstOrDefaultAsync(x => x.Id == request.WorkflowInstanceId, cancellationToken)
                       ?? throw new InvalidOperationException($"Workflow instance {request.WorkflowInstanceId} not found");

        // Build activity properties from the schema of the version pinned on the instance
        var pinnedSchema = await _dbContext.WorkflowDefinitionVersions.AsNoTracking()
            .Where(v => v.Id == instance.WorkflowDefinitionVersionId)
            .Select(v => v.JsonSchema)
            .FirstOrDefaultAsync(cancellationToken);
        var properties = ActivityPropertiesExtractor.Extract(pinnedSchema, request.ActivityId);

        var activityContext = new ActivityContext
        {
            WorkflowInstanceId = instance.Id,
            ActivityId = request.ActivityId,
            Properties = properties,
            Variables = instance.Variables,
            InputData = new Dictionary<string, object>(),
            CurrentAssignee = instance.CurrentAssignee,
            CancellationToken = cancellationToken,
            WorkflowInstance = instance
        };

        // Reuse pipeline stages 1-2
        var pipelineCtx = await _pipeline.GetEligibleAssigneesAsync(activityContext, cancellationToken);

        // Look up team name if TeamId is set
        string? teamName = null;
        if (!string.IsNullOrEmpty(pipelineCtx.TeamId))
        {
            var team = await _teamService.GetTeamByIdAsync(pipelineCtx.TeamId, cancellationToken);
            teamName = team?.Name;
        }

        // Fetch role descriptions per candidate username so the FE picker can show "Appraisal Staff" etc.
        var usernames = pipelineCtx.CandidatePool.Select(m => m.UserId).Distinct().ToList();
        var rolesByUser = await GetRolesByUsernameAsync(usernames, cancellationToken);
        var taskCounts = await GetActiveTaskCountsAsync(usernames, cancellationToken);

        return new GetEligibleAssigneesResponse
        {
            ActivityId = request.ActivityId,
            TeamId = pipelineCtx.TeamId,
            TeamName = teamName,
            EligibleAssignees = pipelineCtx.CandidatePool
                .Select(m => new EligibleAssigneeDto(m.UserId, m.DisplayName)
                {
                    UserName = m.UserId,
                    Roles = rolesByUser.TryGetValue(m.UserId, out var roles) ? roles : [],
                    ActiveTaskCount = taskCounts.GetValueOrDefault(m.UserId)
                })
                .ToList()
        };
    }

    /// <summary>
    /// Open tasks per user in one query, by the rule of AssignmentRepository.GetActiveTaskCountForUserAsync
    /// (PendingTasks.AssignedTo = the user). Users with none are absent.
    /// </summary>
    private async Task<Dictionary<string, int>> GetActiveTaskCountsAsync(
        List<string> usernames, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (usernames.Count == 0)
            return counts;

        var connection = _connectionFactory.GetOpenConnection(); // the shared scoped connection: not ours to dispose
        const string sql = """
            SELECT AssignedTo, COUNT(*) AS TaskCount
            FROM workflow.PendingTasks
            WHERE AssignedTo IN @UserNames
            GROUP BY AssignedTo
            """;

        var rows = await connection.QueryAsync<(string AssignedTo, int TaskCount)>(
            new CommandDefinition(sql, new { UserNames = usernames }, cancellationToken: cancellationToken));
        foreach (var (assignedTo, taskCount) in rows)
            counts[assignedTo] = taskCount;
        return counts;
    }

    private async Task<Dictionary<string, List<string>>> GetRolesByUsernameAsync(
        List<string> usernames, CancellationToken cancellationToken)
    {
        if (usernames.Count == 0)
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        var connection = _connectionFactory.GetOpenConnection(); // the shared scoped connection: not ours to dispose
        const string sql = """
            SELECT u.UserName AS UserName,
                   COALESCE(NULLIF(r.Description, ''), r.Name) AS RoleLabel
            FROM auth.AspNetUsers u
            INNER JOIN auth.AspNetUserRoles ur ON ur.UserId = u.Id
            INNER JOIN auth.AspNetRoles r ON r.Id = ur.RoleId
            WHERE u.UserName IN @UserNames
            """;

        var rows = await connection.QueryAsync<(string UserName, string RoleLabel)>(sql, new { UserNames = usernames });

        return rows
            .GroupBy(r => r.UserName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(r => r.RoleLabel).Distinct().OrderBy(s => s).ToList(),
                StringComparer.OrdinalIgnoreCase);
    }
}
