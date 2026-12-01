using FluentValidation;
using Shared.Identity;
using Workflow.Meetings.Domain;
using Workflow.Meetings.ReadModels;
using Workflow.Workflow.Models;
using Workflow.Workflow.Services;

namespace Workflow.Meetings.Features.RouteBackQueueItem;

public class RouteBackQueueItemEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/meetings/queue/items/{appraisalId:guid}/routeback", async (
                Guid appraisalId,
                RouteBackQueueItemRequest request,
                ISender sender,
                CancellationToken ct) =>
            {
                await sender.Send(new RouteBackQueueItemCommand(appraisalId, request.Reason), ct);
                return Results.NoContent();
            })
            .WithName("RouteBackQueueItem")
            .WithTags("Meetings")
            .RequireAuthorization()
            .Produces(StatusCodes.Status204NoContent);
    }
}

public record RouteBackQueueItemRequest(string Reason);

public record RouteBackQueueItemCommand(Guid AppraisalId, string Reason)
    : ICommand, ITransactionalCommand<IWorkflowUnitOfWork>;

public class RouteBackQueueItemCommandValidator : AbstractValidator<RouteBackQueueItemCommand>
{
    public RouteBackQueueItemCommandValidator()
    {
        RuleFor(x => x.Reason)
            .NotEmpty().WithMessage("Reason is required.")
            .MaximumLength(500).WithMessage("Reason must not exceed 500 characters.");
    }
}

/// <summary>
/// An internal admin sends an appraisal back from the meeting queue before any invitation went out:
/// while it is still Queued, or Assigned to a meeting that is still New (cut off, no invitation yet).
/// Resumes the parked meeting activity with the same route-back outcome the secretary's route back
/// uses, so the existing transitions route it by assignment type.
/// </summary>
public class RouteBackQueueItemCommandHandler(
    IMeetingRepository meetingRepository,
    WorkflowDbContext dbContext,
    IWorkflowService workflowService,
    ICurrentUserService currentUserService,
    IDateTimeProvider dateTimeProvider)
    : ICommandHandler<RouteBackQueueItemCommand>
{
    public async Task<Unit> Handle(RouteBackQueueItemCommand command, CancellationToken ct)
    {
        // Same gate as the other admin-only workflow actions (a role, not a permission, so no policy exists).
        if (!currentUserService.IsInRole("IntAdmin") && !currentUserService.IsInRole("Admin"))
            throw new ForbiddenException("Only an IntAdmin or Admin can route an appraisal back from the meeting queue.");

        var actor = currentUserService.Username
            ?? throw new InvalidOperationException("User is not authenticated");

        var queueItem = await dbContext.MeetingQueueItems
            .Where(q => q.AppraisalId == command.AppraisalId && q.Status != MeetingQueueItemStatus.Released)
            .OrderByDescending(q => q.EnqueuedAt)
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Appraisal {command.AppraisalId} is not in the meeting queue");

        // The row must belong to a live instance that is parked at the meeting step right now; a stale
        // row (instance finished, moved on or cancelled) would make the resume fail with a 500.
        var parkedAtMeeting = await dbContext.WorkflowInstances
            .AsNoTracking()
            .AnyAsync(i => i.Id == queueItem.WorkflowInstanceId
                           && i.Status == WorkflowStatus.Suspended // the only status ResumeWorkflowAsync accepts
                           && i.CurrentActivityId == queueItem.ActivityId, ct);
        if (!parkedAtMeeting)
            throw new ConflictException(
                $"Appraisal {command.AppraisalId} is no longer waiting at the meeting step and cannot be routed back from the queue.",
                "ROUTEBACK_NOT_AT_MEETING");

        if (queueItem.Status == MeetingQueueItemStatus.Assigned)
        {
            var meeting = await meetingRepository.GetByIdWithItemsAsync(queueItem.MeetingId!.Value, ct)
                ?? throw new NotFoundException($"Meeting {queueItem.MeetingId} not found");

            if (meeting.Status != MeetingStatus.New)
                throw new ConflictException(
                    $"Appraisal {command.AppraisalId} is on meeting {meeting.MeetingNo}, whose invitation has " +
                    "already gone out; ask the meeting secretary to route it back.",
                    "ROUTEBACK_MEETING_INVITED");

            // Past its start time the meeting is under way, whatever its stored status says.
            if (meeting.StartAt is { } startAt && startAt <= dateTimeProvider.ApplicationNow)
                throw new ConflictException(
                    $"Meeting {meeting.MeetingNo} has already started; ask the meeting secretary to route it back.",
                    "ROUTEBACK_MEETING_IN_PROGRESS");

            // Off the meeting first: with its item gone the engine's open-meeting-item check finds nothing,
            // so the reworked appraisal is not steered back to this meeting.
            meeting.RemoveItem(command.AppraisalId, dateTimeProvider.ApplicationNow);
        }

        // Deleted, not kept: MeetingActivity reuses any non-Released row, and coming back from rework
        // must queue as a NEW entry (new EnqueuedAt, no stale tier-override stamp).
        dbContext.MeetingQueueItems.Remove(queueItem);

        // Flush before resuming so the resume reads the persisted state (same as RecallMeetingItem).
        // Inside the command's ambient transaction; not a commit.
        await dbContext.SaveChangesAsync(ct);

        await workflowService.ResumeWorkflowAsync(
            queueItem.WorkflowInstanceId,
            queueItem.ActivityId,
            actor,
            input: new Dictionary<string, object>
            {
                ["meetingOutcome"] = MeetingOutcomes.RouteBack,
                ["routeBackReason"] = command.Reason,
                ["completedBy"] = actor
            },
            cancellationToken: ct);

        return Unit.Value;
    }
}
