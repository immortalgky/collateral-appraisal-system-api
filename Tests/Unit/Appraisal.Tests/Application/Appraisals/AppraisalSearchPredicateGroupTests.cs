using System.Text.RegularExpressions;
using Appraisal.Application.Features.Appraisals.ExportAppraisals;
using Appraisal.Application.Features.Appraisals.GetAppraisals;
using Appraisal.Application.Features.Appraisals.Shared;

namespace Appraisal.Tests.Application.Appraisals;

/// <summary>
/// The pieces of "group by match" that decide a row's group: the explicit priority order and the
/// arms that carry it. The ranking itself runs in SQL and is covered end to end by
/// AppraisalListGroupByMatchTests.
/// </summary>
public class AppraisalSearchPredicateGroupTests
{
    private static readonly AddressNameMatch AllAddress = new(true, true, true);

    [Fact]
    public void Priority_order_is_the_agreed_one_with_condoName_before_address()
    {
        Assert.Equal(
            [
                "appraisalNumber", "requestNumber", "loanApplicationNumber", "prevAppraisalNumber", "externalCaseKey",
                "customerName", "contactNumber", "contactPersonName", "contactPersonPhone", "requestorName",
                "titleNumber", "landParcelNumber", "roomNumber", "licensePlateNumber", "ownerName", "projectName",
                "condoName", "address"
            ],
            AppraisalSearchPredicate.GroupOrder);
    }

    [Theory]
    [InlineData("province")]
    [InlineData("district")]
    [InlineData("subDistrict")]
    [InlineData("dopaProvince")]
    [InlineData("dopaDistrict")]
    [InlineData("dopaSubDistrict")]
    public void Every_address_arm_is_one_group_ranked_last(string field)
    {
        Assert.Equal("address", AppraisalSearchPredicate.GroupKey(field));
        Assert.Equal(18, AppraisalSearchPredicate.GroupPriority(field));
        Assert.True(AppraisalSearchPredicate.GroupPriority(field) > AppraisalSearchPredicate.GroupPriority("condoName"));
    }

    [Fact]
    public void Every_arm_field_has_a_group_and_the_arm_carries_that_priority_as_its_rank()
    {
        var (sql, _) = AppraisalSearchPredicate.Build("somchai", address: AllAddress, groupPriority: true)!.Value;

        var arms = Regex.Matches(sql, @"(\d+) AS Rnk, '(\w+)' AS Fld")
            .Select(m => (Rank: int.Parse(m.Groups[1].Value), Field: m.Groups[2].Value)).ToList();

        Assert.Equal(23, arms.Count);   // 17 columns + 6 address arms
        Assert.All(arms, a => Assert.Equal(AppraisalSearchPredicate.GroupPriority(a.Field), a.Rank));
        Assert.All(arms, a => Assert.True(a.Rank is >= 1 and <= 18));
        Assert.Equal(
            Enumerable.Range(1, 18),
            arms.Select(a => a.Rank).Distinct().Order());
    }

    [Fact]
    public void Without_group_priority_the_arms_keep_their_three_bands()
    {
        var (sql, _) = AppraisalSearchPredicate.Build("somchai", address: AllAddress)!.Value;

        Assert.Equal(
            [10, 20, 30],
            Regex.Matches(sql, @"(\d+) AS Rnk").Select(m => int.Parse(m.Groups[1].Value)).Distinct().Order());
    }

    [Fact]
    public void The_grouped_source_keeps_the_best_group_per_appraisal()
    {
        var (sql, _) = AppraisalSearchPredicate.BuildGroupedIdSource("somchai")!.Value;

        Assert.StartsWith("(SELECT m.AppraisalId, MIN(m.Rnk) AS Pri FROM (", sql);
        Assert.EndsWith(") m GROUP BY m.AppraisalId)", sql);
    }

    [Fact]
    public void The_grouped_source_is_null_for_a_term_too_short_to_search()
    {
        Assert.Null(AppraisalSearchPredicate.BuildGroupedIdSource("ab"));
    }

    [Fact]
    public void The_externalCaseKey_arm_seeks_the_filtered_index_before_it_checks_the_request()
    {
        var (sql, _) = AppraisalSearchPredicate.Build("somchai", "documents")!.Value;

        Assert.Contains("ExternalCaseKey IS NOT NULL AND ExternalCaseKey LIKE @SearchPattern", sql);
    }

    [Fact]
    public void The_filter_builder_groups_only_an_all_fields_search_and_only_when_asked()
    {
        var grouped = AppraisalFilterBuilder.BuildFilter(new GetAppraisalsFilterRequest(Search: "somchai") { GroupByMatch = true });
        var plain = AppraisalFilterBuilder.BuildFilter(new GetAppraisalsFilterRequest(Search: "somchai"));
        var noSearch = AppraisalFilterBuilder.BuildFilter(new GetAppraisalsFilterRequest { GroupByMatch = true });
        var tooShort = AppraisalFilterBuilder.BuildFilter(new GetAppraisalsFilterRequest(Search: "ab") { GroupByMatch = true });
        var pinned = AppraisalFilterBuilder.BuildFilter(new GetAppraisalsFilterRequest { AppraisalNumber = "1", GroupByMatch = true });

        Assert.True(grouped.GroupedByMatch);
        Assert.Contains("AS Pri", grouped.SearchSource);
        Assert.False(plain.GroupedByMatch);
        Assert.DoesNotContain("Pri", plain.SearchSource);
        Assert.False(noSearch.GroupedByMatch);
        Assert.False(tooShort.GroupedByMatch);
        Assert.False(pinned.GroupedByMatch);
    }

    [Fact]
    public void Ungrouped_filter_sql_is_byte_for_byte_what_the_flag_off_produces()
    {
        var off = AppraisalFilterBuilder.BuildFilter(new GetAppraisalsFilterRequest(Search: "somchai") { GroupByMatch = false });
        var absent = AppraisalFilterBuilder.BuildFilter(new GetAppraisalsFilterRequest(Search: "somchai"));

        Assert.Equal(absent.SearchSource, off.SearchSource);
        Assert.Equal(absent.ViewFrom, off.ViewFrom);
        Assert.Equal(absent.WhereClause, off.WhereClause);
    }

    [Fact]
    public void Every_group_has_an_export_label_and_an_unknown_one_falls_back_to_its_key()
    {
        Assert.All(AppraisalSearchPredicate.GroupOrder, key =>
            Assert.True(ExportAppraisalsQueryHandler.Labels.ContainsKey(key), $"no export label for '{key}'"));
        Assert.Equal("somethingNew", ExportAppraisalsQueryHandler.MatchLabel("somethingNew"));
        Assert.Equal("", ExportAppraisalsQueryHandler.MatchLabel(null));
    }

    [Fact]
    public void A_field_without_a_group_throws_instead_of_ranking_first()
    {
        Assert.Throws<ArgumentException>(() => AppraisalSearchPredicate.GroupPriority("notAField"));
    }
}
