using Workflow.Meetings.Domain;

namespace Workflow.Meetings.Features.SetMeetingItemAgenda;

public class SetMeetingItemAgendaEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapMethods("/meetings/{meetingId:guid}/items/{itemId:guid}/agenda", ["PATCH"], async (
                Guid meetingId,
                Guid itemId,
                SetMeetingItemAgendaRequest request,
                ISender sender,
                CancellationToken ct) =>
            {
                await sender.Send(new SetMeetingItemAgendaCommand(meetingId, itemId, request.Agenda), ct);
                return Results.NoContent();
            })
            .WithName("SetMeetingItemAgenda")
            .WithTags("Meetings")
            .RequireAuthorization("MeetingAdmin")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}

/// <param name="Agenda">New | ReAppraisal | Progressive | PreAppraisal, or null to clear the override.</param>
public record SetMeetingItemAgendaRequest(string? Agenda);

public record SetMeetingItemAgendaCommand(Guid MeetingId, Guid ItemId, string? Agenda)
    : ICommand, ITransactionalCommand<IWorkflowUnitOfWork>;

public class SetMeetingItemAgendaCommandHandler(
    IMeetingRepository meetingRepository)
    : ICommandHandler<SetMeetingItemAgendaCommand>
{
    public async Task<Unit> Handle(SetMeetingItemAgendaCommand command, CancellationToken ct)
    {
        var meeting = await meetingRepository.GetByIdWithItemsAsync(command.MeetingId, ct)
            ?? throw new NotFoundException($"Meeting {command.MeetingId} not found");

        meeting.SetItemAgendaOverride(command.ItemId, command.Agenda);

        return Unit.Value;
    }
}
