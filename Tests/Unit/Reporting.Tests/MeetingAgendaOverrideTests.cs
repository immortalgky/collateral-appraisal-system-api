using FluentAssertions;
using Reporting.Application.Providers;

namespace Reporting.Tests;

/// <summary>
/// The invitation/minute providers select COALESCE(AgendaOverride, AppraisalType) as AppraisalType,
/// so the builder buckets and formats each row by the effective agenda. These pin that contract.
/// </summary>
public class MeetingAgendaOverrideTests
{
    [Fact]
    public void ItemMovedToNew_LandsInWara3_WithAValueRow()
    {
        var agendas = Build(Item("New", appraisedValue: 1_500_000m));

        var wara3 = agendas.Single(g => g.Wara == 3);
        wara3.Items.Should().ContainSingle().Which.ValueText.Should().Be("1,500,000.00");
    }

    [Fact]
    public void NewItemMovedToProgressive_LandsInWara5_WithEmptyProgress()
    {
        var agendas = Build(Item("Progressive", appraisedValue: 1_500_000m));

        agendas.Should().NotContain(g => g.Wara == 3);
        var row = agendas.Single(g => g.Wara == 5).Items.Should().ContainSingle().Subject;
        row.ValueText.Should().BeEmpty();
        row.ProgressText.Should().BeEmpty();
    }

    private static IReadOnlyList<Reporting.Application.Models.MeetingAgendaGroup> Build(MeetingItemFlat item) =>
        MeetingAgendaBuilder.Build([item], null, null, null, null);

    private static MeetingItemFlat Item(string effectiveType, decimal appraisedValue) => new()
    {
        AppraisalId = Guid.NewGuid(),
        Kind = "Decision",
        AppraisalType = effectiveType,
        CustomerName = "A",
        AppraisedValue = appraisedValue
    };
}
