using Shared.Data;
using Shared.Pagination;

namespace Workflow.Meetings.Features.GetMeetingQueue;

public class GetMeetingQueueEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/meetings/queue", async (
                [AsParameters] GetMeetingQueueQuery query,
                ISender sender,
                CancellationToken ct) =>
            {
                var result = await sender.Send(query, ct);
                return Results.Ok(result);
            })
            .WithName("GetMeetingQueue")
            .WithTags("Meetings")
            .RequireAuthorization("MeetingView");
    }
}

public record GetMeetingQueueQuery(
    string? Status = "Queued",
    int PageNumber = 0,
    int PageSize = 20) : IQuery<PaginatedResult<MeetingQueueItemDto>>;

public record MeetingQueueItemDto(
    Guid Id,
    Guid AppraisalId,
    string? AppraisalNo,
    decimal FacilityLimit,
    decimal AppraisalValue,
    Guid WorkflowInstanceId,
    string ActivityId,
    Guid? MeetingId,
    string Status,
    DateTime EnqueuedAt,
    string? CustomerName,
    // Non-null CriterionTier = the verifier chose a tier above the one the value alone would pick.
    int? CriterionTier,
    string? OverrideReason,
    string? OverriddenBy,
    string? OverriddenByName,
    DateTime? OverriddenAt,
    // Where a route back lands: "Offline" | "External" | "Internal" (null when unknown).
    string? RouteBackTarget);

public class GetMeetingQueueQueryHandler(ISqlConnectionFactory connectionFactory)
    : IQueryHandler<GetMeetingQueueQuery, PaginatedResult<MeetingQueueItemDto>>
{
    private const string Sql = """
        SELECT
            q.Id,
            q.AppraisalId,
            q.AppraisalNo,
            q.FacilityLimit,
            q.AppraisalValue,
            q.WorkflowInstanceId,
            q.ActivityId,
            q.MeetingId,
            q.Status,
            q.EnqueuedAt,
            c.Name AS CustomerName,
            q.CriterionTier,
            q.OverrideReason,
            q.OverriddenBy,
            ou.FirstName + ' ' + ou.LastName AS OverriddenByName,
            q.OverriddenAt,
            rb.RouteBackTarget
        FROM workflow.MeetingQueueItems q
            OUTER APPLY (SELECT CASE
                             WHEN LOWER(JSON_VALUE(wi.Variables, '$.isOfflineExternal')) = 'true' THEN 'Offline'
                             WHEN JSON_VALUE(wi.Variables, '$.assignmentType') = 'External' THEN 'External'
                             WHEN JSON_VALUE(wi.Variables, '$.assignmentType') = 'Internal' THEN 'Internal'
                         END AS RouteBackTarget
                         FROM workflow.WorkflowInstances wi
                         WHERE wi.Id = q.WorkflowInstanceId) rb
            LEFT JOIN auth.AspNetUsers ou ON ou.UserName = q.OverriddenBy
            LEFT JOIN appraisal.Appraisals a ON a.Id = q.AppraisalId
            OUTER APPLY (SELECT TOP 1 Name
                         FROM request.RequestCustomers
                         WHERE RequestId = a.RequestId) c
        WHERE (@Status IS NULL OR q.Status = @Status)
        """;

    public async Task<PaginatedResult<MeetingQueueItemDto>> Handle(
        GetMeetingQueueQuery query, CancellationToken cancellationToken)
    {
        var request = new PaginationRequest(query.PageNumber, query.PageSize);
        return await connectionFactory.QueryPaginatedAsync<MeetingQueueItemDto>(
            Sql,
            orderBy: "EnqueuedAt ASC",
            request,
            param: new { Status = query.Status });
    }
}
