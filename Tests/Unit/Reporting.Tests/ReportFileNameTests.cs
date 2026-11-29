using FluentAssertions;
using Reporting.Application.Services;

namespace Reporting.Tests;

public class ReportFileNameTests
{
    [Fact]
    public void Appraisal_book_is_named_after_the_appraisal_number() =>
        ReportGenerationJob.BuildFileName("appraisal-book", "68-0001")
            .Should().Be("รายงานประเมิน-68-0001.pdf");

    [Fact]
    public void Slashes_in_the_number_become_dashes() =>
        ReportGenerationJob.BuildFileName("appraisal-book", @" 68/0001\2 ")
            .Should().Be("รายงานประเมิน-68-0001-2.pdf");

    [Fact]
    public void Invalid_and_control_chars_become_dashes() =>
        ReportGenerationJob.BuildFileName("appraisal-book", "69/000:1*?\"<>|")
            .Should().Be("รายงานประเมิน-69-000-1------.pdf");

    [Fact]
    public void Trailing_whitespace_is_trimmed_before_replacing() =>
        ReportGenerationJob.BuildFileName("appraisal-book", "68-0001\r\n")
            .Should().Be("รายงานประเมิน-68-0001.pdf");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Missing_number_keeps_the_old_name(string? number) =>
        ReportGenerationJob.BuildFileName("appraisal-book", number).Should().Be("appraisal-book.pdf");

    [Fact]
    public void Other_reports_are_unchanged() =>
        ReportGenerationJob.BuildFileName("appraisal-summary", "68-0001").Should().Be("appraisal-summary.pdf");
}
