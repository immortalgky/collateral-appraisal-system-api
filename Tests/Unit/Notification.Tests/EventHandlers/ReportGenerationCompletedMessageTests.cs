using Notification.Domain.Notifications.EventHandlers;
using Shared.Messaging.Events;

namespace Notification.Tests.EventHandlers;

public class ReportGenerationCompletedMessageTests
{
    [Theory]
    [InlineData("appraisal-book", "รายงานประเมิน-69000150.pdf", "Your report 'รายงานประเมิน-69000150' is ready to download.")]
    [InlineData("appraisal-summary", "appraisal-summary.pdf", "Your report 'appraisal-summary' is ready to download.")]
    [InlineData("appraisal-summary", null, "Your report 'appraisal-summary' is ready to download.")]
    [InlineData("appraisal-summary", "  ", "Your report 'appraisal-summary' is ready to download.")]
    public void BuildMessage_UsesFileNameWithoutExtension_ElseKey(string key, string? fileName, string expected)
    {
        var msg = new ReportGenerationCompletedIntegrationEvent { ReportTypeKey = key, FileName = fileName! };

        Assert.Equal(expected,
            ReportGenerationCompletedNotificationIntegrationEventHandler.BuildMessage(msg));
    }
}
