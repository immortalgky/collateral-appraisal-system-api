using System.Text.Json;
using Appraisal.Application.Features.Appraisals.CorrectPropertyData;
using Appraisal.Application.Features.Appraisals.CorrectValuationData;
using Appraisal.Domain.Appraisals;
using Shared.Exceptions;

namespace Appraisal.Tests.Application.Features;

/// <summary>
/// CorrectValuationData's overlay (absent keeps, null clears, unknown rejected) and the audit keys it produces
/// through the shared SnapshotDiff.
/// </summary>
public class ValuationSnapshotTests
{
    private static ValuationAnalysis Row()
    {
        var v = ValuationAnalysis.Create(Guid.NewGuid(), "Combined", new DateTime(2026, 12, 5));
        v.UpdateSummary("Combined", new DateTime(2026, 12, 5), 1_000m, 700m, 500m);
        return v;
    }

    private static ValuationCorrectionData Overlay(ValuationAnalysis v, string json) =>
        ValuationSnapshot.Overlay(ValuationSnapshot.Take(v), JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Absent_fields_keep_their_stored_value()
    {
        var data = Overlay(Row(), """{ "insuranceValue": 600 }""");

        Assert.Equal(600m, data.InsuranceValue);
        Assert.Equal(1_000m, data.AppraisedValue);
        Assert.Equal(700m, data.ForcedSaleValue);
        Assert.Equal(new DateTime(2026, 12, 5), data.ValuationDate);
    }

    [Fact]
    public void Null_clears_a_field()
        => Assert.Null(Overlay(Row(), """{ "forcedSaleValue": null }""").ForcedSaleValue);

    [Fact]
    public void Field_names_are_case_insensitive()
        => Assert.Equal(new DateTime(2026, 12, 8), Overlay(Row(), """{ "VALUATIONDATE": "2026-12-08" }""").ValuationDate);

    [Theory]
    [InlineData("""{ "id": "00000000-0000-0000-0000-000000000000" }""")]
    [InlineData("""{ "createdBy": "x" }""")]
    [InlineData("""{ "appraisedValu": 1 }""")]
    public void Unknown_and_non_correctable_fields_are_rejected(string json)
        => Assert.Throws<BadRequestException>(() => Overlay(Row(), json));

    [Theory]
    [InlineData("""{ "appraisedValue": "abc" }""")]
    [InlineData("""{ "appraisedValue": null }""")]
    [InlineData("""{ "valuationDate": "not a date" }""")]
    public void Wrong_types_and_null_for_a_required_column_are_rejected(string json)
        => Assert.Throws<BadRequestException>(() => Overlay(Row(), json));

    [Fact]
    public void Only_changed_columns_are_audited_and_AppraisedValue_does_not_move_ForcedSaleValue()
    {
        var v = Row();
        var before = ValuationSnapshot.Take(v);
        var d = Overlay(v, """{ "appraisedValue": 1200, "insuranceValue": 500.00 }""");

        v.ApplyCorrection(d.ValuationApproach, d.ValuationDate, d.AppraisedValue, d.ForcedSaleValue,
            d.InsuranceValue, d.MachineryInsuranceValue, d.ForceSaleRate, d.Currency, d.AppraiserOpinion, d.ValuationNotes);

        var changes = SnapshotDiff.Compare(before, ValuationSnapshot.Take(v));
        Assert.Equal(["Valuation.AppraisedValue"], changes.Keys);
        Assert.Equal(700m, v.ForcedSaleValue);
    }

    // ── Validate: only changed values are checked, against what the columns hold ──

    /// <summary>A migrated row that breaks today's rules: empty approach, bad currency, rate 0, negative figure.</summary>
    private static readonly ValuationCorrectionData BadStored = new(
        "", new DateTime(2026, 3, 1), -1m, null, 500m, null, 0m, "thb", null, null);

    [Fact]
    public void Untouched_stored_values_that_break_the_rules_do_not_block_another_field()
    {
        var ex = Record.Exception(() =>
            CorrectValuationDataCommandHandler.Validate(BadStored with { InsuranceValue = 600m }, BadStored));

        Assert.Null(ex);
    }

    [Theory]
    [InlineData("600.555")]                  // more than the column's 2 decimals
    [InlineData("10000000000000000")]        // 10^16: beyond decimal(18,2)
    [InlineData("-1")]
    public void A_changed_money_value_must_fit_the_column(string value)
        => Assert.Throws<BadRequestException>(() => CorrectValuationDataCommandHandler.Validate(
            BadStored with { InsuranceValue = decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture) },
            BadStored));

    [Fact]
    public void A_changed_value_is_still_checked_even_when_the_stored_one_was_already_bad()
        => Assert.Throws<BadRequestException>(() =>
            CorrectValuationDataCommandHandler.Validate(BadStored with { ValuationApproach = " " }, BadStored));

    // ── ValuationDate: only the day is corrected, in the application time zone ──

    /// <summary>Bangkok, UTC+7, the zone the bank runs on.</summary>
    private static DateTime ToBangkok(DateTime utc) => utc.AddHours(7);

    /// <summary>A row whose date came from an appointment, so it carries a time of day.</summary>
    private static ValuationAnalysis SyncedRow()
    {
        var v = Row();
        v.SetValuationDate(new DateTime(2026, 3, 1, 10, 30, 0));
        return v;
    }

    private static DateTime Resolve(ValuationAnalysis v, string json) =>
        ValuationSnapshot.ResolveValuationDate(Overlay(v, json).ValuationDate, v.ValuationDate, ToBangkok);

    [Fact]
    public void A_date_that_is_not_sent_keeps_the_stored_time()
        => Assert.Equal(new DateTime(2026, 3, 1, 10, 30, 0), Resolve(SyncedRow(), """{ "insuranceValue": 600 }"""));

    [Fact]
    public void The_same_day_keeps_the_stored_value_so_nothing_is_audited()
    {
        var v = SyncedRow();
        var before = ValuationSnapshot.Take(v);
        var d = Overlay(v, """{ "valuationDate": "2026-03-01" }""");

        v.ApplyCorrection(d.ValuationApproach, ValuationSnapshot.ResolveValuationDate(d.ValuationDate, v.ValuationDate, ToBangkok),
            d.AppraisedValue, d.ForcedSaleValue, d.InsuranceValue, d.MachineryInsuranceValue, d.ForceSaleRate, d.Currency,
            d.AppraiserOpinion, d.ValuationNotes);

        Assert.Empty(SnapshotDiff.Compare(before, ValuationSnapshot.Take(v)));
    }

    [Fact]
    public void A_moved_day_is_stored_at_midnight()
    {
        var resolved = Resolve(SyncedRow(), """{ "valuationDate": "2026-03-05" }""");

        Assert.Equal(new DateTime(2026, 3, 5), resolved);
        Assert.Equal(DateTimeKind.Unspecified, resolved.Kind);
    }

    [Theory]
    [InlineData("2026-03-04T17:00:00Z")]       // midnight on 5 Mar in Bangkok, as toISOString() sends it
    [InlineData("2026-03-05T00:00:00+07:00")]
    public void A_utc_or_offset_value_is_read_as_the_application_day(string sent)
        => Assert.Equal(new DateTime(2026, 3, 5), Resolve(SyncedRow(), $$"""{ "valuationDate": "{{sent}}" }"""));
}
