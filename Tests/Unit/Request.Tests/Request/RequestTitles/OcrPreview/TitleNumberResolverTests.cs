using System.Text.Json;
using Request.Application.Features.RequestTitles.OcrPreview;
using Request.Infrastructure.Ocr;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>The deed number from up to three readings (fabricated numbers).</summary>
public class TitleNumberResolverTests
{
    private static NumberEvidence E(string digits) => new(digits, "crop-" + digits);

    private static OcrFieldDto Resolve(string? margin, string? box, string? back, bool marginConflict = false) =>
        TitleNumberResolver.Resolve(margin is null ? null : E(margin), marginConflict, box is null ? null : E(box), back is null ? null : E(back));

    [Fact]
    public void Nothing_read_is_not_found()
    {
        var f = Resolve(null, null, null);
        Assert.Equal((null, OcrFieldStatus.NotFound, null), (f.Value, f.Status, f.Candidates));
    }

    [Theory]
    [InlineData("731942", null, null, "Read")] // margin alone is trusted
    [InlineData(null, "731942", null, "Uncertain")] // box alone is shown for confirmation
    [InlineData(null, null, "731942", "Uncertain")] // back header alone likewise
    public void One_source(string? margin, string? box, string? back, string status)
    {
        var f = Resolve(margin, box, back);
        Assert.Equal("731942", f.Value);
        Assert.Equal(status, f.Status);
        Assert.Null(f.Candidates);
        Assert.Equal("crop-731942", f.Crop);
    }

    [Fact]
    public void A_margin_whose_own_readings_tied_is_not_trusted_alone()
    {
        Assert.Equal(OcrFieldStatus.Uncertain, Resolve("731942", null, null, marginConflict: true).Status);
        // ... and a margin whose strips tied does not count toward a cross-check: one other source that agrees is not enough
        Assert.Equal(OcrFieldStatus.Uncertain, Resolve("731942", "731942", null, marginConflict: true).Status);
        Assert.Equal(OcrFieldStatus.Uncertain, TitleNumberResolver.Resolve(E("731942"), true, E("781942"), null, [E("781942")]).Status); // the same whichever strip the box matches
        // two other sources that agree do cross-check it
        Assert.Equal(OcrFieldStatus.CrossChecked, Resolve("731942", "731942", "731942", marginConflict: true).Status);
    }

    [Theory]
    [InlineData("731942", "731942", null)]
    [InlineData("731942", null, "731942")]
    [InlineData(null, "731942", "731942")]
    [InlineData("731942", "731942", "731942")]
    public void Two_or_more_sources_that_agree_are_cross_checked(string? margin, string? box, string? back)
    {
        var f = Resolve(margin, box, back);
        Assert.Equal(("731942", OcrFieldStatus.CrossChecked), (f.Value, f.Status));
        Assert.Null(f.Candidates);
    }

    [Theory]
    [InlineData("731942", "781942", null, "731942", "Uncertain", "Margin,Box")] // 1 against 1: a tie, the margin is the most trusted
    [InlineData("731942", null, "468205", "731942", "Uncertain", "Margin,BackHeader")]
    [InlineData(null, "731942", "468205", "731942", "Uncertain", "Box,BackHeader")] // tie: box over back
    [InlineData("731942", "781942", "468205", "731942", "Uncertain", "Margin,Box,BackHeader")] // three different readings: a three-way tie, margin first
    [InlineData("731942", "731942", "468205", "731942", "CrossChecked", "Margin,Box,BackHeader")] // 2 against 1: the two win, the odd one stays a candidate
    [InlineData("731942", "781942", "781942", "781942", "CrossChecked", "Margin,Box,BackHeader")] // the majority beats the margin
    public void Sources_that_split_fill_the_majority_and_list_every_reading(string? margin, string? box, string? back, string value, string status, string sources)
    {
        var f = Resolve(margin, box, back);
        Assert.Equal((value, status), (f.Value, f.Status)); // the value is never empty
        Assert.Equal("crop-" + value, f.Crop);
        Assert.Equal(sources.Split(','), f.Candidates!.Select(c => c.Source));
        Assert.All(f.Candidates!, c => Assert.Equal("crop-" + c.Value, c.Crop));
    }

    [Fact]
    public void Two_against_one_is_cross_checked_with_the_minority_reading_kept_as_a_candidate()
    {
        var f = Resolve("731942", "731942", "468205");
        Assert.Equal(("731942", OcrFieldStatus.CrossChecked), (f.Value, f.Status));
        Assert.Equal(["731942", "731942", "468205"], f.Candidates!.Select(c => c.Value));
    }

    [Fact]
    public void One_against_one_and_three_different_readings_are_uncertain()
    {
        Assert.Equal(OcrFieldStatus.Uncertain, Resolve("731942", "781942", null).Status);
        Assert.Equal(OcrFieldStatus.Uncertain, Resolve("731942", "781942", "468205").Status);
    }

    [Fact]
    public void Other_margin_strip_readings_are_candidates_and_a_tied_margin_loses_its_priority()
    {
        // two strips read 731942 and 781942 (a tie: 731942 first, flagged), the box reads 781942
        var f = TitleNumberResolver.Resolve(E("731942"), true, E("781942"), null, [E("781942")]);
        Assert.Equal(("781942", OcrFieldStatus.Uncertain), (f.Value, f.Status));
        Assert.Equal(["Margin:731942", "Margin:781942", "Box:781942"], f.Candidates!.Select(c => c.Source + ":" + c.Value));

        // the tied margin also yields to the back header; an untied margin still wins a tie
        Assert.Equal("468205", TitleNumberResolver.Resolve(E("731942"), true, null, E("468205")).Value);
        Assert.Equal("731942", TitleNumberResolver.Resolve(E("731942"), false, null, E("468205")).Value);

        // a margin that won its vote 2-1 stays Read, and the strip that lost is offered as a candidate
        var won = TitleNumberResolver.Resolve(E("731942"), false, null, null, [E("781942")]);
        Assert.Equal(("731942", OcrFieldStatus.Read), (won.Value, won.Status));
        Assert.Equal(["731942", "781942"], won.Candidates!.Select(c => c.Value));
    }

    [Fact]
    public void Two_other_sources_that_agree_cross_check_whatever_a_tied_margin_read()
    {
        // the strips tied 731942 / 731943; the box and the back both read 731943
        var f = TitleNumberResolver.Resolve(E("731942"), true, E("731943"), E("731943"), [E("731943")]);
        Assert.Equal(("731943", OcrFieldStatus.CrossChecked), (f.Value, f.Status));
        Assert.Equal(["Margin:731942", "Margin:731943", "Box:731943", "BackHeader:731943"], f.Candidates!.Select(c => c.Source + ":" + c.Value)); // the margin's readings stay offered

        // box and back that disagree with each other are not a cross-check
        Assert.Equal(OcrFieldStatus.Uncertain, TitleNumberResolver.Resolve(E("731942"), true, E("731943"), E("731944"), [E("731943")]).Status);
    }

    [Fact]
    public void Short_readings_that_agree_are_never_cross_checked()
    {
        var f = Resolve(null, "1843", "1843");
        Assert.Equal(("1843", OcrFieldStatus.Uncertain), (f.Value, f.Status)); // the value is filled, the numeric fields stay distrusted
        Assert.Null(f.Candidates); // they all read the same
        Assert.Equal(OcrFieldStatus.Uncertain, Resolve("1843", "1843", "1843").Status);
    }

    [Fact]
    public void A_short_reading_is_kept_as_a_candidate_but_never_wins_against_a_long_one()
    {
        var withMargin = Resolve("56644", null, "566");
        Assert.Equal(("56644", OcrFieldStatus.Uncertain), (withMargin.Value, withMargin.Status)); // the short one does not vote: one voter is no cross-check
        Assert.Equal(["56644", "566"], withMargin.Candidates!.Select(c => c.Value));

        // two long readings that agree cross-check whatever a short third one says; it stays a candidate
        var twoLong = Resolve("56644", "56644", "566");
        Assert.Equal(("56644", OcrFieldStatus.CrossChecked), (twoLong.Value, twoLong.Status));
        Assert.Equal(["56644", "56644", "566"], twoLong.Candidates!.Select(c => c.Value));

        // two short readings outvote nothing: one long reading still wins, even against two short ones that agree
        var longVsTwoShort = Resolve("56644", "566", "566");
        Assert.Equal("56644", longVsTwoShort.Value);
        Assert.Equal(3, longVsTwoShort.Candidates!.Count);

        var backOnly = Resolve(null, null, "1843");
        Assert.Equal(("1843", OcrFieldStatus.Uncertain), (backOnly.Value, backOnly.Status));

        var twoShort = Resolve(null, "1843", "1848"); // only short readings: they vote among themselves, the box first on a tie
        Assert.Equal(("1843", OcrFieldStatus.Uncertain), (twoShort.Value, twoShort.Status));
        Assert.Equal(2, twoShort.Candidates!.Count);

        var fiveDigitsDisagree = Resolve(null, "62601", "62609");
        Assert.Equal(("62601", OcrFieldStatus.Uncertain), (fiveDigitsDisagree.Value, fiveDigitsDisagree.Status));
        Assert.Equal(2, fiveDigitsDisagree.Candidates!.Count);
    }

    private static Dictionary<string, OcrFieldDto> PageFields(string titleStatus) => new()
    {
        ["titleNumber"] = new(titleStatus == OcrFieldStatus.NotFound ? null : "731942", titleStatus, null),
        ["bookNumber"] = new("8812", OcrFieldStatus.Read, "c"),
        ["pageNumber"] = new("34", OcrFieldStatus.Read, "c"),
        ["landParcelNumber"] = new("394", OcrFieldStatus.Read, "c"),
        ["surveyNumber"] = new("7788", OcrFieldStatus.Read, "c"),
        ["rawang"] = new("7421 I 3366-2", OcrFieldStatus.Read, "c"),
        ["areaRai"] = new("0", OcrFieldStatus.Read, "c"),
        ["areaNgan"] = new("0", OcrFieldStatus.Read, "c"),
        ["areaSquareWa"] = new("37.2", OcrFieldStatus.Read, "c"),
        ["ownerName"] = new("นายตัวอย่าง", OcrFieldStatus.Uncertain, "c"),
        ["titleType"] = new("DEED", OcrFieldStatus.Read, null),
    };

    [Theory]
    [InlineData(OcrFieldStatus.NotFound)]
    [InlineData(OcrFieldStatus.Uncertain)] // a lone box / back reading, or readings that disagree: still no Read on the page
    public void Without_a_settled_deed_number_every_numeric_field_drops_to_uncertain_and_keeps_its_value(string titleStatus)
    {
        var after = TitleNumberResolver.DistrustNumbersIfNoDeedNumber(PageFields(titleStatus));
        foreach (var key in new[] { "bookNumber", "pageNumber", "landParcelNumber", "surveyNumber", "rawang", "areaRai", "areaNgan", "areaSquareWa" })
        {
            Assert.Equal(OcrFieldStatus.Uncertain, after[key].Status);
            Assert.NotNull(after[key].Value); // still offered as a suggestion
            Assert.Equal("c", after[key].Crop);
        }

        Assert.Equal(OcrFieldStatus.Read, after["titleType"].Status); // not a number read off the page
    }

    [Theory]
    [InlineData(OcrFieldStatus.Read)]
    [InlineData(OcrFieldStatus.CrossChecked)]
    public void With_a_settled_deed_number_the_fields_are_left_alone(string titleStatus)
    {
        var before = PageFields(titleStatus);
        var after = TitleNumberResolver.DistrustNumbersIfNoDeedNumber(before);
        Assert.Equal(before.Select(kv => (kv.Key, kv.Value.Status)), after.Select(kv => (kv.Key, kv.Value.Status)));
    }

    [Fact]
    public void Box_variants_vote_two_of_three_wins_and_otherwise_the_first_reading_wins()
    {
        Assert.Equal("731942", TitleNumberResolver.Majority(["731942", null, "731942"]));
        Assert.Equal("731942", TitleNumberResolver.Majority([null, "731942", null])); // one variant is enough
        Assert.Equal("731942", TitleNumberResolver.Majority(["781942", "731942", "731942"])); // 2 of 3, even against the first
        Assert.Equal("731942", TitleNumberResolver.Majority(["731942", "781942", "770942"])); // all differ: the first (the full-page line)
        Assert.Equal("781942", TitleNumberResolver.Majority([null, "781942", "731942"])); // two differ: the first that read one
        Assert.Null(TitleNumberResolver.Majority([null, null, null]));
    }

    [Fact]
    public void Candidates_are_left_out_of_the_json_unless_present()
    {
        var plain = JsonSerializer.Serialize(Resolve("731942", null, null), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("candidates", plain);

        var split = JsonSerializer.Serialize(Resolve("731942", "781942", null), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"candidates\":[{\"value\":\"731942\"", split);
        Assert.Contains("\"source\":\"Box\"", split);
    }

    // ── Otsu ──────────────────────────────────────────────────────────────────

    [Fact]
    public void Otsu_splits_dark_ink_from_light_paper_and_drops_faint_hatching()
    {
        // paper 230, faint hatching 200, ink 40 over a 20 x 5 strip
        var data = new byte[20 * 5];
        Array.Fill(data, (byte)230);
        for (var x = 0; x < 20; x++) data[2 * 20 + x] = 200; // a hatched row
        for (var x = 4; x < 8; x++) data[1 * 20 + x] = 40; // a stroke
        var bw = new Raster(20, 5, 1, data).Otsu();

        Assert.Equal(3, bw.Channels);
        Assert.Equal(0, bw.Data[(1 * 20 + 5) * 3]); // ink is black
        Assert.Equal(255, bw.Data[(2 * 20 + 3) * 3]); // faint hatching is paper
        Assert.Equal(255, bw.Data[0]);
    }

    [Fact]
    public void Otsu_of_a_flat_image_is_all_white_or_all_black_without_failing()
    {
        var bw = new Raster(4, 4, 1, Enumerable.Repeat((byte)100, 16).ToArray()).Otsu();
        Assert.Equal(16 * 3, bw.Data.Length);
        Assert.Single(bw.Data.Distinct());
    }

    // ── Pairing ───────────────────────────────────────────────────────────────

    private static PageEntry Front(int file, int page, string? margin = null, string? box = null) =>
        new(file, $"f{file}.pdf", page, new PageReading(PageKind.DeedFront, null, null,
            new TitleNumberEvidence(margin is null ? null : E(margin), false, box is null ? null : E(box))));

    private static PageEntry Back(int file, int page, string? header) =>
        new(file, $"f{file}.pdf", page, new PageReading(PageKind.DeedBack, null, null, null, header is null ? null : E(header)));

    private static PageEntry Other(int file, int page) =>
        new(file, $"f{file}.pdf", page, new PageReading(PageKind.NotADeed, null, null));

    [Fact]
    public void A_back_with_the_same_number_is_paired_wherever_it_is()
    {
        var pairs = FrontBackPairing.Pair([Front(0, 1, margin: "731942"), Other(0, 2), Back(1, 1, "731942")]);
        Assert.Equal(new Dictionary<int, int> { [0] = 2 }, pairs);
    }

    [Fact]
    public void A_back_right_after_the_front_in_the_same_file_is_paired_even_with_a_different_number()
    {
        var pairs = FrontBackPairing.Pair([Front(0, 1, margin: "731942"), Back(0, 2, "468205")]);
        Assert.Equal(new Dictionary<int, int> { [0] = 1 }, pairs);
    }

    [Fact]
    public void Adjacency_does_not_cross_files_skip_pages_or_pair_a_back_without_a_number()
    {
        Assert.Empty(FrontBackPairing.Pair([Front(0, 1, margin: "731942"), Back(1, 1, "468205")])); // other file
        Assert.Empty(FrontBackPairing.Pair([Front(0, 1, margin: "731942"), Other(0, 2), Back(0, 3, "468205")])); // a non-back page in between
        Assert.Empty(FrontBackPairing.Pair([Front(0, 1, margin: "731942"), Back(0, 2, null)])); // nothing to offer
    }

    [Fact]
    public void A_run_of_back_sheets_pairs_with_the_front_through_the_sheet_that_has_a_header_number()
    {
        var run = new[] { Front(0, 1), Back(0, 2, null), Back(0, 3, null), Back(0, 4, "1843"), Front(0, 5) };
        Assert.Equal(new Dictionary<int, int> { [0] = 3 }, FrontBackPairing.Pair(run));

        // sheets that disagree on the number: the number most sheets read wins (a tie: the first); a front never reaches past the next front
        Assert.Equal(new Dictionary<int, int> { [0] = 1 }, FrontBackPairing.Pair([Front(0, 1), Back(0, 2, "1843"), Back(0, 3, "1848")]));
        Assert.Equal(new Dictionary<int, int> { [0] = 2 }, FrontBackPairing.Pair([Front(0, 1), Back(0, 2, "1848"), Back(0, 3, "1843"), Back(0, 4, "1843")]));
        Assert.DoesNotContain(0, FrontBackPairing.Pair([Front(0, 1), Front(0, 2), Back(0, 3, "1843")]).Keys);
    }

    [Fact]
    public void Number_match_wins_over_adjacency_and_a_back_serves_one_front()
    {
        // front A is followed by back X (5xxxx), but front B's number matches X: X is B's
        var entries = new[] { Front(0, 1, margin: "731942"), Back(0, 2, "468205"), Front(0, 3, box: "468205") };
        Assert.Equal(new Dictionary<int, int> { [2] = 1 }, FrontBackPairing.Pair(entries));

        // two scans of the same deed share one back
        var twice = new[] { Front(0, 1, margin: "731942"), Front(1, 1, margin: "731942"), Back(1, 2, "731942") };
        Assert.Equal(new Dictionary<int, int> { [0] = 2 }, FrontBackPairing.Pair(twice));
    }
}
