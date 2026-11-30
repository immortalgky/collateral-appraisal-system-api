using MassTransit;
using Notification.Data;
using Notification.Domain.Notifications.Models;
using Notification.Domain.Notifications.Services;
using Shared.Messaging.Events;
using Shared.Messaging.Filters;

namespace Notification.Domain.Notifications.EventHandlers;

/// <summary>
/// Consumes <see cref="ReportGenerationCompletedIntegrationEvent"/> from the Reporting module and
/// persists a durable <c>UserNotification</c> (bell entry, recoverable on reconnect/login) plus a
/// realtime <c>ReceiveNotification</c> push — closing the gap where a dropped SignalR connection at
/// completion would otherwise silently lose the "report ready" notice.
/// </summary>
public class ReportGenerationCompletedNotificationIntegrationEventHandler
    : IConsumer<ReportGenerationCompletedIntegrationEvent>
{
    private readonly INotificationService _notificationService;
    private readonly ILogger<ReportGenerationCompletedNotificationIntegrationEventHandler> _logger;
    private readonly InboxGuard<NotificationDbContext> _inboxGuard;

    public ReportGenerationCompletedNotificationIntegrationEventHandler(
        INotificationService notificationService,
        ILogger<ReportGenerationCompletedNotificationIntegrationEventHandler> logger,
        InboxGuard<NotificationDbContext> inboxGuard)
    {
        _notificationService = notificationService;
        _logger = logger;
        _inboxGuard = inboxGuard;
    }

    public Task Consume(ConsumeContext<ReportGenerationCompletedIntegrationEvent> context) =>
        _inboxGuard.RunOnceAsync(context.MessageId, GetType().Name, _ => HandleAsync(context), context.CancellationToken);

    // Show the file name (no extension) when present, else the report key.
    internal static string BuildMessage(ReportGenerationCompletedIntegrationEvent msg) =>
        $"Your report '{(string.IsNullOrWhiteSpace(msg.FileName) ? msg.ReportTypeKey : Path.GetFileNameWithoutExtension(msg.FileName))}' is ready to download.";

    private async Task HandleAsync(ConsumeContext<ReportGenerationCompletedIntegrationEvent> context)
    {
        var msg = context.Message;

        try
        {
            await _notificationService.SendNotificationToUserAsync(
                msg.RequestedByCode,
                "Report ready",
                BuildMessage(msg),
                NotificationType.ReportReady,
                actionUrl: $"/reports/jobs/{msg.JobId}/download",
                metadata: new Dictionary<string, object>
                {
                    ["jobId"] = msg.JobId,
                    ["reportTypeKey"] = msg.ReportTypeKey,
                    ["fileName"] = msg.FileName,
                });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Error processing ReportGenerationCompleted notification for job {JobId}", msg.JobId);
            throw;
        }
    }
}
