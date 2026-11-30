using System.Text.Json;
using FluentAssertions;
using Integration.Application.EventHandlers.Outbound;
using Integration.Application.Services;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shared.Messaging.Events;

namespace Integration.Tests;

public class StatusChangedWebhookConsumerTests
{
    private static async Task<JsonElement> ConsumeAndCaptureData(string previousStatus, string status, string? reason)
    {
        var appraisalId = Guid.NewGuid();
        var webhook = Substitute.For<IWebhookService>();
        var captured = new List<object>();
        webhook.SendAsync(
            eventId: Arg.Any<Guid>(),
            systemCode: Arg.Any<string>(),
            eventType: Arg.Any<string>(),
            externalCaseKey: Arg.Any<string>(),
            occurredAt: Arg.Any<DateTime>(),
            data: Arg.Do<object>(d => captured.Add(d)),
            cancellationToken: Arg.Any<CancellationToken>(),
            wrapInEnvelope: Arg.Any<bool>());
        var lookup = Substitute.For<IAppraisalLookupService>();
        lookup.GetKeysAsync(appraisalId, Arg.Any<CancellationToken>())
            .Returns(new AppraisalKeys("APR-001", "CASE-1", "LOS"));

        var context = Substitute.For<ConsumeContext<AppraisalStatusChangedIntegrationEvent>>();
        context.Message.Returns(new AppraisalStatusChangedIntegrationEvent
        {
            AppraisalId = appraisalId,
            PreviousStatus = previousStatus,
            Status = status,
            Reason = reason
        });
        context.CancellationToken.Returns(CancellationToken.None);

        await new WebhookDispatchConsumer(
            webhook, lookup, NullLogger<WebhookDispatchConsumer>.Instance).Consume(context);

        captured.Should().ContainSingle();
        return JsonSerializer.SerializeToElement(captured[0]);
    }

    [Fact]
    public async Task Cancelled_CarriesTheCancelRemarkAsReason()
    {
        var data = await ConsumeAndCaptureData("InProgress", "Cancelled", "remark");

        data.GetProperty("status").GetString().Should().Be("CANCELLED");
        data.GetProperty("reason").GetString().Should().Be("remark");
    }

    [Fact]
    public async Task Cancelled_WithoutRemark_SendsEmptyReason()
    {
        var data = await ConsumeAndCaptureData("InProgress", "Cancelled", null);

        data.GetProperty("status").GetString().Should().Be("CANCELLED");
        data.GetProperty("reason").GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task OtherStatus_SendsEmptyReason()
    {
        var data = await ConsumeAndCaptureData("InProgress", "Completed", null);

        data.GetProperty("reason").GetString().Should().BeEmpty();
    }
}
