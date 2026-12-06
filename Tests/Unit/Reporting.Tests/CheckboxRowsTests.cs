using FluentAssertions;
using Reporting.Application.Models.Sections;
using Reporting.Application.Providers;

namespace Reporting.Tests;

/// <summary>The short form's checkbox mapper: every active option of a group, the stored codes ticked, "อื่นๆ" last with its text.</summary>
public class CheckboxRowsTests
{
    private static readonly ParamOption[] Land =
    [
        new("03", "ใช้ประโยชน์ผสม", 3), new("01", "ที่อยู่อาศัย", 1), new("99", "อื่นๆ", 99), new("02", "เกษตรกรรม", 2)
    ];

    private static string[] On(CheckGroup g) => g.Items.Where(i => i.On).Select(i => i.Code).ToArray();

    [Fact]
    public void Every_active_option_is_listed_in_seq_order_with_other_last_and_only_the_stored_code_ticked()
    {
        var g = CheckboxRows.Build(Land, StoredChoice.Of("02"));

        g.Items.Select(i => i.Code).Should().Equal("01", "02", "03", "99");
        On(g).Should().Equal("02");
    }

    [Fact]
    public void Code_99_stays_last_even_when_its_seq_is_lower_than_the_others()
    {
        ParamOption[] options = [new("99", "อื่นๆ", 1), new("01", "ก", 2), new("02", "ข", 3)];

        CheckboxRows.Build(options, null).Items.Select(i => i.Code).Should().Equal("01", "02", "99");
    }

    [Fact]
    public void Equal_seq_falls_back_to_the_code_so_the_order_never_depends_on_the_database()
    {
        ParamOption[] options = [new("02", "ข", 1), new("01", "ก", 1)];

        CheckboxRows.Build(options, null).Items.Select(i => i.Code).Should().Equal("01", "02");
    }

    [Fact]
    public void A_json_array_ticks_every_code_in_it()
    {
        var g = CheckboxRows.Build(Land, StoredChoice.Of("[\"01\",\"03\"]"));

        On(g).Should().Equal("01", "03");
    }

    [Fact]
    public void Code_99_prints_the_stored_other_text_on_its_own_box()
    {
        var g = CheckboxRows.Build(Land, StoredChoice.Of("[\"01\",\"99\"]", "  ที่จอดรถ "));

        var other = g.Items.Single(i => i.IsOther);
        other.On.Should().BeTrue();
        other.OtherText.Should().Be("ที่จอดรถ");
        other.Label.Should().Be("อื่นๆ");
    }

    [Fact]
    public void Other_text_left_behind_after_99_was_unticked_is_not_printed()
    {
        var g = CheckboxRows.Build(Land, StoredChoice.Of("01", "ข้อความเก่า"));

        var other = g.Items.Single(i => i.IsOther);
        other.On.Should().BeFalse();
        other.OtherText.Should().BeNull();
    }

    [Fact]
    public void A_stored_code_that_is_no_longer_an_active_option_is_kept_as_a_ticked_box_before_other()
    {
        var g = CheckboxRows.Build(Land, StoredChoice.Of("[\"02\",\"77\"]"));

        g.Items.Select(i => i.Code).Should().Equal("01", "02", "03", "77", "99");
        g.Items.Single(i => i.Code == "77").Should().Match<CheckOption>(i => i.On && i.Label == "77" && !i.IsOther);
    }

    [Fact]
    public void Nothing_stored_prints_the_whole_group_unticked()
    {
        CheckboxRows.Build(Land, null).Items.Should().HaveCount(4).And.OnlyContain(i => !i.On);
        CheckboxRows.Build(Land, StoredChoice.Of("  ")).Items.Should().OnlyContain(i => !i.On);
    }

    [Fact]
    public void Code_99_stored_in_a_group_that_has_no_other_option_still_gets_a_box_for_its_text()
    {
        ParamOption[] options = [new("01", "ก", 1)];

        var g = CheckboxRows.Build(options, StoredChoice.Of("99", "อย่างอื่น"));

        g.Items.Select(i => i.Code).Should().Equal("01", "99");
        g.Items[1].Should().Match<CheckOption>(i => i.On && i.IsOther && i.OtherText == "อย่างอื่น");
    }

    [Fact]
    public void A_group_with_no_active_options_and_nothing_stored_is_empty()
    {
        CheckboxRows.Build(null, null).Items.Should().BeEmpty();
        CheckboxRows.Build([], StoredChoice.None).NeedMm.Should().Be(7.5);
    }

    [Fact]
    public void The_width_a_row_needs_ignores_stacked_thai_vowels_and_tone_marks()
    {
        // "ที่" = ท + ี + ่ : one visible character
        CheckboxRows.VisibleLength("ที่").Should().Be(1);
        CheckboxRows.VisibleLength("ย่านที่อยู่อาศัย").Should().Be(10);
        ParamOption[] options = [new("01", "ที่ดิน", 1)];

        CheckboxRows.Build(options, null).NeedMm.Should().BeApproximately(3 * 1.72 + 7.5, 1e-9);
    }

    [Fact]
    public void The_other_box_counts_for_a_sixteen_character_line_when_it_is_the_widest()
    {
        ParamOption[] options = [new("01", "ก", 1), new("99", "อื่นๆ", 2)];

        CheckboxRows.Build(options, null).NeedMm.Should().BeApproximately(16 * 1.72 + 7.5, 1e-9);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_stored_value_is_nothing_ticked(string? raw) =>
        StoredChoice.Of(raw).Codes.Should().BeEmpty();

    [Fact]
    public void A_bare_code_and_a_json_array_parse_alike_and_a_broken_array_is_kept_as_one_code()
    {
        StoredChoice.Of(" 01 ").Codes.Should().Equal("01");
        StoredChoice.Of("[\"01\",\"\",\"02\",\"01\"]").Codes.Should().Equal("01", "02");
        StoredChoice.Of("[01,").Codes.Should().Equal("[01,");
    }

    [Fact]
    public void Union_ticks_a_code_stored_on_any_row_and_joins_the_other_texts()
    {
        var u = StoredChoice.Union([StoredChoice.Of("01", "ก"), StoredChoice.Of("[\"02\",\"01\"]", "ข"), StoredChoice.None]);

        u.Codes.Should().Equal("01", "02");
        u.Other.Should().Be("ก, ข");
        StoredChoice.Union([]).Codes.Should().BeEmpty();
    }

    [Fact]
    public void BuildAll_gives_every_requested_group_a_row_even_when_nothing_was_stored_for_it()
    {
        var options = new Dictionary<string, IReadOnlyList<ParamOption>> { ["A"] = Land, ["B"] = Land };
        var stored = new Dictionary<string, StoredChoice> { ["A"] = StoredChoice.Of("01") };

        var rows = CheckboxRows.BuildAll(["A", "B", "C"], options, stored);

        rows.Keys.Should().BeEquivalentTo("A", "B", "C");
        On(rows["A"]).Should().Equal("01");
        On(rows["B"]).Should().BeEmpty();
        rows["C"].Items.Should().BeEmpty();
    }
}
