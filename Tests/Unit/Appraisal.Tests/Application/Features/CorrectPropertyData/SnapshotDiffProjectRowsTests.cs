using System.Text.Json.Nodes;
using Appraisal.Application.Features.Appraisals.CorrectPropertyData;

namespace Appraisal.Tests.Application.Features.CorrectPropertyData;

/// <summary>
/// Project data correction: a model save re-creates its area, surface and depreciation rows with new Ids, so
/// SnapshotDiff cancels the rows that did not change and pairs only the rest by position.
/// </summary>
public class SnapshotDiffProjectRowsTests
{
    private static JsonObject Area(string description, decimal size, string? id = null)
        => new() { ["Id"] = id ?? Guid.NewGuid().ToString(), ["Sequence"] = 1, ["AreaDescription"] = description, ["AreaSize"] = size };

    private static JsonObject Detail(decimal yearPct, params (int At, int To)[] periods)
        => new()
        {
            ["Id"] = Guid.NewGuid().ToString(), ["Year"] = 5, ["DepreciationYearPct"] = yearPct,
            ["DepreciationPeriods"] = new JsonArray(periods.Select(p => (JsonNode)new JsonObject
                { ["Id"] = Guid.NewGuid().ToString(), ["AtYear"] = p.At, ["ToYear"] = p.To }).ToArray()),
        };

    private static JsonObject Model(string name, string collection, params JsonObject[] rows)
        => new() { ["Model"] = new JsonObject { ["ModelName"] = name, [collection] = new JsonArray(rows.Select(r => (JsonNode)r).ToArray()) } };

    private static Dictionary<string, object?> Diff(JsonObject before, JsonObject after)
        => SnapshotDiff.Compare(before, after, project: true);

    [Fact]
    public void Tied_rows_that_differ_only_in_case_or_trailing_space_resent_in_another_order_are_not_a_change()
    {
        var before = Model("A", "AreaDetails", Area("Bath", 6), Area("bath ", 6), Area("Bedroom", 12));
        var after = Model("B", "AreaDetails", Area("bath ", 6), Area("Bedroom", 12), Area("Bath", 6));

        Assert.Equal(["Model.ModelName"], Diff(before, after).Keys);
    }

    [Fact]
    public void Depreciation_details_swapped_are_not_a_change_even_when_they_differ_only_in_pct_or_periods()
    {
        var before = Model("A", "DepreciationDetails",
            Detail(1, (1, 2)), Detail(2, (1, 2)), Detail(3, (1, 2)), Detail(3, (1, 5)));
        var after = Model("A", "DepreciationDetails",
            Detail(3, (1, 5)), Detail(2, (1, 2)), Detail(3, (1, 2)), Detail(1, (1, 2)));

        Assert.Empty(Diff(before, after));
    }

    [Fact]
    public void Renaming_one_area_row_among_three_logs_only_that_rows_field()
    {
        var before = Model("A", "AreaDetails", Area("Bedroom", 12), Area("Bath", 6), Area("Balcony", 4));
        var after = Model("A", "AreaDetails", Area("Attic", 12), Area("Bath", 6), Area("Balcony", 4));

        var change = Assert.Single(Diff(before, after));
        Assert.Equal("Model.AreaDetails[1].AreaDescription", change.Key);
    }

    [Fact]
    public void A_changed_period_inside_an_unchanged_looking_detail_is_one_period_change()
    {
        var before = Model("A", "DepreciationDetails", Detail(1, (1, 2), (3, 4)));
        var after = Model("A", "DepreciationDetails", Detail(1, (1, 2), (3, 9)));

        var change = Assert.Single(Diff(before, after));
        Assert.Equal("Model.DepreciationDetails[1].DepreciationPeriods[2].ToYear", change.Key);
    }

    private static JsonObject Surface(string type)
        => new() { ["Id"] = Guid.NewGuid().ToString(), ["FromFloorNumber"] = 1, ["FloorType"] = type };

    [Fact]
    public void A_pair_and_removed_rows_left_after_cancelling_get_different_labels()
    {
        var before = Model("A", "Surfaces", Surface("A"), Surface("B"), Surface("C"), Surface("D"));
        var after = Model("A", "Surfaces", Surface("D"), Surface("A2"));

        Assert.Equal(
            ["Model.Surfaces[1].FloorType", "Model.Surfaces[2]", "Model.Surfaces[3]"],
            Diff(before, after).Keys.Order());
    }

    [Fact]
    public void Rows_that_read_the_same_cancel_whatever_the_null_or_period_order()
    {
        var before = Model("A", "DepreciationDetails", Detail(1, (1, 2), (1, 2), (3, 4)));
        var after = Model("A", "DepreciationDetails", Detail(1, (3, 4), (1, 2), (1, 2)));
        after["Model"]!["DepreciationDetails"]![0]!["Remark"] = ""; // was missing: null and "" read the same

        Assert.Empty(Diff(before, after));
    }
}
