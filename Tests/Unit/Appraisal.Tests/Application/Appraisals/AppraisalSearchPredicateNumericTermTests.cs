using Appraisal.Application.Features.Appraisals.Shared;
using Dapper;

namespace Appraisal.Tests.Application.Appraisals;

/// <summary>
/// Appraisal numbers are {yy}{running:D6}; people type the tail, so the appraisal number always
/// matches anywhere (digits folded to ASCII). customerName and requestNumber are substring too;
/// every other arm keeps the prefix/glob rules.
/// </summary>
public class AppraisalSearchPredicateNumericTermTests
{
    private static (string Sql, DynamicParameters P) Build(string term) =>
        AppraisalSearchPredicate.Build(term, "documents")!.Value;

    [Theory]
    [InlineData("105454", "%105454%")]
    [InlineData(" 5454 ", "%5454%")]
    [InlineData("๑๐๕๔๕๔", "%105454%")]        // Thai digits
    [InlineData("１０５４５４", "%105454%")]   // full-width digits
    public void Digits_only_term_is_a_substring_match(string term, string expected)
    {
        var (_, p) = Build(term);

        Assert.Equal(expected, p.Get<string>("NumberPattern"));
    }

    [Theory]
    [InlineData("REQ-105", "%REQ-105%")]
    [InlineData("69a105", "%69a105%")]
    [InlineData("*105", "%%105%")]        // a leading * is the same widen marker the single-field filter drops
    [InlineData("100%", "%100\\%%")]      // LIKE metacharacters stay literal
    public void Non_numeric_term_is_a_substring_match(string term, string expected)
    {
        var (_, p) = Build(term);

        Assert.Equal(expected, p.Get<string>("NumberPattern"));
    }

    [Fact]
    public void Only_the_appraisal_and_request_number_arms_use_the_number_pattern()
    {
        var (sql, p) = Build("105454");

        Assert.Equal(2, sql.Split("@NumberPattern").Length - 1);      // documents scope: appraisalNumber, requestNumber
        Assert.DoesNotContain("@SubstringPattern", sql);               // customerName is not in this scope
        Assert.Equal("%105454%", p.Get<string>("NumberPattern"));
        Assert.Equal("105454%", p.Get<string>("SearchPattern"));   // every other arm: prefix, as before
    }

    [Fact]
    public void Customer_name_and_request_number_are_substring_and_the_rest_stay_prefix()
    {
        var (sql, p) = AppraisalSearchPredicate.Build("ทดสอบ")!.Value;

        Assert.Equal("%ทดสอบ%", p.Get<string>("SubstringPattern"));
        Assert.Equal("%ทดสอบ%", p.Get<string>("NumberPattern"));
        Assert.Equal("ทดสอบ%", p.Get<string>("SearchPattern"));
        Assert.Contains("c.Name LIKE @SubstringPattern", sql);
        Assert.Contains("r.RequestNumber LIKE @NumberPattern", sql);
        Assert.Contains("d.ContactPersonName LIKE @SearchPattern", sql);
    }

    [Theory]
    [InlineData("๑๐๕๔๕๔", "%105454%")]       // Thai digits fold, so a Thai-typed number finds the ASCII request number
    [InlineData("１０５４５４", "%105454%")]
    public void Number_pattern_folds_digit_only_terms(string term, string expected) =>
        Assert.Equal(expected, AppraisalSearchPredicate.NumberPattern(term));

    [Fact]
    public void Free_text_customer_name_is_not_digit_folded()
    {
        // "หจก. ๑๒๓ ก่อสร้าง" has to be found by "๑๒๓".
        var (sql, p) = AppraisalSearchPredicate.Build("๑๒๓", "customers")!.Value;

        Assert.Equal("%๑๒๓%", p.Get<string>("SubstringPattern"));
        Assert.Contains("c.Name LIKE @SubstringPattern", sql);
    }

    [Theory]
    [InlineData("***")]
    [InlineData("*ab")]
    [InlineData("a*b*")]
    [InlineData("  ** ")]
    public void A_term_too_short_without_its_stars_matches_nothing_rather_than_everything(string term) =>
        Assert.Null(AppraisalSearchPredicate.Build(term));

    [Fact]
    public void A_term_long_enough_without_its_stars_still_builds() =>
        Assert.NotNull(AppraisalSearchPredicate.Build("*son*"));

    [Theory]
    [InlineData("*son*", "%son%")]
    [InlineData("a*b", "%a%b%")]
    public void Substring_pattern_treats_star_as_the_wildcard(string term, string expected)
    {
        Assert.Equal(expected, AppraisalSearchPredicate.SubstringPattern(term).Replace("%%", "%"));
    }

    [Fact]
    public void Minimum_length_still_applies()
    {
        Assert.Null(AppraisalSearchPredicate.Build("63", "documents"));
    }
}
