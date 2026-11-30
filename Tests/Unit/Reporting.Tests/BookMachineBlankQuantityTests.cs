using FluentAssertions;
using Reporting.Application.Formatting;
using Reporting.Application.Models.Sections;
using Reporting.Application.Providers.Sections;

namespace Reporting.Tests;

/// <summary>A machine row with no Quantity is one machine everywhere in the book: the section 3 text, the cost tables and the summary count it alike.</summary>
public class BookMachineBlankQuantityTests
{
    [Fact]
    public void A_blank_quantity_counts_one_in_the_bucket_totals_and_the_cost_table_summary()
    {
        MachineBucketTotal.Of([(null, null, 100m), (3, null, 200m)]).Count.Should().Be(4);   // 1 + 3, not 0 + 3

        var summary = CostMachineSectionLoader.Summarize([(true, null, 10m), (false, null, 20m), (false, 2, 30m)]);
        summary.RegisteredCount.Should().Be(1);
        summary.UnregisteredCount.Should().Be(3);
        summary.TotalCount.Should().Be(4);
    }

    [Fact]
    public void The_text_counters_already_count_a_blank_quantity_as_one()
    {
        MachineSummaryText.Build("plant", [new MachineSummaryText.Row(1, "กลุ่ม 1", null, "01"), new MachineSummaryText.Row(1, "กลุ่ม 1", 2, "01")])
            .Should().Contain("3 เครื่อง");
    }

    [Fact]
    public async Task Section_3_lists_the_machines_in_the_cost_tables_order_by_group_number_not_by_group_guid()
    {
        var f = new Reporting.Tests.Infrastructure.FakeSqlConnectionFactory();
        var ds = new System.Data.DataSet();
        for (var i = 0; i < 3; i++)
        {
            var t = new System.Data.DataTable();
            t.Columns.Add("Unused", typeof(int));
            ds.Tables.Add(t);
        }
        f.SetMultiResult(ds);
        await MachineSectionLoader.LoadAsync(f.GetOpenConnection(), Guid.NewGuid());

        f.Commands.Should().Contain(c => c.Contains("ORDER BY COALESCE(pg.GroupNumber, 0), CASE WHEN mad.RegistrationStatus = 1 THEN 0 ELSE 1 END, pgi.SequenceInGroup, ap.SequenceNumber, ap.Id")
                                         && !c.Contains("ORDER BY pgi.PropertyGroupId"));
    }
}
