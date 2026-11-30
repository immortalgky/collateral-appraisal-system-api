using Appraisal.Application.EventHandlers;
using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Appraisals.Events;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shared.Data.Outbox;
using Shared.Messaging.Events;

namespace Appraisal.Tests.Application.EventHandlers;

public class AppraisalStatusChangedEventHandlerTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 9, 0, 0);

    private static AppraisalStatusChangedIntegrationEvent Handle(Appraisal.Domain.Appraisals.Appraisal appraisal,
        AppraisalStatus oldStatus, AppraisalStatus newStatus)
    {
        var outbox = Substitute.For<IIntegrationEventOutbox>();
        var handler = new AppraisalStatusChangedEventHandler(
            NullLogger<AppraisalStatusChangedEventHandler>.Instance, outbox);

        handler.Handle(new AppraisalStatusChangedEvent(appraisal, oldStatus, newStatus), CancellationToken.None)
            .GetAwaiter().GetResult();

        var call = Assert.Single(outbox.ReceivedCalls());
        return Assert.IsType<AppraisalStatusChangedIntegrationEvent>(call.GetArguments()[0]);
    }

    private static Appraisal.Domain.Appraisals.Appraisal NewAppraisal() =>
        Appraisal.Domain.Appraisals.Appraisal.Create(
            requestId: Guid.NewGuid(), appraisalType: "New", priority: "Normal", now: Now);

    [Fact]
    public void Cancelled_publishes_the_cancel_remark_as_reason()
    {
        var appraisal = NewAppraisal();
        appraisal.Cancel("user", Now, "remark");

        var published = Handle(appraisal, AppraisalStatus.InProgress, AppraisalStatus.Cancelled);

        Assert.Equal("Cancelled", published.Status);
        Assert.Equal("remark", published.Reason);
    }

    [Fact]
    public void Other_status_change_publishes_no_reason()
    {
        // CancelReason is set, so only the NewStatus check keeps it out of the event.
        var appraisal = NewAppraisal();
        appraisal.Cancel("user", Now, "remark");

        var published = Handle(appraisal, AppraisalStatus.Pending, AppraisalStatus.InProgress);

        Assert.Null(published.Reason);
    }
}
