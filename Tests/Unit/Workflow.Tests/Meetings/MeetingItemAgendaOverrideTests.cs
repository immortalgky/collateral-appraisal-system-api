using FluentAssertions;
using Shared.Exceptions;
using Workflow.Meetings.Domain;
using Workflow.Meetings.ReadModels;

namespace Workflow.Tests.Meetings;

public class MeetingItemAgendaOverrideTests
{
    [Fact]
    public void Set_OnDecisionItem_StoresTheOverride_EvenAfterInvitationSent()
    {
        var (meeting, item) = BuildMeeting(invite: true);

        meeting.SetItemAgendaOverride(item.Id, "Progressive");

        item.AgendaOverride.Should().Be("Progressive");
    }

    [Fact]
    public void Set_Null_ClearsTheOverride()
    {
        var (meeting, item) = BuildMeeting();
        meeting.SetItemAgendaOverride(item.Id, "ReAppraisal");

        meeting.SetItemAgendaOverride(item.Id, null);

        item.AgendaOverride.Should().BeNull();
    }

    [Fact]
    public void Set_UnknownAgenda_IsBadRequest()
    {
        var (meeting, item) = BuildMeeting();

        var act = () => meeting.SetItemAgendaOverride(item.Id, "Other");

        act.Should().Throw<BadRequestException>();
    }

    [Fact]
    public void Set_OnAcknowledgementItem_IsConflict()
    {
        var (meeting, _) = BuildMeeting();
        meeting.CutOff([], [AckItem()], DateTime.UtcNow);
        var ack = meeting.Items.Single(i => i.Kind == MeetingItemKind.Acknowledgement);

        var act = () => meeting.SetItemAgendaOverride(ack.Id, "New");

        act.Should().Throw<ConflictException>();
    }

    [Fact]
    public void Set_OnCancelledMeeting_IsConflict()
    {
        var (meeting, item) = BuildMeeting();
        meeting.Cancel("test", DateTime.UtcNow);

        var act = () => meeting.SetItemAgendaOverride(item.Id, "New");

        act.Should().Throw<ConflictException>();
    }

    [Fact]
    public void Set_OnEndedMeeting_IsConflict()
    {
        var (meeting, item) = BuildMeeting(invite: true);
        meeting.ReleaseItem(item.AppraisalId, "secretary", DateTime.UtcNow); // -> AwaitingVotes
        meeting.EndNow(DateTime.UtcNow);

        var act = () => meeting.SetItemAgendaOverride(item.Id, "New");

        meeting.Status.Should().Be(MeetingStatus.Ended);
        act.Should().Throw<ConflictException>();
    }

    [Fact]
    public void Set_UnknownItem_IsNotFound()
    {
        var (meeting, _) = BuildMeeting();

        var act = () => meeting.SetItemAgendaOverride(Guid.NewGuid(), "New");

        act.Should().Throw<NotFoundException>();
    }

    [Fact]
    public void Override_SurvivesRouteBackAndReinstate()
    {
        var (meeting, item) = BuildMeeting(invite: true);
        meeting.SetItemAgendaOverride(item.Id, "Progressive");

        meeting.RouteBackItem(item.AppraisalId, "secretary", "rework", DateTime.UtcNow);
        meeting.ReinstateRoutedBackItem(item.AppraisalId, DateTime.UtcNow);

        item.AgendaOverride.Should().Be("Progressive");
    }

    private static (Meeting Meeting, MeetingItem Item) BuildMeeting(bool invite = false)
    {
        var meeting = Meeting.Create("Test Meeting", null, "1/2568", 1, 2568);
        var item = meeting.AddItem(Guid.NewGuid(), "APR-001", 500_000m, 500_000m, Guid.NewGuid(), "meeting-act",
            DateTime.UtcNow);
        if (invite)
            meeting.SendInvitation(DateTime.UtcNow.AddDays(-1));
        return (meeting, item);
    }

    private static AppraisalAcknowledgementQueueItem AckItem() =>
        AppraisalAcknowledgementQueueItem.Create(
            Guid.NewGuid(), "APR-ACK-001", Guid.NewGuid(), Guid.NewGuid(), "G1", "Group1", DateTime.UtcNow);
}
